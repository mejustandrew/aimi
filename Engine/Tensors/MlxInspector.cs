using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Inspector.Engine;

internal static partial class TensorParsers
{
    private static readonly Regex MlxShard = new(@"^model-\d+-of-\d+\.safetensors$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const string MlxConfigName = "config.json";
    private const string MlxIndexName = "model.safetensors.index.json";
    private const string MlxWeightName = "model.safetensors";
    private sealed record MlxWeights(SelectedFile? Index, SafeIndex? Mapping, List<SelectedFile> Files,
        List<SafeHeader> Headers, List<object> Warnings);
    private sealed record MlxRepository(SelectedFile? Config, MlxWeights? Weights);

    internal static string? ResolveMlxFormat(SelectedFile primary, IReadOnlyList<SelectedFile> selection, string? format, CancellationToken token)
    {
        if (format == "mlx")
            return format;
        if (primary.Name is not (MlxConfigName or MlxIndexName))
            return format;
        var repository = FindMlxRepository(primary, selection, token);
        if (repository.Weights is not null)
            return "mlx";
        if (primary.Name == MlxConfigName && selection.Count == 1)
        {
            try
            {
                var config = ReadMlxConfig(primary, token);
                if (config.TryGetProperty("model_type", out var modelType) && NonEmptyString(modelType) ||
                    config.TryGetProperty("architectures", out var architectures) && architectures.ValueKind == JsonValueKind.Array &&
                    architectures.EnumerateArray().Any(NonEmptyString))
                    return "mlx";
            }
            catch (Exception error) when (IsInputError(error))
            {
                // Configuration alone is optional and an invalid file cannot establish the format.
            }
        }
        return format;
    }

    internal static IReadOnlyList<SelectedFile> ResolveCompanions(string format, SelectedFile primary, IReadOnlyList<SelectedFile> selection, CancellationToken token)
    {
        if (format == "mlx")
        {
            var repository = FindMlxRepository(primary, selection, token);
            if (repository.Weights is null)
                return [];
            var entries = new List<SelectedFile>();
            if (repository.Config is not null && repository.Config.Path != primary.Path)
                entries.Add(repository.Config);
            if (repository.Weights.Index is not null && repository.Weights.Index.Path != primary.Path)
                entries.Add(repository.Weights.Index);
            entries.AddRange(repository.Weights.Files.Where(file => file.Path != primary.Path));
            return entries;
        }
        if (format != "safetensors" || !IsSafeIndex(primary))
            return [];
        try
        {
            var mapping = ReadSafeIndex(primary, token);
            var available = selection.ToDictionary(file => file.Path, StringComparer.Ordinal);
            return mapping.Shards.Keys.Where(available.ContainsKey).Select(path => available[path]).ToArray();
        }
        catch (Exception error) when (IsInputError(error))
        {
            // The final parser call supplies the error for a malformed index input.
            return [];
        }
    }

    private static bool NonEmptyString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());

    private static JsonElement ReadMlxConfig(SelectedFile file, CancellationToken token) =>
        ReadBoundedJson(file, "MLX configuration " + file.Path, token);

    private static MlxRepository FindMlxRepository(SelectedFile primary, IReadOnlyList<SelectedFile> selection, CancellationToken token)
    {
        var directory = DirectoryPrefix(primary.Path);
        var available = selection.Where(file => DirectoryPrefix(file.Path) == directory)
            .ToDictionary(file => file.Name, StringComparer.Ordinal);
        var config = available.GetValueOrDefault(MlxConfigName);
        if (primary.Name != MlxConfigName && primary.Name != MlxIndexName && primary.Name != MlxWeightName && !MlxShard.IsMatch(primary.Name))
            return new(config, null);
        var indexEntry = available.GetValueOrDefault(MlxIndexName);
        var warnings = new List<object>();
        SafeIndex? index = null;
        if (indexEntry is not null)
        {
            try
            {
                index = ReadSafeIndex(indexEntry, token);
            }
            catch (Exception error) when (IsInputError(error))
            {
                warnings.Add(NativeReport.Warning("mlx.invalid_index", error.Message, indexEntry.Path));
            }
        }
        if (index is not null)
        {
            var byPath = selection.ToDictionary(file => file.Path, StringComparer.Ordinal);
            var indexedFiles = index.Shards.Keys.Where(byPath.ContainsKey).Select(path => byPath[path]).ToList();
            if (primary.Path != indexEntry!.Path && primary.Path != config?.Path && !index.Shards.ContainsKey(primary.Path))
                return new(config, null);
            foreach (var file in indexedFiles)
            {
                if (TryReadSafeHeader(file, token)?.IsMlx == true)
                    return new(config, new(indexEntry, index, indexedFiles, [], warnings));
            }
            return new(config, null);
        }

        var weights = new List<SelectedFile>();
        var headers = new List<SafeHeader>();
        var standalone = available.GetValueOrDefault(MlxWeightName);
        IEnumerable<SelectedFile> candidates = available.Values.Where(file => MlxShard.IsMatch(file.Name));
        if (standalone is not null)
            candidates = candidates.Prepend(standalone);
        foreach (var file in candidates)
        {
            if (TryReadSafeHeader(file, token) is not { IsMlx: true } header)
                continue;
            weights.Add(file);
            headers.Add(header);
            if (file == standalone)
                break;
        }
        if (weights.Count == 0 || primary != config && primary != indexEntry && !weights.Contains(primary))
            return new(config, null);
        if (indexEntry is null && weights[0] != standalone)
            warnings.Add(NativeReport.Warning("mlx.missing_index", "Select the SafeTensors index to verify shard coverage.", directory + MlxIndexName));
        return new(config, new(indexEntry, null, weights, headers, warnings));
    }

    private static SafeHeader? TryReadSafeHeader(SelectedFile file, CancellationToken token)
    {
        try
        {
            return ReadSafeHeader(file, token);
        }
        catch (Exception error) when (IsInputError(error))
        {
            return null;
        }
    }

    private static Dictionary<string, object?> ParseMlx(SelectedFile primary, IReadOnlyList<SelectedFile> selection, CancellationToken token)
    {
        var repository = FindMlxRepository(primary, selection, token);
        var weights = repository.Weights;
        var warnings = weights?.Warnings ?? [];
        object? configWarning = null;
        var metadata = new List<SafeField>();
        List<SafeTensor>? tensors = null;
        var configPath = DirectoryPrefix(primary.Path) + MlxConfigName;
        var data = new Dictionary<string, object?>();
        if (repository.Config is not null && (weights is not null || primary == repository.Config))
        {
            try
            {
                var config = ReadMlxConfig(repository.Config, token);
                data["config"] = config;
                metadata.AddRange(ExtractMetadata(config, configPath));
            }
            catch (Exception error) when (IsInputError(error))
            {
                configWarning = NativeReport.Warning("mlx.invalid_config", error.Message, configPath);
            }
        }
        else if (weights is not null)
        {
            configWarning = NativeReport.Warning("mlx.missing_config", "Select the repository configuration to inspect model settings.", configPath);
        }

        if (weights?.Mapping is not null)
        {
            var index = weights.Index!;
            var report = InspectIndex(index, weights.Mapping, selection, token);
            foreach (var field in report.Metadata)
                if (field.path != index.Path && field.key == "format" && !field.value.ValueEquals("mlx"))
                    warnings.Add(NativeReport.Warning("mlx.conflicting_weight_format",
                        "A referenced shard declares the SafeTensors format " + field.value.GetRawText() + ".", field.path));
            warnings.AddRange(report.Warnings);
            metadata.AddRange(report.Metadata);
            tensors = report.Tensors;
        }
        else if (weights is not null)
        {
            foreach (var header in weights.Headers)
                metadata.AddRange(header.Metadata);
            tensors = weights.Headers.SelectMany(header => header.Tensors).ToList();
        }
        else if (primary.Name != MlxConfigName && primary.Name != MlxIndexName && TryReadSafeHeader(primary, token) is { IsMlx: true } header)
        {
            warnings.Add(NativeReport.Warning("mlx.unlinked_weights", "The selected MLX tensor file could not be linked to a repository.", primary.Path));
            tensors = header.Tensors;
            metadata.AddRange(header.Metadata);
        }
        else
        {
            warnings.Add(NativeReport.Warning("mlx.unconfirmed",
                "Configuration alone cannot confirm an MLX repository. Select its SafeTensors weights to check for MLX metadata.", configPath));
        }
        if (configWarning is not null)
            warnings.Add(configWarning);
        data["metadataEntries"] = metadata;
        if (tensors is not null)
            data["tensors"] = tensors;
        return NativeReport.Create("mlx", data, warnings.Count == 0 ? "complete" : "partial", warnings);
    }
}
