using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Inspector.Engine;

public static partial class NativeInspection
{
    private const int JsonPreviewLimit = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions PreviewOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static Dictionary<string, object?> Inventory(IReadOnlyList<SelectedFile> files,
        CancellationToken cancellationToken = default)
    {
        var input = files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        return new()
        {
            ["entries"] = ReadEntries(input, files, cancellationToken),
            ["validation"] = ReadValidation(input, cancellationToken),
        };
    }

    private static IEnumerable<Dictionary<string, object?>> ReadEntries(
        Dictionary<string, SelectedFile> input, IReadOnlyList<SelectedFile> files, CancellationToken token)
    {
        foreach (var file in input.Values.OrderBy(file =>
            IsConfig(file.Path) ? 0 : IsIndex(file.Path) ? 1 : IsTensor(file.Path) ? 2 : 3))
        {
            token.ThrowIfCancellationRequested();
            var info = new FileInfo(file.FullPath);
            var entry = new Dictionary<string, object?>
            {
                ["path"] = file.Path,
                ["size"] = info.Length,
                ["lastModified"] = info.LastWriteTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            };
            try
            {
                if (IsIndex(file.Path))
                {
                    var (metadata, shards) = TensorParsers.ReadSafeIndex(file, token);
                    entry["index"] = new
                    {
                        metadata = metadata.EnumerateObject().Select(property => new
                        {
                            key = property.Name, value = property.Value,
                            valueTypeName = JsonType(property.Value), path = file.Path,
                        }).ToArray(),
                        shards = shards.Select(shard => new
                        {
                            path = shard.Key, expected = shard.Value.Count, selected = input.ContainsKey(shard.Key),
                        }).ToArray(),
                    };
                }
                else if (file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    ReadJsonPreview(file, entry, token);
                else
                {
                    var candidate = IsTensor(file.Path)
                        ? MakeTensor("safetensors", file, [file])
                        : Detect(file, input, files, token);
                    if (candidate is null)
                        entry["inventory"] = "File properties only";
                    else
                        entry["report"] = Export(candidate, token);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                entry["error"] = error.Message;
            }
            yield return entry;
        }
    }

    private static IEnumerable<object> ReadValidation(Dictionary<string, SelectedFile> input, CancellationToken token)
    {
        foreach (var file in input.Values.Where(file => IsIndex(file.Path)))
        {
            token.ThrowIfCancellationRequested();
            Dictionary<string, object?> report;
            try
            {
                var (_, shards) = TensorParsers.ReadSafeIndex(file, token);
                IReadOnlyList<SelectedFile> members = [file, .. shards.Keys.Where(input.ContainsKey).Select(path => input[path])];
                report = Export(MakeTensor("safetensors", file, members), token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Invalid index files already include their read error in entries.
                continue;
            }
            yield return new { path = file.Path, report };
        }
    }

    private static void ReadJsonPreview(SelectedFile file, Dictionary<string, object?> entry, CancellationToken token)
    {
        using var stream = File.OpenRead(file.FullPath);
        if (stream.Length > JsonPreviewLimit)
        {
            entry["inventory"] = "JSON exceeds the 8 MiB preview limit.";
            return;
        }

        // A fixed-length read keeps the preview bounded if the file grows during inspection.
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        var content = bytes.AsMemory();
        if (bytes.AsSpan().StartsWith("\uFEFF"u8))
            content = content[3..];
        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{file.Path} must be a JSON object.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<string[]>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!keys.Add(property.Name))
                throw new InvalidDataException($"{file.Path} contains a duplicate JSON key: {property.Name}.");
            if (rows.Count == 200)
                continue;
            var value = JsonSerializer.Serialize(property.Value, PreviewOptions);
            rows.Add([property.Name, value.Length > 2000 ? value[..2000] + "…" : value]);
        }
        entry["json"] = rows;
        entry["fieldCount"] = keys.Count;
        if (!IsConfig(file.Path))
            return;

        var root = document.RootElement;
        var modelType = root.TryGetProperty("model_type", out var direct) ? direct : default;
        if (modelType.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null &&
            root.TryGetProperty("text_config", out var text) && text.ValueKind == JsonValueKind.Object &&
            text.TryGetProperty("model_type", out var nested))
            modelType = nested;
        var architectures = root.TryGetProperty("architectures", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()).ToArray()
            : [];
        entry["model"] = new { type = modelType.ValueKind == JsonValueKind.String ? modelType.GetString() : "", architectures };
    }

    private static string JsonType(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "object",
    };
}
