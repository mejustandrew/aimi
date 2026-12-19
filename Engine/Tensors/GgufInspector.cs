using System.Globalization;
using System.IO;

namespace Inspector.Engine;

internal static partial class TensorParsers
{
    private static readonly string[] GgufTypes =
        ["uint8", "int8", "uint16", "int16", "uint32", "int32", "float32", "bool", "string", "array", "uint64", "int64", "float64"];

    private static Dictionary<string, object?> ParseGguf(SelectedFile file, CancellationToken cancellationToken)
    {
        using var stream = File.OpenRead(file.FullPath);
        using var reader = new BinaryReader(stream, StrictUtf8);
        if (!ReadBytes(stream, 4, cancellationToken).AsSpan().SequenceEqual("GGUF"u8))
            throw new InvalidDataException("Invalid file signature. Expected GGUF.");
        var version = reader.ReadUInt32();
        if (version is < 2 or > 3)
            throw new InvalidDataException($"Unsupported GGUF version {version}. This viewer supports versions 2 and 3.");

        var tensorCount = BoundedCount(reader.ReadUInt64(), stream.Length / 24, "tensor count");
        var metadataCount = BoundedCount(reader.ReadUInt64(), stream.Length / 12, "metadata count");
        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        var metadataEntries = new List<object>();
        for (var index = 0; index < metadataCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = GgufString(reader, cancellationToken);
            var valueType = reader.ReadUInt32();
            var parsed = ReadGgufValue(reader, valueType, cancellationToken);
            metadata[key] = parsed.Value;
            metadataEntries.Add(new
            {
                key, valueType, valueTypeName = GgufType(valueType),
                arrayElementTypeName = parsed.ElementType, value = parsed.Value,
            });
        }

        var tensors = new List<GgufTensor>();
        for (var index = 0; index < tensorCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = GgufString(reader, cancellationToken);
            var dimensionCount = BoundedCount(reader.ReadUInt32(), Math.Min(1024, (stream.Length - stream.Position) / 8), "dimension count");
            var dimensions = new string[dimensionCount];
            for (var axis = 0; axis < dimensions.Length; axis++)
                dimensions[axis] = reader.ReadUInt64().ToString(CultureInfo.InvariantCulture);
            tensors.Add(new(name, dimensions, reader.ReadUInt32(), reader.ReadUInt64().ToString(CultureInfo.InvariantCulture)));
        }

        var bytesRead = stream.Position;
        var alignment = long.TryParse(Convert.ToString(metadata.GetValueOrDefault("general.alignment"), CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture, out var value) && value > 0 ? value : 32;
        var remainder = bytesRead % alignment;
        if (remainder != 0 && bytesRead > long.MaxValue - (alignment - remainder))
            throw new InvalidDataException("GGUF tensor data offset exceeds the supported range.");
        var tensorDataOffset = remainder == 0 ? bytesRead : bytesRead + (alignment - remainder);
        var tensorPayloadSize = (ulong)Math.Max(0, stream.Length - tensorDataOffset);
        var outOfBounds = tensors.Count(tensor => ulong.Parse(tensor.Offset, CultureInfo.InvariantCulture) >= tensorPayloadSize);

        var type = metadata.GetValueOrDefault("general.type") as string;
        var architecture = metadata.GetValueOrDefault("general.architecture") as string;
        var projectorKeys = new[] { "clip.projector_type", "clip.vision.projector_type", "clip.audio.projector_type",
            "clip.has_llava_projector", "clip.has_minicpmv_projector" };
        var ggufRole = type == "mmproj" || architecture == "clip" && projectorKeys.Any(key => Truthy(metadata.GetValueOrDefault(key)))
            ? "projector" : architecture != "clip" && (string.IsNullOrEmpty(type) || type == "model") ? "model" : "other";
        object[] warnings = outOfBounds == 0 ? [] :
        [
            NativeReport.Warning("gguf.tensor_offsets_out_of_bounds",
                $"{outOfBounds} tensor offset(s) start at or beyond the end of the file. The file may be incomplete.", file.Path),
        ];
        return NativeReport.Create("gguf", new()
        {
            ["kind"] = "gguf",
            ["header"] = new { magic = "GGUF", version, tensorCount, metadataCount, bytesRead, tensorDataOffset, fileSize = stream.Length },
            ["metadata"] = metadata,
            ["metadataEntries"] = metadataEntries,
            ["tensors"] = tensors.Select(tensor => new
            {
                name = tensor.Name, dimensions = tensor.Dimensions, ggmlType = tensor.GgmlType, offset = tensor.Offset,
            }).ToArray(),
            ["ggufRole"] = ggufRole,
        }, warnings.Length == 0 ? "complete" : "partial", warnings, new() { ["memory"] = ggufRole == "model" });
    }

    private sealed record GgufTensor(string Name, string[] Dimensions, uint GgmlType, string Offset);

    private static bool Truthy(object? value) => value switch
    {
        null or false => false,
        string text => text.Length > 0,
        IConvertible item => item.ToDouble(CultureInfo.InvariantCulture) != 0,
        _ => true,
    };

    private static int BoundedCount(ulong value, long maximum, string label)
    {
        if (value > int.MaxValue || maximum < 0 || value > (ulong)maximum)
            throw new InvalidDataException($"Invalid GGUF {label}.");
        return (int)value;
    }

    private static string GgufString(BinaryReader reader, CancellationToken token)
    {
        var length = reader.ReadUInt64();
        var remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        var count = BoundedCount(length, Math.Min(remaining, MaxHeaderBytes), "string length");
        return StrictUtf8.GetString(ReadBytes(reader.BaseStream, count, token));
    }

    private static string GgufType(uint type) => type < GgufTypes.Length ? GgufTypes[type] : $"type_{type}";

    private static (object? Value, string? ElementType, uint? ElementTypeId) ReadGgufValue(BinaryReader reader, uint type, CancellationToken token, int depth = 0)
    {
        if (depth == 64)
            throw new InvalidDataException("GGUF metadata arrays exceed the maximum supported depth.");
        if (type != 9)
            return (ReadGgufScalar(reader, type, token), null, null);

        var elementType = reader.ReadUInt32();
        var minimumElementBytes = elementType switch
        {
            0 or 1 or 7 => 1,
            2 or 3 => 2,
            4 or 5 or 6 => 4,
            8 or 10 or 11 or 12 => 8,
            9 => 12,
            _ => 1,
        };
        var remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        var count = BoundedCount(reader.ReadUInt64(), Math.Max(0, remaining - 8) / minimumElementBytes, "array length");
        var items = new List<object?>();
        for (var index = 0; index < count; index++)
        {
            if ((index & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var item = ReadGgufValue(reader, elementType, token, depth + 1);
            items.Add(elementType == 9
                ? new { type = "array", elementTypeName = item.ElementType, elementType = item.ElementTypeId, value = item.Value }
                : new { type = GgufType(elementType), value = item.Value });
        }
        return (items, GgufType(elementType), elementType);
    }

    private static object? ReadGgufScalar(BinaryReader reader, uint type, CancellationToken token) => type switch
    {
        0 => reader.ReadByte(),
        1 => reader.ReadSByte(),
        2 => reader.ReadUInt16(),
        3 => reader.ReadInt16(),
        4 => reader.ReadUInt32(),
        5 => reader.ReadInt32(),
        6 => Finite(reader.ReadSingle()),
        7 => reader.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("Invalid boolean value in GGUF metadata.") },
        8 => GgufString(reader, token),
        10 => reader.ReadUInt64().ToString(CultureInfo.InvariantCulture),
        11 => reader.ReadInt64().ToString(CultureInfo.InvariantCulture),
        12 => Finite(reader.ReadDouble()),
        _ => throw new InvalidDataException($"Unsupported GGUF value type: {type}"),
    };

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;
}
