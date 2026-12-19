using System.Text.Json;
using System.Text.RegularExpressions;

namespace Inspector.Engine;

public sealed record Quantization(string Name, double MinimumBits, double MaximumBits);

public sealed record MemoryEstimate(double Weights, double Cache, string Confidence, IReadOnlyList<string> Notes)
{
    public double Overhead => Math.Max(256 * 1024 * 1024, Weights * 0.1);
    public double Total => Weights + Cache + Overhead;
}

public sealed record QuantizationProjection(Quantization Profile, double MinimumFileBytes, double MaximumFileBytes,
    double MinimumTotalBytes, double MaximumTotalBytes, bool Closest);

public static partial class MemoryEstimator
{
    private const double MaxSafeInteger = 9_007_199_254_740_991;
    private const int DefaultContext = 4096;
    private static readonly int[] ContextPresets =
        [512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576];

    public static IReadOnlyList<Quantization> Profiles { get; } = Array.AsReadOnly<Quantization>(
    [
        new("Q2_K", 2.8, 3.2), new("Q3_K_S", 3.3, 3.7), new("Q3_K_M", 3.7, 4.1),
        new("Q3_K_L", 4.1, 4.5), new("Q4_0", 4.4, 4.7), new("Q4_K_S", 4.4, 4.8),
        new("Q4_K_M", 4.7, 5.1), new("Q5_K_S", 5.3, 5.7), new("Q5_K_M", 5.6, 6),
        new("Q6_K", 6.5, 6.9), new("Q8_0", 8.3, 8.7), new("F16 / BF16", 16, 16.4),
    ]);

    public static (MemoryEstimate Minimum, MemoryEstimate Maximum) Manual(double parameters, Quantization quantization,
        long layers, long heads, long key, long value, long context, long sequences, int cacheBytes)
    {
        if (!IsPositiveSafeInteger(parameters) || new[] { layers, heads, key, value, context, sequences }
                .Any(input => !IsPositiveSafeInteger(input)))
            throw new ArgumentOutOfRangeException(nameof(parameters), "Parameters and architecture inputs must be positive integers.");
        if (cacheBytes is not (2 or 4))
            throw new ArgumentOutOfRangeException(nameof(cacheBytes), "KV precision must be 16 or 32 bits.");
        if (!double.IsFinite(quantization.MinimumBits) || !double.IsFinite(quantization.MaximumBits) ||
            quantization.MinimumBits <= 0 || quantization.MaximumBits < quantization.MinimumBits)
            throw new ArgumentOutOfRangeException(nameof(quantization), "Enter positive effective bits per weight.");

        var cache = (double)layers * heads * ((double)key + value) * cacheBytes * context * sequences;
        var minimum = new MemoryEstimate(parameters * quantization.MinimumBits / 8, cache, "Planning estimate", []);
        var maximum = new MemoryEstimate(parameters * quantization.MaximumBits / 8, cache, "Planning estimate", []);
        if (!double.IsFinite(maximum.Total) || maximum.Total > MaxSafeInteger)
            throw new ArgumentOutOfRangeException(nameof(parameters), "Inputs exceed the supported memory calculation range.");
        return (minimum, maximum);
    }

    public static (int Default, IReadOnlyList<int> Choices) Contexts(JsonElement report)
    {
        var declared = report.Field("format").Text() == "gguf" ? Metadata(report, "context_length") : 0;
        var maximum = declared is >= 1 and <= int.MaxValue ? (int)declared : 32768;
        return (declared is >= 1 and <= int.MaxValue ? maximum : DefaultContext,
            ContextPresets.Where(preset => preset < maximum).Append(maximum).ToArray());
    }

    public static MemoryEstimate FromReport(JsonElement report, int context, int sequences)
    {
        if (context <= 0 || sequences <= 0)
            throw new ArgumentOutOfRangeException(nameof(context), "Context and parallel sequences must be positive integers.");

        return report.Field("format").Text() switch
        {
            "gguf" => FromGguf(report, context, sequences),
            "onnx" => FromOnnx(report, context, sequences),
            _ => throw new ArgumentException("Memory estimates are available for GGUF and ONNX models."),
        };
    }

    public static IReadOnlyList<QuantizationProjection> ProjectGguf(JsonElement report, MemoryEstimate current)
    {
        var parameters = 0d;
        foreach (var tensor in report.Field("tensors").Items())
        {
            var dimensions = tensor.Field("dimensions");
            if (dimensions.ValueKind != JsonValueKind.Array || dimensions.GetArrayLength() == 0)
                continue;
            var count = Elements(dimensions);
            if (!IsPositiveSafeInteger(count))
                return [];
            parameters += count;
        }
        if (!IsPositiveSafeInteger(parameters))
            return [];

        var offset = report.Field("header").Field("tensorDataOffset").Number();
        var currentBits = current.Weights * 8 / parameters;
        double Distance(Quantization profile) => Math.Abs((profile.MinimumBits + profile.MaximumBits) / 2 - currentBits);
        var closest = Profiles.Min(Distance);
        return Profiles.Select(profile =>
        {
            var minimum = new MemoryEstimate(parameters * profile.MinimumBits / 8, current.Cache, "", []);
            var maximum = new MemoryEstimate(parameters * profile.MaximumBits / 8, current.Cache, "", []);
            return new QuantizationProjection(profile, minimum.Weights + offset, maximum.Weights + offset,
                minimum.Total, maximum.Total, Distance(profile) == closest);
        }).ToArray();
    }

    private static MemoryEstimate FromGguf(JsonElement report, int context, int sequences)
    {
        var header = report.Field("header");
        var weights = Math.Max(0, header.Field("fileSize").Number() - header.Field("tensorDataOffset").Number());
        var layers = Metadata(report, "block_count");
        var heads = Metadata(report, "attention.head_count");
        var kvHeads = Metadata(report, "attention.head_count_kv");
        var key = Metadata(report, "attention.key_length");
        if (key == 0 && heads > 0)
            key = Metadata(report, "embedding_length") / heads;
        var value = Metadata(report, "attention.value_length");
        if (value == 0)
            value = key;
        var cache = key > 0 && value > 0
            ? layers * (kvHeads > 0 ? kvHeads : heads) * (key + value) * 2 * context * sequences : 0;
        var notes = new List<string> { "KV cache assumes 16-bit keys and values." };
        if (cache == 0)
            notes.Add("The architecture metadata does not specify enough information to calculate KV cache.");
        return new MemoryEstimate(weights, cache, cache > 0 ? "High" : "Medium", notes);
    }

    private static MemoryEstimate FromOnnx(JsonElement report, int context, int sequences)
    {
        var initializers = report.Field("model").Field("graph").Field("initializers").Items().ToArray();
        var weights = 0d;
        var counted = 0;
        foreach (var tensor in initializers)
        {
            var dimensions = tensor.Field("dimensions");
            var bytes = dimensions.ValueKind == JsonValueKind.Array && dimensions.GetArrayLength() > 0
                ? Math.Ceiling(Elements(dimensions) * TypeBytes(tensor.Field("dataType").Text())) : 0;
            if (!double.IsFinite(bytes) || bytes <= 0)
                continue;
            weights += bytes;
            counted++;
        }

        var interfaces = report.Field("graph").Field("interface").Items()
            .Where(item => item.Field("tensorType").ValueKind == JsonValueKind.Object &&
                CacheName().IsMatch(item.Field("name").Text())).ToArray();
        var cacheItems = interfaces.Where(item => item.Field("direction").Text() == "Output").ToArray();
        if (cacheItems.Length == 0)
            cacheItems = interfaces.Where(item => item.Field("direction").Text() == "Input").ToArray();
        var cache = 0d;
        var unknown = false;
        foreach (var item in cacheItems)
        {
            var type = item.Field("tensorType");
            var bytes = TypeBytes(type.Field("elementType").Text());
            if (bytes == 0)
                continue;
            var elements = 1d;
            var hasSequence = false;
            foreach (var dimension in type.Field("dimensions").Items())
            {
                var name = dimension.Text();
                if (dimension.Number() is > 0 and var numeric)
                    elements *= numeric;
                else if (name.Contains("batch", StringComparison.OrdinalIgnoreCase))
                    elements *= sequences;
                else if (name.Contains("sequence", StringComparison.OrdinalIgnoreCase) ||
                         name.Contains("context", StringComparison.OrdinalIgnoreCase))
                {
                    elements *= context;
                    hasSequence = true;
                }
                else
                    unknown = true;
            }
            if (hasSequence && double.IsFinite(elements))
                cache += Math.Ceiling(elements * bytes);
            else if (!double.IsFinite(elements))
                unknown = true;
        }

        var notes = new List<string> { "ONNX weight memory is derived from initializer shapes and data types, including external tensors." };
        if (cacheItems.Length == 0)
            notes.Add("No explicit past or present key/value cache tensors were found.");
        if (unknown)
            notes.Add("Unknown non-batch cache dimensions count as one.");
        return new MemoryEstimate(weights, cache, counted == initializers.Length && cacheItems.Length > 0 && !unknown
            ? "High" : "Medium", notes);
    }

    private static double Metadata(JsonElement report, string field)
    {
        var metadata = report.Field("metadata");
        var architecture = metadata.Field("general.architecture").Text();
        return metadata.Field(architecture.Length > 0 ? architecture + "." + field : field).Number();
    }

    private static double Elements(JsonElement dimensions) =>
        dimensions.Items().Aggregate(1d, (product, size) => product * size.Number());

    private static bool IsPositiveSafeInteger(double value) => value > 0 && value <= MaxSafeInteger && value == Math.Truncate(value);

    private static double TypeBytes(string type) => type switch
    {
        "float32" or "int32" or "uint32" => 4,
        "float64" or "int64" or "uint64" or "complex64" => 8,
        "complex128" => 16,
        "float16" or "bfloat16" or "int16" or "uint16" => 2,
        "uint8" or "int8" or "bool" or "float8e4m3fn" or "float8e4m3fnuz" or "float8e5m2" or "float8e5m2fnuz" => 1,
        "int4" or "uint4" => 0.5,
        _ => 0,
    };

    [GeneratedRegex(@"^(?:present|past_key_values)(?:\.|$).*(?<=\.)(?:key|value)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CacheName();
}
