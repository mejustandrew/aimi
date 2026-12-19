namespace Inspector.Engine;

internal static partial class GraphParsers
{
    private static readonly string[] OnnxTypes =
    [
        "undefined", "float32", "uint8", "int8", "uint16", "int16", "int32", "int64", "string", "bool", "float16",
        "float64", "uint32", "uint64", "complex64", "complex128", "bfloat16", "float8e4m3fn", "float8e4m3fnuz",
        "float8e5m2", "float8e5m2fnuz", "uint4", "int4",
    ];
    private sealed record OnnxTensorType(string elementType, List<string> dimensions);
    private sealed record OnnxValue(string name, string typeDescription, OnnxTensorType? tensorType, string docString);
    private sealed record OnnxInitializer(string name, string dataType, List<string> dimensions);
    private sealed record OnnxNode(List<string> inputs, List<string> outputs, string name, string opType, string domain, int attributeCount);
    private sealed record OnnxGraph(string name, List<OnnxValue> inputs, List<OnnxValue> outputs, List<OnnxNode> nodes,
        List<OnnxInitializer> initializers, List<OnnxValue> valueInfos, int sparseInitializerCount)
    {
        public string? docString { get; set; }
        public int initializerCount => initializers.Count;
        public int valueInfoCount => valueInfos.Count;
    }
    private sealed record OnnxOperatorSet(string domain, string version);
    private sealed record OnnxProperty(string key, string value);

    private static string OnnxDtype(ulong value) => value < (ulong)OnnxTypes.Length ? OnnxTypes[(int)value] : "unknown";
    private static string OnnxTypeDescription(string elementType, List<string> shape) =>
        shape.Count == 0 ? $"tensor<{elementType}>" : $"tensor<{elementType}[{string.Join(", ", shape)}]>";

    private static (string Description, OnnxTensorType? Tensor) OnnxType(ModelBytes bytes, ProtoField message, int depth = 0)
    {
        if (depth >= 64) throw bytes.Invalid("type nesting exceeds 64 levels");
        foreach (var alternative in bytes.Message(message))
        {
            switch (alternative.Number)
            {
                case 1 or 8:
                    var dataType = "undefined";
                    var shape = new List<string>();
                    foreach (var field in bytes.Message(alternative))
                    {
                        if (field.Number == 1) dataType = OnnxDtype(bytes.Integer(field));
                        else if (field.Number == 2)
                        {
                            shape = [];
                            foreach (var dimension in bytes.Message(field).Where(item => item.Number == 1))
                            {
                                var value = "?";
                                foreach (var item in bytes.Message(dimension))
                                {
                                    if (item.Number == 1) value = Invariant(bytes.Integer(item));
                                    else if (item.Number == 2) value = bytes.String(item);
                                }
                                shape.Add(value);
                            }
                        }
                    }
                    return (OnnxTypeDescription(dataType, shape), new(dataType, shape));
                case 2 or 9:
                    var element = "unknown";
                    foreach (var item in bytes.Message(alternative).Where(item => item.Number == 1))
                        element = OnnxType(bytes, item, depth + 1).Description;
                    return ($"{(alternative.Number == 2 ? "sequence" : "optional")}<{element}>", null);
                case 3:
                    var key = "unknown";
                    var valueType = "unknown";
                    foreach (var item in bytes.Message(alternative))
                    {
                        if (item.Number == 1) key = OnnxDtype(bytes.Integer(item));
                        else if (item.Number == 2) valueType = OnnxType(bytes, item, depth + 1).Description;
                    }
                    return ($"map<{key}, {valueType}>", null);
            }
        }
        return ("unknown", null);
    }

    private static OnnxValue ReadOnnxValue(ModelBytes bytes, ProtoField message)
    {
        var name = "";
        var doc = "";
        (string Description, OnnxTensorType? Tensor) type = ("unknown", null);
        foreach (var field in bytes.Message(message))
        {
            if (field.Number == 1) name = bytes.String(field);
            else if (field.Number == 2) type = OnnxType(bytes, field);
            else if (field.Number == 3) doc = bytes.String(field);
        }
        return new(name, type.Description, type.Tensor, doc);
    }

    private static OnnxInitializer ReadOnnxInitializer(ModelBytes bytes, ProtoField message)
    {
        var name = "";
        var type = "undefined";
        var dimensions = new List<string>();
        foreach (var field in bytes.Message(message))
        {
            if (field is { Number: 1, Wire: 2 })
            {
                var offset = field.Start;
                while (offset < field.End) dimensions.Add(Invariant(bytes.Varint(ref offset, field.End)));
            }
            else if (field.Number == 1) dimensions.Add(Invariant(bytes.Integer(field)));
            else if (field.Number == 2) type = OnnxDtype(bytes.Integer(field));
            else if (field.Number == 8) name = bytes.String(field);
        }
        return new(name, type, dimensions);
    }

    private static OnnxNode ReadOnnxNode(ModelBytes bytes, ProtoField message)
    {
        var inputs = new List<string>();
        var outputs = new List<string>();
        var name = "";
        var opType = "";
        var domain = "";
        var attributes = 0;
        foreach (var field in bytes.Message(message))
        {
            switch (field.Number)
            {
                case 1: inputs.Add(bytes.String(field)); break;
                case 2: outputs.Add(bytes.String(field)); break;
                case 3: name = bytes.String(field); break;
                case 4: opType = bytes.String(field); break;
                case 5: attributes++; break;
                case 7: domain = bytes.String(field); break;
            }
        }
        return new(inputs, outputs, name, opType, domain, attributes);
    }

    private static OnnxGraph ReadOnnxGraph(ModelBytes bytes, ProtoField message)
    {
        var graph = new OnnxGraph("", [], [], [], [], [], 0) { docString = "" };
        foreach (var field in bytes.Message(message))
        {
            switch (field.Number)
            {
                case 1: graph.nodes.Add(ReadOnnxNode(bytes, field)); break;
                case 2: graph = graph with { name = bytes.String(field) }; break;
                case 5: graph.initializers.Add(ReadOnnxInitializer(bytes, field)); break;
                case 10: graph.docString = bytes.String(field); break;
                case 11: graph.inputs.Add(ReadOnnxValue(bytes, field)); break;
                case 12: graph.outputs.Add(ReadOnnxValue(bytes, field)); break;
                case 13: graph.valueInfos.Add(ReadOnnxValue(bytes, field)); break;
                case 15: graph = graph with { sparseInitializerCount = graph.sparseInitializerCount + 1 }; break;
            }
        }
        return graph;
    }

    private static Dictionary<string, object?> ReadOnnx(SelectedFile primary, CancellationToken cancellationToken)
    {
        using var bytes = new ModelBytes(primary, "ONNX protobuf", cancellationToken);
        var irVersion = "unknown";
        var producerName = "";
        var producerVersion = "";
        var domain = "";
        var modelVersion = "0";
        var docString = "";
        var graph = new OnnxGraph("", [], [], [], [], [], 0);
        var opsets = new List<OnnxOperatorSet>();
        var metadataProps = new List<OnnxProperty>();
        foreach (var field in bytes.Fields(0, bytes.Length))
        {
            switch (field.Number)
            {
                case 1: irVersion = Invariant(bytes.Integer(field)); break;
                case 2: producerName = bytes.String(field); break;
                case 3: producerVersion = bytes.String(field); break;
                case 4: domain = bytes.String(field); break;
                case 5: modelVersion = Invariant(bytes.Integer(field)); break;
                case 6: docString = bytes.String(field); break;
                case 7: graph = ReadOnnxGraph(bytes, field); break;
                case 8:
                    var opset = new OnnxOperatorSet("", "0");
                    foreach (var item in bytes.Message(field))
                    {
                        if (item.Number == 1) opset = opset with { domain = bytes.String(item) };
                        else if (item.Number == 2) opset = opset with { version = Invariant(bytes.Integer(item)) };
                    }
                    opsets.Add(opset);
                    break;
                case 14:
                    var property = new OnnxProperty("", "");
                    foreach (var item in bytes.Message(field))
                    {
                        if (item.Number == 1) property = property with { key = bytes.String(item) };
                        else if (item.Number == 2) property = property with { value = bytes.String(item) };
                    }
                    metadataProps.Add(property);
                    break;
            }
        }
        object Entry(string key, object value, string? elementType = null) => new
        {
            key, valueTypeName = elementType is null ? "string" : "array", arrayElementTypeName = elementType, value,
        };
        var metadata = new List<object>
        {
            Entry("onnx.ir_version", irVersion), Entry("onnx.model_version", modelVersion), Entry("onnx.producer_name", producerName),
            Entry("onnx.producer_version", producerVersion), Entry("onnx.domain", domain), Entry("onnx.graph_name", graph.name),
            Entry("onnx.opsets", opsets.Select(item => $"{(item.domain.Length == 0 ? "ai.onnx" : item.domain)}:{item.version}"), "string"),
            Entry("onnx.initializer_count", Invariant(graph.initializerCount)),
            Entry("onnx.sparse_initializer_count", Invariant(graph.sparseInitializerCount)), Entry("onnx.value_info_count", Invariant(graph.valueInfoCount)),
        };
        if (docString.Length > 0) metadata.Add(Entry("onnx.doc_string", docString));
        metadata.AddRange(metadataProps.Select(prop => Entry(prop.key, prop.value)));
        var modelGraph = new Dictionary<string, object?>
        {
            ["name"] = graph.name, ["inputs"] = graph.inputs, ["outputs"] = graph.outputs, ["nodes"] = graph.nodes,
            ["initializers"] = graph.initializers, ["valueInfos"] = graph.valueInfos, ["initializerCount"] = graph.initializerCount,
            ["sparseInitializerCount"] = graph.sparseInitializerCount, ["valueInfoCount"] = graph.valueInfoCount,
        };
        if (graph.docString is not null) modelGraph["docString"] = graph.docString;
        var items = graph.inputs.Select(item => (item, direction: "Input")).Concat(graph.outputs.Select(item => (item, direction: "Output")))
            .Select(x => new { x.item.name, x.item.typeDescription, x.item.tensorType, x.item.docString, x.direction }).ToArray();
        var warnings = graph.sparseInitializerCount > 0
            ? new[] { NativeReport.Warning("onnx.sparse_initializers", "Sparse initializers were counted. Their tensors are unavailable for inspection.", primary.Path) } : [];
        return NativeReport.Create("onnx", new()
        {
            ["kind"] = "onnx",
            ["header"] = new { irVersion, opsetCount = opsets.Count, metadataCount = metadataProps.Count, inputCount = graph.inputs.Count,
                outputCount = graph.outputs.Count, nodeCount = graph.nodes.Count, initializerCount = graph.initializerCount, fileSize = bytes.Length },
            ["metadataEntries"] = metadata,
            ["graph"] = new { name = graph.name, @interface = items, nodes = graph.nodes, dependencyTrace = OnnxDependencyTrace(graph, cancellationToken) },
            ["model"] = new { irVersion, producerName, producerVersion, domain, modelVersion, docString, opsets, graph = modelGraph, metadataProps },
        }, warnings.Length > 0 ? "partial" : "complete", warnings, new() { ["memory"] = true, ["trace"] = true });
    }
}
