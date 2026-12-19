using System.Text.Json;
using Inspector.Engine;

namespace Inspector.Gui;

internal sealed record ReportSection(string Title, Func<ReportRow[]> Build);

internal sealed record ReportRow(string Name, string Summary, JsonElement Value, JsonElement Nested = default)
{
    public string Detail
    {
        get
        {
            if (Value.ValueKind == JsonValueKind.Undefined)
                return Summary;
            var raw = Value.GetRawText();
            return raw.Length > 300_000 ? raw[..300_000] + "\n… (full value is available in the JSON export)"
                : JsonSerializer.Serialize(Value, MainWindow.ReportJson);
        }
    }
}

internal static class ReportPresentation
{
    internal static IReadOnlyList<ReportSection> Sections(JsonElement report)
    {
        var sections = new List<ReportSection>();
        var graph = report.Field("graph");
        var description = report.Field("description");
        var files = report.Field("entries");
        if (files.ValueKind != JsonValueKind.Array)
            files = report.Field("files");

        if (files.ValueKind == JsonValueKind.Array)
            sections.Add(new("Files", () => files.Items().Select(InventoryRow).ToArray()));
        sections.Add(new("Overview", () => SummaryRows(report)));
        Add("Warnings", report.Field("warnings"), "code", "message");
        Add("Metadata", report.Field("metadataEntries"), "key", "value");
        Add("Tensors / arrays", report.Field("tensors"), "name", "dtype", "typeName", "shape", "dimensions", "path");
        Add("Graph interface", graph.Field("interface"), "name", "direction", "typeDescription", "ports");
        Add("Nodes", graph.Field("nodes"), "name", "opType", "inputs", "outputs");
        Add("Initializers", report.Field("model").Field("graph").Field("initializers"), "name", "dataType", "dimensions");
        Add("Layers", graph.Field("layers"), "name", "type", "version");
        Add("Connections", graph.Field("edges"), "toLayer", "fromLayer", "fromPort", "toPort");
        Add("Weight ranges", report.Field("weights").Field("ranges"), "layerName", "kind", "offset", "size");
        Add("Subgraphs", graph.Field("subgraphs"), "name", "inputs", "outputs");
        Add("Operator codes", graph.Field("operatorCodes"), "builtin", "customCode", "version");
        foreach (var subgraph in graph.Field("subgraphs").Items())
        {
            var index = subgraph.Field("index").Text();
            Add($"Subgraph {index} operators", subgraph.Field("operators"), "index", "opcodeIndex", "inputs", "outputs");
            Add($"Subgraph {index} tensors", subgraph.Field("tensors"), "name", "type", "shape", "buffer");
        }
        Add("Index validation", report.Field("validation"), "path", "report");
        Add("Shards", report.Field("shards"), "path", "status", "tensorCount");
        Add("Model inputs", report.Field("inputs"), "name");
        if (description.ValueKind == JsonValueKind.Object)
        {
            Add("Core ML inputs", description.Field("inputs"), "name", "type");
            Add("Core ML outputs", description.Field("outputs"), "name", "type");
            Add("Core ML state", description.Field("states"), "name", "type");
            Add("Core ML training inputs", description.Field("trainingInputs"), "name", "type");
            Add("Core ML functions", description.Field("functions"), "name", "inputs", "outputs");
        }
        var projector = report.Field("projector");
        if (projector.Field("report") is { ValueKind: JsonValueKind.Object } projectorReport)
        {
            sections.Add(new("Projector report", () => [new ReportRow(projector.Field("path").Text(),
                "Open the companion report", projector, projectorReport)]));
            Add("Projector metadata", projectorReport.Field("metadataEntries"), "key", "value");
            Add("Projector tensors", projectorReport.Field("tensors"), "name", "dimensions", "ggmlType", "offset");
        }
        var trace = graph.Field("dependencyTrace");
        if (trace.ValueKind == JsonValueKind.Object)
        {
            Add("Forward trace", trace.Field("outputSummaries"), "name", "isReachableInFullTrace", "nodeCount");
            Add("Backward trace", trace.Field("inputSummaries"), "name", "isReachableInFullTrace", "nodeCount");
            Add("Trace tensors", trace.Field("tensors"), "name", "kind", "typeDescription", "producerNodeIds", "consumerNodeIds");
            sections.Add(new("Dependency paths", () => Rows(trace, "forward", "backward")));
        }
        return sections;

        void Add(string title, JsonElement source, string identity, params string[] labels)
        {
            if (source.ValueKind == JsonValueKind.Array && source.GetArrayLength() > 0)
                sections.Add(new(title, () => source.Items().Select((item, index) => MakeRow(item, index, identity, labels)).ToArray()));
        }
    }

    private static ReportRow InventoryRow(JsonElement entry)
    {
        var result = entry.Field("result");
        var nested = result.ValueKind == JsonValueKind.Object ? result.Field("report") : entry.Field("report");
        var details = new[] { entry.Field("size").Text() is { Length: > 0 } size ? size + " bytes" : "",
            entry.Field("lastModified").Text(), nested.Field("format").Text(),
            entry.Field("error").Text(), result.Field("error").Text(), entry.Field("model").Field("type").Text() };
        return new ReportRow(entry.Field("path").Text(), string.Join("  •  ", details.Where(text => text.Length > 0)), entry, nested);
    }

    private static ReportRow[] SummaryRows(JsonElement report)
    {
        var overview = new List<ReportRow>();
        foreach (var key in new[] { "format", "status", "ggufRole", "specificationVersion", "modelType", "fileHash", "capabilities", "revision" })
            if (report.Field(key) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
                overview.Add(new(key, Preview(value), value));
        if (report.Field("header") is { ValueKind: JsonValueKind.Object } header)
            overview.AddRange(header.EnumerateObject().Select(field => new ReportRow(field.Name, Preview(field.Value), field.Value)));
        foreach (var key in new[] { "tensors", "metadataEntries", "entries", "files", "graph", "weights", "description", "config", "index", "projector" })
            if (report.Field(key) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
                overview.Add(new(key, value.ValueKind == JsonValueKind.Array ? $"{value.GetArrayLength():N0} entries" : Preview(value), value));
        return overview.ToArray();
    }

    private static ReportRow[] Rows(JsonElement parent, params string[] keys) => keys.Select(key =>
    {
        var value = parent.Field(key);
        return new ReportRow(key, Preview(value), value);
    }).ToArray();

    private static ReportRow MakeRow(JsonElement item, int index, string identity, string[] labels)
    {
        var key = item.Field(identity).Text();
        if (key.Length == 0)
            key = item.Field("endpoint").Text();
        if (key.Length == 0)
            key = (index + 1).ToString("N0");
        var summary = string.Join("  •  ", labels.Select(label => Preview(item.Field(label)))
            .Where(text => text.Length > 0));
        return new ReportRow(key, summary.Length == 0 ? Preview(item) : summary, item, item.Field("report"));
    }

    internal static string Preview(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return "";
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 24)
            return $"{value.GetArrayLength():N0} entries";
        const int length = 220;
        var text = value.Text();
        return text.Length <= length ? text : text[..length] + "…";
    }
}
