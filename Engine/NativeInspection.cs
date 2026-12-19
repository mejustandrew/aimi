using System.Collections;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Inspector.Engine;

public sealed record GgufPair(string ModelPath, string ProjectorPath);

public sealed record NativeModelSelection(
    SelectedFile Primary, string Format, IReadOnlyList<SelectedFile> Files,
    Func<bool, CancellationToken, Dictionary<string, object?>> Inspect);

public static partial class NativeInspection
{
    private sealed class Candidate(string format, SelectedFile primary, IReadOnlyList<SelectedFile> files,
        Func<CancellationToken, Dictionary<string, object?>> inspect)
    {
        public string Format { get; } = format;
        public SelectedFile Primary { get; } = primary;
        public IReadOnlyList<SelectedFile> Files { get; } = files;
        public Dictionary<string, object?>? CachedGguf { get; set; }
        public Dictionary<string, object?> Inspect(CancellationToken cancellationToken) =>
            CachedGguf ?? inspect(cancellationToken);
    }

    public static IEnumerable<Dictionary<string, object?>> Inspect(IReadOnlyList<SelectedFile> files,
        bool sha256 = false, GgufPair? pair = null, CancellationToken cancellationToken = default)
    {
        foreach (var candidate in Resolve(files, pair, cancellationToken))
            yield return candidate.Inspect(sha256, cancellationToken);
    }

    public static IReadOnlyList<NativeModelSelection> Resolve(IReadOnlyList<SelectedFile> files,
        GgufPair? pair = null, CancellationToken cancellationToken = default)
    {
        var candidates = Select(files, pair, cancellationToken);
        if (candidates.Count == 0)
            throw new InvalidDataException("No supported model file found in the selected inputs.");
        return candidates.Select(candidate => new NativeModelSelection(candidate.Primary, candidate.Format,
            candidate.Files, (sha256, token) => Read(candidate, sha256, token))).ToArray();
    }

    private static Dictionary<string, object?> Read(Candidate candidate, bool sha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var report = Export(candidate, token);
            if (sha256 && candidate.Files.Count == 1 && candidate.Format is "gguf" or "onnx")
                report["fileHash"] = Fingerprint(candidate.Primary.FullPath, token);
            return report;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidDataException($"Could not inspect {candidate.Primary.Path}. {error.Message}", error);
        }
    }

    public static object Fingerprint(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(bytes)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(bytes, 0, read);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new { algorithm = "SHA-256", value = Convert.ToHexStringLower(hash.GetHashAndReset()) };
    }

    private static Dictionary<string, object?> Export(Candidate candidate, CancellationToken token) =>
        Export(candidate.Inspect(token), candidate.Files);

    private static Dictionary<string, object?> Export(Dictionary<string, object?> report, IReadOnlyList<SelectedFile> files)
    {
        var result = new Dictionary<string, object?>(report);
        if (files.Count != 1 || report["format"] is not ("gguf" or "onnx"))
            result["inputs"] = files.Select(file => file.Path).ToArray();
        return result;
    }

    private static IReadOnlyList<Candidate> Select(IReadOnlyList<SelectedFile> files, GgufPair? pair, CancellationToken token)
    {
        var detected = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        var claimed = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        var input = files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        foreach (var primary in input.Values.OrderBy(file => ProbeOrder(file.Path)))
        {
            token.ThrowIfCancellationRequested();
            if (IsWeight(primary.Path) && claimed.ContainsKey(primary.Path))
                continue;
            var candidate = Detect(primary, input, files, token);
            if (candidate is null)
                continue;
            if (candidate.Files.Count > 1)
            {
                foreach (var file in candidate.Files)
                {
                    if (!claimed.TryGetValue(file.Path, out var owner))
                        continue;
                    if (candidate.Format == "mlx" && owner.Format == "mlx" &&
                        candidate.Files.Count == owner.Files.Count &&
                        candidate.Files.All(member => claimed.GetValueOrDefault(member.Path) == owner))
                    {
                        candidate = null;
                        break;
                    }
                    throw new InvalidDataException(
                        $"Ambiguous model selection: \"{owner.Primary.Path}\" and \"{primary.Path}\" both claim \"{file.Path}\".");
                }
            }
            if (candidate is null)
                continue;
            if (candidate.Files.Count > 1)
                foreach (var file in candidate.Files)
                    claimed.Add(file.Path, candidate);
            detected.Add(primary.Path, candidate);
        }

        var candidates = files.Select(file => claimed.GetValueOrDefault(file.Path) ?? detected.GetValueOrDefault(file.Path))
            .OfType<Candidate>().Distinct().ToArray();
        return GroupGguf(candidates, pair, token);
    }

    private static bool IsIndex(string path) => path.EndsWith(".safetensors.index.json", StringComparison.OrdinalIgnoreCase);
    private static bool IsTensor(string path) => path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase);
    private static bool IsConfig(string path) => Path.GetFileName(path).Equals("config.json", StringComparison.OrdinalIgnoreCase);
    private static bool IsWeight(string path) => IsTensor(path) || path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);

    private static int ProbeOrder(string path) => IsConfig(path) ? 0 : IsIndex(path) ? 1 : IsWeight(path) ? 3 : 2;
    private static string DirectoryPrefix(string path) => path[..(path.LastIndexOf('/') + 1)];

    private static Candidate? Detect(SelectedFile primary, Dictionary<string, SelectedFile> input,
        IReadOnlyList<SelectedFile> selected, CancellationToken token)
    {
        Span<byte> prefix = stackalloc byte[256];
        int count;
        using (var stream = File.OpenRead(primary.FullPath))
        {
            count = stream.ReadAtLeast(prefix[..9], 9, false);
            if (count == 9 && IsPossibleXml(primary, prefix[..count]))
                count += stream.ReadAtLeast(prefix[count..], prefix.Length - count, false);
        }
        prefix = prefix[..count];
        var tensor = TensorParsers.Probe(primary, prefix, token);
        var graph = GraphParsers.Probe(primary, prefix, token);

        if (tensor is not null && graph is not null)
            throw new InvalidDataException($"Ambiguous model format for {primary.Path}: {tensor}, {graph}");
        if (tensor is null && graph is null)
        {
            switch (Path.GetExtension(primary.Path).ToLowerInvariant())
            {
                case ".onnx": graph = "onnx"; break;
                case ".mlmodel": graph = "coreml"; break;
                case ".safetensors": tensor = "safetensors"; break;
                case ".npy": tensor = "npy"; break;
                case ".npz": tensor = "npz"; break;
            }
            if (IsIndex(primary.Path))
                tensor = "safetensors";
        }
        if (graph is not null)
        {
            var members = new List<SelectedFile> { primary };
            if (graph == "openvino")
            {
                var extension = Path.GetExtension(primary.Path);
                var weightsPath = primary.Path[..(primary.Path.Length - extension.Length)] + ".bin";
                if (weightsPath != primary.Path && input.TryGetValue(weightsPath, out var weights))
                    members.Add(weights);
            }
            return MakeGraph(graph, primary, members);
        }
        if (tensor is "mlx" or "safetensors" || IsConfig(primary.Path))
            tensor = TensorParsers.ResolveMlxFormat(primary, selected, tensor, token);
        if (tensor is null)
            return null;

        var companions = TensorParsers.ResolveCompanions(tensor, primary, selected, token);
        return MakeTensor(tensor, primary, [primary, .. companions]);
    }

    private static bool IsPossibleXml(SelectedFile file, ReadOnlySpan<byte> prefix) =>
        file.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || prefix[0] is
            (byte)'<' or (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or 0xef or 0xff or 0xfe;

    private static Candidate MakeGraph(string format, SelectedFile primary, IReadOnlyList<SelectedFile> files) =>
        new(format, primary, files, token => GraphParsers.Parse(format, primary, files, token));

    private static Candidate MakeTensor(string format, SelectedFile primary, IReadOnlyList<SelectedFile> files) =>
        new(format, primary, files, token => TensorParsers.Parse(format, primary, files, token));

    private static IReadOnlyList<Candidate> GroupGguf(Candidate[] candidates, GgufPair? selection, CancellationToken token)
    {
        var ggufs = candidates.Where(candidate => candidate.Format == "gguf").ToArray();
        if (selection is null && ggufs.Length < 2)
            return candidates;
        var models = new List<Candidate>();
        var projectors = new List<Candidate>();
        foreach (var candidate in ggufs)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                candidate.CachedGguf = candidate.Inspect(token);
                switch (candidate.CachedGguf.GetValueOrDefault("ggufRole"))
                {
                    case "model": models.Add(candidate); break;
                    case "projector": projectors.Add(candidate); break;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Leave unreadable candidates selectable so inspection reports the original error.
            }
        }

        if (selection is not null)
        {
            var model = models.Find(candidate => candidate.Primary.Path == selection.ModelPath);
            var projector = projectors.Find(candidate => candidate.Primary.Path == selection.ProjectorPath);
            if (model is null || projector is null)
                throw new InvalidDataException("Choose a readable GGUF language model and a GGUF multimodal projector.");
            if (!DimensionsMatch(model, projector))
                throw new InvalidDataException("The projector output dimensions do not match the language model embedding length.");
            return [JoinGguf(model, projector)];
        }

        var matches = (from model in models
                       let identity = GgufIdentity(model.Primary.Path)
                       where identity is not null
                       from projector in projectors
                       where GgufIdentity(projector.Primary.Path) == identity && DimensionsMatch(model, projector)
                       select (Model: model, Projector: projector)).ToArray();
        var replacements = new Dictionary<Candidate, Candidate>();
        foreach (var (model, projector) in matches)
        {
            if (matches.Count(match => match.Model == model || match.Projector == projector) != 1)
                continue;
            var joined = JoinGguf(model, projector);
            replacements.Add(model, joined);
            replacements.Add(projector, joined);
        }
        return candidates.Select(candidate => replacements.GetValueOrDefault(candidate, candidate)).Distinct().ToArray();
    }

    private static Candidate JoinGguf(Candidate model, Candidate projector) =>
        new("gguf", model.Primary, [model.Primary, projector.Primary], token =>
        {
            var report = new Dictionary<string, object?>(model.Inspect(token));
            var projected = projector.Inspect(token);
            report["projector"] = new { path = projector.Primary.Path, report = projected };
            if (Equals(report["status"], "complete"))
                report["status"] = projected["status"];
            report["warnings"] = ((IEnumerable)report["warnings"]!).Cast<object>()
                .Concat(((IEnumerable)projected["warnings"]!).Cast<object>()).ToArray();
            return report;
        });

    private static bool DimensionsMatch(Candidate model, Candidate projector)
    {
        static object? Metadata(Candidate candidate, string key) =>
            candidate.CachedGguf?.GetValueOrDefault("metadata") is IDictionary dictionary ? dictionary[key] : null;
        static decimal Number(object? value) =>
            decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Number,
                CultureInfo.InvariantCulture, out var number) ? number : 0;
        var architecture = Metadata(model, "general.architecture");
        var length = Number(Metadata(model, $"{architecture}.embedding_length"));
        if (length == 0)
            return true;
        foreach (var modality in new[] { "vision", "audio" })
        {
            var dimension = Number(Metadata(projector, $"clip.{modality}.projection_dim"));
            if (dimension != 0 && dimension != length)
                return false;
        }
        return true;
    }

    private static string? GgufIdentity(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        name = Regex.Replace(name, @"\.gguf$", "");
        name = Regex.Replace(name, @"^mmproj[-_. ]+", "");
        name = Regex.Replace(name, @"[-_. ]+(?:bf16|f16|fp16|f32|fp32|f64|q\d\w*|iq\d\w*|tq\d\w*)$", "");
        name = Regex.Replace(name, @"[-_. ]+mmproj$", "");
        name = Regex.Replace(name, @"[-_. ]+", "-");
        return name is "" or "mmproj" ? null : DirectoryPrefix(path) + name;
    }
}
