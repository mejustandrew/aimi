using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Inspector.Engine;

internal static partial class TensorParsers
{
    private const int MaxHeaderBytes = 100_000_000;
    private const long MaxSafeInteger = 9_007_199_254_740_991;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string? Probe(SelectedFile file, ReadOnlySpan<byte> prefix, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (prefix.StartsWith("GGUF"u8))
            return "gguf";
        if (HasNpyMagic(prefix))
            return "npy";
        if (HasZipMagic(prefix) && (file.Path.EndsWith(".npz", StringComparison.OrdinalIgnoreCase) || IsNumpyArchive(file, cancellationToken)))
            return "npz";

        var indexHint = file.Path.EndsWith(".safetensors.index.json", StringComparison.OrdinalIgnoreCase);
        var tensorHint = file.Path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase);
        if (prefix.Length >= 9 && prefix[8] == (byte)'{' &&
            BinaryPrimitives.ReadUInt64LittleEndian(prefix) is >= 2 and <= MaxHeaderBytes)
        {
            try
            {
                var header = ReadSafeHeader(file, cancellationToken);
                if (header.IsMlx)
                    return "mlx";
                if (header.Tensors.Count > 0 || tensorHint)
                    return "safetensors";
            }
            catch (Exception error) when (IsInputError(error))
            {
                // A filename hint still gives malformed inputs an actionable error.
            }
        }

        if (indexHint || LooksLikeJson(prefix))
        {
            try
            {
                var index = ReadSafeIndex(file, cancellationToken);
                if (indexHint || index.Shards.Keys.All(path => path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)))
                    return "safetensors";
            }
            catch (Exception error) when (IsInputError(error))
            {
                // A JSON object alone does not identify a model.
            }
        }
        return null;
    }

    internal static Dictionary<string, object?> Parse(string format, SelectedFile primary,
        IReadOnlyList<SelectedFile> selection, CancellationToken cancellationToken) => format switch
    {
        "gguf" => ParseGguf(primary, cancellationToken),
        "safetensors" => IsSafeIndex(primary) ? ParseSafeIndex(primary, selection, cancellationToken)
            : SafeReport(ReadSafeHeader(primary, cancellationToken)),
        "mlx" => ParseMlx(primary, selection, cancellationToken),
        "npy" => ParseNpy(primary, cancellationToken),
        "npz" => ParseNpz(primary, cancellationToken),
        _ => throw new NotSupportedException($"Unsupported tensor format {format}."),
    };

    private static bool LooksLikeJson(ReadOnlySpan<byte> prefix) =>
        Encoding.UTF8.GetString(prefix).TrimStart('\ufeff', ' ', '\r', '\n', '\t').StartsWith('{');

    private static byte[] ReadBytes(Stream source, int length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var data = new byte[length];
        for (var offset = 0; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            var count = source.Read(data.AsSpan(offset, Math.Min(data.Length - offset, 65536)));
            if (count == 0)
                throw new EndOfStreamException("Unexpected end of model file.");
            offset += count;
        }
        return data;
    }

    private static bool IsInputError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or System.Text.Json.JsonException or DecoderFallbackException;
}
