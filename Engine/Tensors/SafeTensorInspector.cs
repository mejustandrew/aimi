using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Inspector.Engine;

internal static partial class TensorParsers
{
    private static readonly Dictionary<string, int> DtypeBits = new(StringComparer.Ordinal)
    {
        ["BOOL"] = 8, ["U8"] = 8, ["I8"] = 8, ["U16"] = 16, ["I16"] = 16, ["U32"] = 32, ["I32"] = 32,
        ["U64"] = 64, ["I64"] = 64, ["F16"] = 16, ["BF16"] = 16, ["F32"] = 32, ["F64"] = 64,
        ["C64"] = 64, ["F4"] = 4, ["F6_E2M3"] = 6, ["F6_E3M2"] = 6, ["F8_E5M2"] = 8,
        ["F8_E4M3"] = 8, ["F8_E8M0"] = 8, ["F8_E4M3FNUZ"] = 8, ["F8_E5M2FNUZ"] = 8,
    };

    private sealed record SafeField(string key, JsonElement value, string valueTypeName, string path);
    private sealed record SafeTensor(string name, string dtype, long[] shape, long[] offsets, long byteLength, string path);
    private sealed record SafeHeader(List<SafeField> Metadata, List<SafeTensor> Tensors)
    {
        public bool IsMlx => Metadata.Any(entry => entry.key == "format" && entry.value.ValueEquals("mlx"));
    }

    internal sealed record SafeIndex(JsonElement Metadata, Dictionary<string, HashSet<string>> Shards);
    private sealed record SafeInspection(List<SafeField> Metadata, List<SafeTensor> Tensors, List<object> Warnings);
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

    private static SafeHeader ReadSafeHeader(SelectedFile file, CancellationToken token)
    {
        var label = "SafeTensors header in " + file.Path;
        using var stream = File.OpenRead(file.FullPath);
        if (stream.Length < 8)
            throw new InvalidDataException(label + " has a truncated length prefix.");
        var length = BinaryPrimitives.ReadUInt64LittleEndian(ReadBytes(stream, 8, token));
        if (length > MaxHeaderBytes)
            throw new InvalidDataException(label + " exceeds the 100 MB format limit.");
        if (length < 2 || length > (ulong)(stream.Length - 8))
            throw new InvalidDataException(label + " declares an invalid header length.");
        var bytes = ReadBytes(stream, (int)length, token);
        if (bytes[0] != (byte)'{')
            throw new InvalidDataException(label + " must start with a JSON object.");
        var json = ReadJson(bytes, label, token);
        var metadata = json.TryGetProperty("__metadata__", out var supplied) ? supplied : EmptyObject;
        if (metadata.ValueKind != JsonValueKind.Object || metadata.EnumerateObject().Any(item => item.Value.ValueKind != JsonValueKind.String))
            throw new InvalidDataException(label + " has invalid __metadata__ strings.");

        var payloadBytes = stream.Length - stream.Position;
        var tensors = new List<SafeTensor>();
        foreach (var item in json.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (item.Name == "__metadata__")
                continue;
            var tensorLabel = $"SafeTensors tensor {JsonSerializer.Serialize(item.Name)} in {file.Path}";
            var descriptor = item.Value;
            if (descriptor.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(tensorLabel + " has an invalid descriptor.");
            if (!descriptor.TryGetProperty("dtype", out var dtype) || dtype.ValueKind != JsonValueKind.String ||
                !DtypeBits.TryGetValue(dtype.GetString()!, out var bits))
                throw new InvalidDataException(tensorLabel + " has an unsupported dtype.");
            if (!descriptor.TryGetProperty("shape", out var shapeValue) || !TryUnsignedArray(shapeValue, out var shape))
                throw new InvalidDataException(tensorLabel + " has an invalid shape.");
            if (!descriptor.TryGetProperty("data_offsets", out var offsetsValue) || !TryUnsignedArray(offsetsValue, out var offsets) || offsets.Length != 2)
                throw new InvalidDataException(tensorLabel + " has invalid data offsets.");
            if (offsets[0] > offsets[1] || offsets[1] > payloadBytes)
                throw new InvalidDataException(tensorLabel + " has data offsets outside the payload or in reverse order.");
            var byteLength = offsets[1] - offsets[0];
            if (!MatchesSafeTensorBytes(shape, bits, byteLength))
                throw new InvalidDataException(tensorLabel + " has a byte length that does not match its dtype and shape.");
            tensors.Add(new(item.Name, dtype.GetString()!, shape, offsets, byteLength, file.Path));
        }

        long coveredBytes = 0;
        foreach (var tensor in tensors.OrderBy(tensor => tensor.offsets[0]).ThenBy(tensor => tensor.offsets[1]))
        {
            if (tensor.offsets[0] != coveredBytes)
                throw new InvalidDataException(label + " has a gap or overlap at tensor " + JsonSerializer.Serialize(tensor.name) + ".");
            coveredBytes = tensor.offsets[1];
        }
        if (coveredBytes != payloadBytes)
            throw new InvalidDataException(label + " does not cover the full payload.");
        return new(ExtractMetadata(metadata, file.Path), tensors);
    }

    private static bool MatchesSafeTensorBytes(long[] shape, int bits, long byteLength)
    {
        if (shape.Contains(0))
            return byteLength == 0;
        BigInteger actual = bits, expected = (BigInteger)byteLength * 8;
        foreach (var dimension in shape)
        {
            actual *= dimension;
            if (actual > expected)
                return false;
        }
        return actual == expected;
    }

    private static bool TryUnsignedArray(JsonElement value, out long[] items)
    {
        items = [];
        if (value.ValueKind != JsonValueKind.Array)
            return false;
        var result = new List<long>();
        foreach (var item in value.EnumerateArray())
        {
            if (!TryUnsigned(item, out var number))
                return false;
            result.Add(number);
        }
        items = result.ToArray();
        return true;
    }

    private static bool TryUnsigned(JsonElement item, out long value)
    {
        value = 0;
        if (item.ValueKind != JsonValueKind.Number)
            return false;
        if (item.TryGetInt64(out value))
            return value is >= 0 and <= MaxSafeInteger;
        if (!item.TryGetDouble(out var number) || number is < 0 or > MaxSafeInteger || Math.Truncate(number) != number)
            return false;
        value = (long)number;
        return true;
    }

    internal static SafeIndex ReadSafeIndex(SelectedFile file, CancellationToken token)
    {
        var label = "SafeTensors index " + file.Path;
        var index = ReadBoundedJson(file, label, token);
        if (!index.TryGetProperty("weight_map", out var weightMap) || weightMap.ValueKind != JsonValueKind.Object ||
            !weightMap.EnumerateObject().Any())
            throw new InvalidDataException(label + " must have a nonempty weight_map object.");
        var metadata = index.TryGetProperty("metadata", out var supplied) ? supplied : EmptyObject;
        if (metadata.ValueKind != JsonValueKind.Object || metadata.TryGetProperty("total_size", out var size) && !TryUnsigned(size, out _))
            throw new InvalidDataException(label + " has invalid metadata or total_size.");
        var shards = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var directory = DirectoryPrefix(file.Path);
        foreach (var item in weightMap.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            var reference = item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString()!.Replace('\\', '/') : "";
            var shardPath = directory + reference;
            if (!IsRelativeModelPath(reference) || HasScheme(reference) || shardPath == file.Path)
                throw new InvalidDataException(label + " has an invalid relative shard path for tensor " + JsonSerializer.Serialize(item.Name) + ".");
            if (!shards.TryGetValue(shardPath, out var names))
                shards.Add(shardPath, names = new(StringComparer.Ordinal));
            names.Add(item.Name);
        }
        return new(metadata, shards);
    }

    private static SafeInspection InspectIndex(SelectedFile primary, SafeIndex index, IReadOnlyList<SelectedFile> selection, CancellationToken token)
    {
        var available = selection.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        var warnings = new List<object>();
        var tensors = new List<SafeTensor>();
        var metadata = ExtractMetadata(index.Metadata, primary.Path);
        BigInteger totalSize = 0;
        foreach (var (path, expected) in index.Shards)
        {
            token.ThrowIfCancellationRequested();
            if (!available.TryGetValue(path, out var entry))
            {
                warnings.Add(NativeReport.Warning("safetensors.missing_shard", "Referenced SafeTensors shard was not selected.", path));
                continue;
            }
            SafeHeader header;
            try
            {
                header = ReadSafeHeader(entry, token);
            }
            catch (Exception error) when (IsInputError(error))
            {
                warnings.Add(NativeReport.Warning("safetensors.invalid_shard", error.Message, path));
                continue;
            }
            metadata.AddRange(header.Metadata);
            var missing = new HashSet<string>(expected, StringComparer.Ordinal);
            var unexpected = new List<string>();
            foreach (var tensor in header.Tensors)
            {
                if (!missing.Remove(tensor.name))
                {
                    unexpected.Add(tensor.name);
                    continue;
                }
                tensors.Add(tensor);
                totalSize += tensor.byteLength;
            }
            if (missing.Count == 0 && unexpected.Count == 0)
                continue;
            var details = new List<string>(2);
            if (missing.Count > 0)
                details.Add($"{missing.Count} mapped tensor(s) absent, including {JsonSerializer.Serialize(missing.First())}");
            if (unexpected.Count > 0)
                details.Add($"{unexpected.Count} unmapped tensor(s) in this shard, including {JsonSerializer.Serialize(unexpected[0])}");
            warnings.Add(NativeReport.Warning("safetensors.inconsistent_shard",
                "Shard differs from the index (" + string.Join(". ", details) + ").", path));
        }
        if (warnings.Count == 0 && index.Metadata.TryGetProperty("total_size", out var size) && TryUnsigned(size, out var declared) && totalSize != declared)
            warnings.Add(NativeReport.Warning("safetensors.total_size_mismatch",
                "Index total_size differs from the total tensor bytes in the selected shards.", primary.Path));
        return new(metadata, tensors, warnings);
    }

    private static Dictionary<string, object?> SafeReport(SafeHeader header) => NativeReport.Create("safetensors",
        new() { ["metadataEntries"] = header.Metadata, ["tensors"] = header.Tensors });

    private static Dictionary<string, object?> ParseSafeIndex(SelectedFile file, IReadOnlyList<SelectedFile> selection, CancellationToken token)
    {
        var result = InspectIndex(file, ReadSafeIndex(file, token), selection, token);
        return NativeReport.Create("safetensors", new() { ["metadataEntries"] = result.Metadata, ["tensors"] = result.Tensors },
            result.Warnings.Count == 0 ? "complete" : "partial", result.Warnings);
    }

    private static List<SafeField> ExtractMetadata(JsonElement json, string path) => json.EnumerateObject().Select(item => new SafeField(
        item.Name, item.Value, item.Value.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "object",
        }, path)).ToList();

    private static JsonElement ReadBoundedJson(SelectedFile file, string label, CancellationToken token)
    {
        using var stream = File.OpenRead(file.FullPath);
        if (stream.Length > MaxHeaderBytes)
            throw new InvalidDataException(label + " exceeds the 100 MB inspection limit.");
        return ReadJson(ReadBytes(stream, (int)stream.Length, token), label, token);
    }

    private static JsonElement ReadJson(byte[] bytes, string label, CancellationToken token)
    {
        try
        {
            StrictUtf8.GetCharCount(bytes);
        }
        catch (System.Text.DecoderFallbackException error)
        {
            throw new InvalidDataException(label + " contains invalid UTF-8.", error);
        }
        try
        {
            ReadOnlyMemory<byte> json = bytes;
            if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
                json = json[3..];
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(label + " must be a JSON object.");
            CheckDuplicates(document.RootElement);
            return document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(label + " contains invalid JSON.", error);
        }

        void CheckDuplicates(JsonElement element)
        {
            token.ThrowIfCancellationRequested();
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in element.EnumerateObject())
                {
                    if (!names.Add(item.Name))
                        throw new InvalidDataException(label + " contains duplicate key " + JsonSerializer.Serialize(item.Name) + ".");
                    CheckDuplicates(item.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray())
                    CheckDuplicates(item);
        }
    }

    private static string DirectoryPrefix(string path) => path[..(path.LastIndexOf('/') + 1)];

    private static bool IsRelativeModelPath(string path) =>
        !path.Contains('\0') && !(path.Length > 1 && char.IsAsciiLetter(path[0]) && path[1] == ':') &&
        path.Split('/').All(segment => segment is not ("" or "." or ".."));

    private static bool HasScheme(string value)
    {
        var colon = value.IndexOf(':');
        return colon > 0 && char.IsAsciiLetter(value[0]) &&
            value[..colon].All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '.' or '-');
    }

    private static bool IsSafeIndex(SelectedFile file)
    {
        if (file.Path.EndsWith(".safetensors.index.json", StringComparison.OrdinalIgnoreCase))
            return true;
        using var stream = File.OpenRead(file.FullPath);
        Span<byte> prefix = stackalloc byte[4];
        return LooksLikeJson(prefix[..stream.ReadAtLeast(prefix, prefix.Length, false)]);
    }
}
