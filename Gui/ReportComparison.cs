using System.Text.Json;
using Inspector.Engine;

namespace Inspector.Gui;

internal sealed record ComparisonRow(string Name, string Status, string Left, string Right,
    JsonElement? LeftValue, JsonElement? RightValue);

internal static class ReportComparison
{
    internal static IReadOnlyList<ComparisonRow> Compare(JsonElement left, JsonElement right, CancellationToken token)
    {
        if (left.Field("status").Text() == "failed" || right.Field("status").Text() == "failed")
            throw new InvalidOperationException("Choose two successfully inspected reports.");
        var format = left.Field("format").Text();
        if (format.Length == 0 || format != right.Field("format").Text())
            throw new InvalidOperationException("Choose two reports of the same model format.");

        var first = Sections(left, format);
        var second = Sections(right, format);
        var result = new List<ComparisonRow>();
        foreach (var section in first.Keys.Intersect(second.Keys))
        {
            var a = Collect(first[section], token);
            var b = Collect(second[section], token);
            foreach (var key in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                a.TryGetValue(key, out var aValues);
                b.TryGetValue(key, out var bValues);
                var status = aValues is null ? left.Field("status").Text() == "complete" ? "Only in B" : "Observed only in B"
                    : bValues is null ? right.Field("status").Text() == "complete" ? "Only in A" : "Observed only in A"
                    : aValues.Count == bValues.Count && aValues.Zip(bValues).All(pair => JsonElement.DeepEquals(pair.First, pair.Second))
                        ? "Unchanged" : "Changed";
                var aValue = ToValue(aValues);
                var bValue = ToValue(bValues);
                result.Add(new(section + " / " + key, status, ReportPresentation.Preview(aValue ?? default),
                    ReportPresentation.Preview(bValue ?? default), aValue, bValue));
            }
        }
        if (result.Count == 0)
            throw new InvalidOperationException("These reports have no comparable fields.");
        return result;
    }

    private static Dictionary<string, IEnumerable<(string, JsonElement)>> Sections(JsonElement report, string format)
    {
        var sections = new Dictionary<string, IEnumerable<(string, JsonElement)>>();
        var caps = report.Field("capabilities");
        if (caps.Field("metadata").ValueKind == JsonValueKind.True)
            sections["Metadata"] = report.Field("metadataEntries").Items()
                .Select(entry => (entry.Field("key").Text(), entry.Field("value")));
        if (caps.Field("tensors").ValueKind == JsonValueKind.True)
            sections["Tensors"] = report.Field("tensors").Items().Select(tensor => format switch
            {
                "tflite" => ($"Subgraph {tensor.Field("subgraphIndex").Text()} / tensor {tensor.Field("index").Text()}",
                    Except(tensor, "path", "subgraphIndex", "index")),
                "npy" => ("Array", Except(tensor, "name", "path")),
                _ => (tensor.Field("name").Text(), Except(tensor, "name", "path", "subgraphIndex", "index")),
            });

        var graph = report.Field("graph");
        if (format == "openvino")
        {
            sections["Graph"] = graph.Field("layers").Items()
                .Select(layer => ("Layer " + layer.Field("id").Text(), Except(layer, "id")))
                .Concat(graph.Field("edges").Items().Select(edge =>
                    ($"Connection to {edge.Field("toLayer").Text()}/{edge.Field("toPort").Text()}",
                        Only(edge, "fromLayer", "fromPort"))))
                .Concat(graph.Field("interface").Items().Select(port =>
                    ($"{port.Field("direction").Text()} {port.Field("layerId").Text()}/{port.Field("portId").Text()}",
                        Except(port, "direction", "layerId", "portId"))));
            sections["Weights"] = report.Field("weights").Field("ranges").Items().Select(range =>
                ($"{range.Field("layerId").Text()}/{range.Field("kind").Text()}", Only(range, "offset", "size")));
        }
        if (format == "tflite")
            sections["Graph"] = Tflite(graph);
        if (format == "coreml")
            sections["Interface"] = CoreMl(report);
        if (format is "gguf" or "onnx")
        {
            sections["Header"] = Fields(report.Field("header"));
            sections["Memory"] = Memory(report);
        }
        if (format == "gguf")
        {
            var projector = report.Field("projector").Field("report");
            sections["Projector"] = Fields(projector.Field("header"))
                .Select(field => ("Header / " + field.Item1, field.Item2))
                .Concat(projector.Field("metadataEntries").Items()
                    .Select(entry => ("Metadata / " + entry.Field("key").Text(), entry.Field("value"))))
                .Concat(projector.Field("tensors").Items()
                    .Select(tensor => ("Tensor / " + tensor.Field("name").Text(), Except(tensor, "name", "path"))));
        }
        if (format == "onnx")
        {
            sections["Graph"] = Fields(Only(graph, "name"))
                .Concat(graph.Field("interface").Items().Select(port =>
                    (port.Field("direction").Text() + " / " + port.Field("name").Text(), Only(port, "typeDescription", "tensorType"))))
                .Concat(graph.Field("nodes").Items().Select((node, index) =>
                {
                    var name = node.Field("name").Text();
                    return ($"Node / {(name.Length == 0 ? "#" + (index + 1) : name)}",
                        Only(node, "opType", "domain", "inputs", "outputs"));
                }));
            sections["Initializers"] = report.Field("model").Field("graph").Field("initializers").Items()
                .Select(item => (item.Field("name").Text(), Except(item, "name")));
        }

        return sections;
    }

    private static IEnumerable<(string, JsonElement)> Fields(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object
            ? item.EnumerateObject().Select(field => (field.Name, field.Value)) : [];

    private static IEnumerable<(string, JsonElement)> Memory(JsonElement report)
    {
        if (report.Field("capabilities").Field("memory").ValueKind != JsonValueKind.True)
            yield break;
        var (context, _) = MemoryEstimator.Contexts(report);
        var estimate = MemoryEstimator.FromReport(report, context, 1);
        yield return ("Context tokens", JsonSerializer.SerializeToElement(context));
        yield return ("Weights", JsonSerializer.SerializeToElement(estimate.Weights));
        yield return ("KV cache", JsonSerializer.SerializeToElement(estimate.Cache));
        yield return ("Total", JsonSerializer.SerializeToElement(estimate.Total));
    }

    private static IEnumerable<(string, JsonElement)> Tflite(JsonElement graph)
    {
        yield return ("Buffers", graph.Field("bufferCount"));
        var codes = graph.Field("operatorCodes").Items().ToArray();
        foreach (var subgraph in graph.Field("subgraphs").Items())
        {
            var prefix = "Subgraph " + subgraph.Field("index").Text();
            yield return (prefix, Only(subgraph, "name", "inputs", "outputs"));
            foreach (var op in subgraph.Field("operators").Items())
            {
                var code = int.TryParse(op.Field("opcodeIndex").Text(), out var index) && index >= 0 && index < codes.Length
                    ? codes[index] : default;
                yield return ($"{prefix} / operator {op.Field("index").Text()}", JsonSerializer.SerializeToElement(new
                {
                    Code = code.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : code,
                    Connections = Only(op, "inputs", "outputs"),
                }));
            }
        }
    }

    private static IEnumerable<(string, JsonElement)> CoreMl(JsonElement report)
    {
        yield return ("Model specification", Only(report, "specificationVersion", "modelType", "modelTypeField", "isUpdatable"));
        var description = report.Field("description");
        foreach (var record in CoreMlScope("Model", description))
            yield return record;
        foreach (var function in description.Field("functions").Items())
            foreach (var record in CoreMlScope("Function " + function.Field("name").Text(), function))
                yield return record;
    }

    private static IEnumerable<(string, JsonElement)> CoreMlScope(string prefix, JsonElement scope)
    {
        if (scope.ValueKind != JsonValueKind.Object)
            yield break;
        yield return (prefix, Only(scope, "predictedFeatureName", "predictedProbabilitiesName", "defaultFunctionName"));
        foreach (var direction in new[] { "inputs", "outputs", "states", "trainingInputs" })
            foreach (var item in scope.Field(direction).Items())
                yield return ($"{prefix} / {direction} / {item.Field("name").Text()}", Except(item, "name"));
    }

    private static Dictionary<string, List<JsonElement>> Collect(IEnumerable<(string Key, JsonElement Value)> records,
        CancellationToken token)
    {
        var byKey = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        foreach (var (key, value) in records)
        {
            token.ThrowIfCancellationRequested();
            if (value.ValueKind == JsonValueKind.Undefined)
                continue;
            if (!byKey.TryGetValue(key, out var values))
                byKey[key] = values = [];
            values.Add(value);
        }

        // Reorder only repeated names so duplicate descriptors compare as multisets.
        foreach (var values in byKey.Values.Where(entry => entry.Count > 1))
        {
            var sorted = values.OrderBy(value => JsonSerializer.Serialize(Canonical(value), MainWindow.ReportData), StringComparer.Ordinal).ToArray();
            values.Clear();
            values.AddRange(sorted);
        }
        return byKey;
    }

    private static object? Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().OrderBy(field => field.Name, StringComparer.Ordinal)
            .ToDictionary(field => field.Name, field => Canonical(field.Value), StringComparer.Ordinal),
        JsonValueKind.Array => value.Items().Select(Canonical).ToArray(),
        _ => value,
    };

    private static JsonElement? ToValue(List<JsonElement>? values) => values switch
    {
        null => null,
        { Count: 1 } => values[0],
        _ => JsonSerializer.SerializeToElement(values, MainWindow.ReportData),
    };

    private static JsonElement Only(JsonElement value, params string[] fields) =>
        Select(value, field => fields.Contains(field));

    private static JsonElement Except(JsonElement value, params string[] fields) =>
        Select(value, field => !fields.Contains(field));

    private static JsonElement Select(JsonElement value, Predicate<string> include) =>
        JsonSerializer.SerializeToElement(Fields(value).Where(field => include(field.Item1))
            .ToDictionary(field => field.Item1, field => field.Item2, StringComparer.Ordinal), MainWindow.ReportData);
}
