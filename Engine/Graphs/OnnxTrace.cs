using System.Globalization;

namespace Inspector.Engine;

internal static partial class GraphParsers
{
    private static readonly StringComparer OnnxNameComparer = StringComparer.Create(CultureInfo.GetCultureInfo("en-US"), ignoreCase: false);
    private sealed record TraceNode(int id, string name, string label, string opType, string domain,
        List<string> inputs, List<string> outputs, int attributeCount);
    private sealed class TraceTensor(string tensorName)
    {
        public string name { get; } = tensorName;
        public string kind { get; set; } = "Intermediate";
        public string typeDescription { get; set; } = "";
        public List<int> producerNodeIds { get; } = [];
        public List<int> consumerNodeIds { get; } = [];
    }
    private sealed record TraceEdge(string fromType, object from, string toType, object to);
    private sealed record TraceResult(string[] tensorNames, int[] nodeIds, List<TraceEdge> edges,
        Dictionary<string, int> tensorDepths, Dictionary<int, int> nodeDepths);

    private static object OnnxDependencyTrace(OnnxGraph graph, CancellationToken cancellationToken)
    {
        var outputs = graph.outputs.Select(x => x.name).Where(x => x.Length != 0).ToArray();
        var initializers = graph.initializers.Select(x => x.name).Where(x => x.Length != 0).ToArray();
        var initializerSet = initializers.ToHashSet(StringComparer.Ordinal);
        var declared = graph.inputs.Select(x => x.name).Where(x => x.Length != 0).ToArray();
        var inputs = declared.Where(x => !initializerSet.Contains(x)).ToArray();
        var tensors = new Dictionary<string, TraceTensor>(StringComparer.Ordinal);
        TraceTensor Tensor(string name)
        {
            if (!tensors.TryGetValue(name, out var tensor))
                tensors.Add(name, tensor = new TraceTensor(name));
            return tensor;
        }
        foreach (var value in graph.inputs.Where(x => x.name.Length != 0))
        {
            var tensor = Tensor(value.name);
            tensor.kind = initializerSet.Contains(value.name) ? "InitializerInput" : "Input";
            tensor.typeDescription = value.typeDescription;
        }
        foreach (var value in graph.outputs.Where(x => x.name.Length != 0))
        {
            var tensor = Tensor(value.name);
            tensor.kind = "Output";
            tensor.typeDescription = value.typeDescription;
        }
        foreach (var value in graph.valueInfos.Where(x => x.name.Length != 0))
            Tensor(value.name).typeDescription = value.typeDescription;
        foreach (var value in graph.initializers.Where(x => x.name.Length != 0))
        {
            var tensor = Tensor(value.name);
            tensor.kind = tensor.kind == "Input" ? "InitializerInput" : "Initializer";
            tensor.typeDescription = OnnxTypeDescription(value.dataType, value.dimensions);
        }
        var nodes = graph.nodes.Select((node, id) => new TraceNode(id,
            node.name.Length == 0 ? $"node_{id}" : node.name,
            node.name.Length == 0 ? $"{(node.opType.Length == 0 ? "Node" : node.opType)} #{id + 1}" : node.name,
            node.opType.Length == 0 ? "unknown" : node.opType, node.domain,
            node.inputs, node.outputs, node.attributeCount)).ToArray();
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var name in node.inputs.Where(name => name.Length > 0).Distinct(StringComparer.Ordinal))
                Tensor(name).consumerNodeIds.Add(node.id);
            foreach (var name in node.outputs.Where(name => name.Length > 0).Distinct(StringComparer.Ordinal))
                Tensor(name).producerNodeIds.Add(node.id);
        }

        TraceResult Trace(IEnumerable<string> starts, bool forward, bool captureEdges)
        {
            var tensorNames = new HashSet<string>(StringComparer.Ordinal);
            var nodeIds = new HashSet<int>();
            var edges = new List<TraceEdge>();
            var tensorDepths = new Dictionary<string, int>(StringComparer.Ordinal);
            var nodeDepths = new Dictionary<int, int>();
            var queue = new Queue<(string? Name, int NodeId, int Depth)>();
            foreach (var start in starts)
                if (tensorDepths.TryAdd(start, 0)) queue.Enqueue((start, 0, 0));
            while (queue.TryDequeue(out var item))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nextDepth = item.Depth + 1;
                if (item.Name is { } name)
                {
                    tensorNames.Add(name);
                    if (!tensors.TryGetValue(name, out var tensor)) continue;
                    foreach (var nodeId in forward ? tensor.consumerNodeIds : tensor.producerNodeIds)
                    {
                        if (captureEdges) edges.Add(new("tensor", name, "node", nodeId));
                        if (nodeDepths.TryAdd(nodeId, nextDepth)) queue.Enqueue((null, nodeId, nextDepth));
                    }
                }
                else
                {
                    nodeIds.Add(item.NodeId);
                    var node = nodes[item.NodeId];
                    foreach (var nextName in forward ? node.outputs : node.inputs)
                    {
                        if (captureEdges) edges.Add(new("node", item.NodeId, "tensor", nextName));
                        if (tensorDepths.TryAdd(nextName, nextDepth)) queue.Enqueue((nextName, 0, nextDepth));
                    }
                }
            }
            return new(tensorNames.Order(OnnxNameComparer).ToArray(), nodeIds.Order().ToArray(), edges, tensorDepths, nodeDepths);
        }

        object[] Summaries(string[] starts, string[] endpoints, TraceResult fullTrace, bool forward) => endpoints.Select(endpoint =>
        {
            var trace = Trace([endpoint], forward, captureEdges: false);
            return (object)new
            {
                name = endpoint,
                connectedStarts = starts.Where(trace.tensorDepths.ContainsKey).ToArray(),
                initializerNames = trace.tensorNames.Where(name => tensors.GetValueOrDefault(name)?.kind == "Initializer").ToArray(),
                nodeCount = trace.nodeIds.Length,
                tensorCount = trace.tensorNames.Length,
                maxDepth = Math.Max(trace.tensorDepths.Values.DefaultIfEmpty().Max(), trace.nodeDepths.Values.DefaultIfEmpty().Max()),
                opTypes = trace.nodeIds.Select(id => nodes[id].opType).Distinct(StringComparer.Ordinal).Order(OnnxNameComparer).ToArray(),
                isReachableInFullTrace = fullTrace.tensorDepths.ContainsKey(endpoint),
            };
        }).ToArray();
        var forward = Trace(inputs, forward: true, captureEdges: true);
        var backward = Trace(outputs, forward: false, captureEdges: true);
        return new
        {
            graphInputNames = inputs, declaredGraphInputNames = declared, graphOutputNames = outputs, initializerNames = initializers,
            tensors = tensors.Values.OrderBy(tensor => tensor.name, OnnxNameComparer).ToArray(), nodes, forward, backward,
            outputSummaries = Summaries(inputs, outputs, forward, forward: false),
            inputSummaries = Summaries(outputs, inputs, backward, forward: true),
        };
    }
}
