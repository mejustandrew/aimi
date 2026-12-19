using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Inspector.Engine;

internal static partial class GraphParsers
{
    private static bool IsOpenVino(ReadOnlySpan<byte> prefix, SelectedFile file, CancellationToken cancellationToken)
    {
        if (prefix.IsEmpty) return false;
        var encoding = prefix.StartsWith(new byte[] { 255, 254 }) ? Encoding.Unicode
            : prefix.StartsWith(new byte[] { 254, 255 }) ? Encoding.BigEndianUnicode : Encoding.UTF8;
        var text = encoding.GetString(prefix).TrimStart('\ufeff').TrimStart();
        if (!text.StartsWith('<')) return false;
        if (!file.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("<?xml", StringComparison.Ordinal)
            && !text.StartsWith("<!--", StringComparison.Ordinal) && !text.StartsWith("<!DOCTYPE", StringComparison.Ordinal)
            && !text.StartsWith("<net", StringComparison.Ordinal))
            return false;
        try
        {
            using var stream = new IrXmlStream(file.FullPath, cancellationToken);
            using var reader = XmlReader.Create(stream, XmlSettings());
            return reader.MoveToContent() == XmlNodeType.Element && reader.Name == "net" && reader.NamespaceURI.Length == 0
                && reader.GetAttribute("version") is not null;
        }
        catch (XmlException)
        {
            const string markup = @"<!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|<net(?=[\s/>])";
            return Regex.Matches(text, markup, RegexOptions.Singleline, TimeSpan.FromSeconds(1))
                .Any(match => match.Value == "<net");
        }
    }

    private static XmlReaderSettings XmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = 256L * 1024 * 1024,
    };

    private sealed class IrXmlStream(string path, CancellationToken cancellationToken) :
        FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return base.Read(buffer);
        }
    }

    private sealed record IrPort(long id, object[]? shape, string? dtype, string[] names);
    private sealed record IrInterface(string direction, long layerId, long portId, string name, string[] names, object[]? shape, string? dtype);
    private sealed record IrLayer(long id, string type, string name, string? version, IrPort[] inputs, IrPort[] outputs);
    private sealed record IrRange(long LayerId, string Kind, string? Offset, string? Size);

    private static Dictionary<string, object?> ReadOpenVino(SelectedFile primary, IReadOnlyList<SelectedFile> selection,
        CancellationToken cancellationToken)
    {
        using var stream = new IrXmlStream(primary.FullPath, cancellationToken);
        using var reader = XmlReader.Create(stream, XmlSettings());
        XElement? net;
        try { net = XDocument.Load(reader).Root; }
        catch (XmlException error)
        {
            var detail = error.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase)
                ? "XML DTD and entity declarations are prohibited." : "Malformed model XML.";
            throw new InvalidDataException(detail, error);
        }
        if (net?.Name != XName.Get("net") || Attr(net, "version") is not { } version)
            throw new InvalidDataException("Invalid OpenVINO IR net declaration.");
        var warnings = new List<object>();
        void Warn(string code, string message, string? path = null) => warnings.Add(NativeReport.Warning("openvino." + code, message, path ?? primary.Path));
        var name = Attr(net, "name");
        var weightsPath = Path.ChangeExtension(primary.Path, ".bin");
        var weights = selection.FirstOrDefault(file => file != primary && file.Path == weightsPath);
        long? weightLength = weights is null ? null : new FileInfo(weights.FullPath).Length;
        if (version is not ("10" or "11")) Warn("unsupported_version", $"IR version {version} may use layer, interface, or weight declarations outside the supported IR 10 and 11 structures.");
        if (weights is null) Warn("missing_weights", "Select the matching BIN to verify declared weight ranges.", weightsPath);

        var layersElement = Child(net, "layers") ?? throw new InvalidDataException("OpenVINO IR is missing its layers section.");
        var layers = new List<IrLayer>();
        var layerIds = new HashSet<long>();
        var inputPorts = new Dictionary<(long?, long?), IrPort>();
        var outputPorts = new Dictionary<(long?, long?), IrPort>();
        var ranges = new List<IrRange>();
        var inputs = new List<IrInterface>();
        var outputs = new List<IrInterface>();
        var hasNestedGraphs = false;
        foreach (var layer in layersElement.Elements("layer"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = Attr(layer, "type");
            if (Unsigned(Attr(layer, "id")) is not { } id || !layerIds.Add(id) || string.IsNullOrEmpty(type))
                throw new InvalidDataException("OpenVINO IR contains an invalid layer ID, duplicate layer ID, or missing layer type.");
            var data = Child(layer, "data");
            var node = new IrLayer(id, type, Attr(layer, "name") ?? "", Attr(layer, "version"), Ports(layer, "input"),
                Ports(layer, "output", type is "Parameter" or "Const" ? data : null));
            layers.Add(node);
            foreach (var port in node.inputs)
            {
                inputPorts.Add((id, port.id), port);
                if (type == "Result") outputs.Add(InterfacePort("Output", node, port));
            }
            foreach (var port in node.outputs)
            {
                outputPorts.Add((id, port.id), port);
                if (type is "Parameter" or "Input") inputs.Add(InterfacePort("Input", node, port));
            }
            if (type == "Const") ranges.Add(new IrRange(id, "Const", Attr(data, "offset"), Attr(data, "size")));
            foreach (var blob in Child(layer, "blobs")?.Elements() ?? [])
                ranges.Add(new IrRange(id, blob.Name.LocalName, Attr(blob, "offset"), Attr(blob, "size")));
            hasNestedGraphs |= layer.Descendants("layers").Any();
        }

        var edgeSection = Child(net, "edges");
        if (edgeSection is null && inputPorts.Count > 0) Warn("missing_edges", "The IR has input ports but no edges section.");
        var edges = (edgeSection?.Elements("edge") ?? []).Select(edge => new
        {
            fromLayer = Unsigned(Attr(edge, "from-layer")), fromPort = Unsigned(Attr(edge, "from-port")),
            toLayer = Unsigned(Attr(edge, "to-layer")), toPort = Unsigned(Attr(edge, "to-port")),
        }).ToArray();
        var edgesByTarget = new Dictionary<(long?, long?), IrPort?>();
        foreach (var edge in edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (edge.toLayer, edge.toPort);
            if (!outputPorts.TryGetValue((edge.fromLayer, edge.fromPort), out var source) || !inputPorts.ContainsKey(key))
            {
                Warn("invalid_edge", $"An edge references an undeclared output or input port ({Label(edge.fromLayer)}:{Label(edge.fromPort)} to {Label(edge.toLayer)}:{Label(edge.toPort)}).");
                continue;
            }
            if (!edgesByTarget.TryAdd(key, source))
            {
                Warn("invalid_edge", $"Input port {edge.toLayer}:{edge.toPort} has more than one incoming edge.");
                edgesByTarget[key] = null;
            }
        }
        if (hasNestedGraphs) Warn("nested_graphs", "This report covers the top-level layers and weight ranges. Nested graphs are skipped.");
        foreach (var port in outputs)
        {
            if (!edgesByTarget.TryGetValue((port.layerId, port.portId), out var source) || source is null)
            {
                inputs.Add(port);
                continue;
            }
            var names = port.names.Length > 0 ? port.names : source.names;
            inputs.Add(port with { shape = port.shape ?? source.shape, dtype = port.dtype ?? source.dtype,
                names = names, name = names.FirstOrDefault() ?? port.name });
        }
        var inspectedRanges = ranges.Select(range =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = Unsigned(range.Offset);
            var size = Unsigned(range.Size);
            var status = "unverified";
            if (offset is null || size is null || offset + size > 9007199254740991L)
            {
                status = "invalid";
                Warn("invalid_weight_range", $"Layer {range.LayerId} has an invalid {range.Kind} weight offset or size.");
            }
            else if (weightLength is { } length)
            {
                status = offset + size <= length ? "validated" : "out_of_bounds";
                if (status == "out_of_bounds") Warn("weight_range_out_of_bounds", $"Layer {range.LayerId} declares a {range.Kind} weight range beyond the BIN size.", weightsPath);
            }
            return new { layerId = range.LayerId, kind = range.Kind, offset, size, status };
        }).ToArray();
        var metadata = new List<object> { new { key = "openvino.version", value = version, path = primary.Path } };
        if (name is not null) metadata.Add(new { key = "openvino.name", value = name, path = primary.Path });
        return NativeReport.Create("openvino", new()
        {
            ["graph"] = new { name, layers, edges, @interface = inputs },
            ["metadataEntries"] = metadata,
            ["weights"] = new { path = weightsPath, byteLength = weightLength, ranges = inspectedRanges },
        }, warnings.Count > 0 ? "partial" : "complete", warnings);
    }

    private static string? Attr(XElement? element, string name) => (string?)element?.Attribute(name);
    private static XElement? Child(XElement element, string name)
    {
        var matches = element.Elements(name).Take(2).ToArray();
        if (matches.Length > 1) throw new InvalidDataException($"OpenVINO IR contains more than one {name} section in {element.Name}.");
        return matches.FirstOrDefault();
    }
    private static long? Unsigned(string? value) => value is { Length: > 0 } && value.All(char.IsAsciiDigit)
        && long.TryParse(value, out var number) && number <= 9007199254740991L ? number : null;
    private static string Label(long? value) => value is { } number ? Invariant(number) : "null";
    private static object Dimension(string value) => Unsigned(value) is { } number ? number : value == "-1" ? -1 : value;
    private static IrInterface InterfacePort(string direction, IrLayer layer, IrPort port) =>
        new(direction, layer.id, port.id, port.names.FirstOrDefault() ?? layer.name, port.names, port.shape, port.dtype);
    private static IrPort[] Ports(XElement layer, string direction, XElement? data = null)
    {
        var ids = new HashSet<long>();
        return (Child(layer, direction)?.Elements("port") ?? []).Select(port =>
        {
            if (Unsigned(Attr(port, "id")) is not { } id || !ids.Add(id))
                throw new InvalidDataException($"Invalid or duplicate {direction} port ID in OpenVINO layer {Attr(layer, "id")}.");
            var shape = port.Elements("dim").Select(dim => Dimension(dim.Value.Trim())).ToArray();
            var declared = Attr(data, "shape")?.Trim();
            return new IrPort(id, declared is not null ? (declared.Length == 0 ? [] : declared.Split(',').Select(dim => Dimension(dim.Trim())).ToArray())
                : shape.Length == 0 ? null : shape,
                Attr(port, "precision") ?? Attr(data, "element_type") ?? Attr(layer, "precision"),
                Regex.Split(Attr(port, "names") ?? "", @"(?<!\\),").Where(name => name.Length > 0).Select(name => name.Replace("\\,", ",")).ToArray());
        }).ToArray();
    }
}
