namespace Inspector.Engine;

internal static partial class GraphParsers
{
    private static readonly Dictionary<int, string> CoreMlModelTypes = new()
    {
        [200] = "pipelineClassifier", [201] = "pipelineRegressor", [202] = "pipeline",
        [300] = "glmRegressor", [301] = "supportVectorRegressor", [302] = "treeEnsembleRegressor",
        [303] = "neuralNetworkRegressor", [304] = "bayesianProbitRegressor",
        [400] = "glmClassifier", [401] = "supportVectorClassifier", [402] = "treeEnsembleClassifier",
        [403] = "neuralNetworkClassifier", [404] = "kNearestNeighborsClassifier",
        [500] = "neuralNetwork", [501] = "itemSimilarityRecommender", [502] = "mlProgram",
        [555] = "customModel", [556] = "linkedModel", [560] = "classConfidenceThresholding",
        [600] = "oneHotEncoder", [601] = "imputer", [602] = "featureVectorizer", [603] = "dictVectorizer",
        [604] = "scaler", [606] = "categoricalMapping", [607] = "normalizer",
        [609] = "arrayFeatureExtractor", [610] = "nonMaximumSuppression", [900] = "identity",
        [2000] = "textClassifier", [2001] = "wordTagger", [2002] = "visionFeaturePrint",
        [2003] = "soundAnalysisPreprocessing", [2004] = "gazetteer", [2005] = "wordEmbedding",
        [2006] = "audioFeaturePrint", [3000] = "serializedModel",
    };
    private sealed class CoreMlMessage : Dictionary<string, object?> { }
    private delegate object CoreMlReader(ModelBytes bytes, ProtoField field, object? previous);
    private sealed record CoreMlField(string Key, CoreMlReader Read, string? Kind = null, bool Repeated = false);
    private sealed class CoreMlSchema : Dictionary<int, CoreMlField> { }
    private sealed record CoreMlEnum(int code, string? name);
    private static object CoreMlUnsigned(ulong value) => value <= 9007199254740991UL ? (object)value : Invariant(value);
    private static object CoreMlSigned(long value) => value is >= -9007199254740991L and <= 9007199254740991L ? (object)value : Invariant(value);
    private static readonly CoreMlReader CoreMlString = (bytes, field, _) => bytes.String(field, strict: true);
    private static readonly CoreMlReader CoreMlUint = (bytes, field, _) => CoreMlUnsigned(bytes.Integer(field));
    private static readonly CoreMlReader CoreMlInt = (bytes, field, _) => CoreMlSigned(unchecked((long)bytes.Integer(field)));
    private static readonly CoreMlReader CoreMlBoolean = (bytes, field, _) => bytes.Integer(field) != 0;
    private static readonly CoreMlReader CoreMlShape = (bytes, field, previous) =>
    {
        var shape = previous as List<object> ?? [];
        if (field.Wire == 0) shape.Add(CoreMlSigned(unchecked((long)field.Value)));
        else
        {
            bytes.Require(field, 2);
            var offset = field.Start;
            while (offset < field.End) shape.Add(CoreMlSigned(unchecked((long)bytes.Varint(ref offset, field.End))));
        }
        return shape;
    };
    private static CoreMlReader CoreMlEnumeration(Dictionary<int, string> names) => (bytes, field, _) =>
    {
        var code = unchecked((int)bytes.Integer(field));
        return new CoreMlEnum(code, names.GetValueOrDefault(code));
    };
    private static CoreMlReader CoreMlNested(CoreMlSchema schema) => (bytes, field, previous) =>
        ReadCoreMlMessage(bytes, bytes.Message(field), schema, previous as CoreMlMessage);
    private static readonly CoreMlReader CoreMlEmpty = CoreMlNested(new());
    private static readonly CoreMlReader CoreMlSizeRange = CoreMlNested(new()
    {
        [1] = new("lowerBound", CoreMlUint), [2] = new("upperBound", CoreMlInt),
    });
    private static readonly CoreMlReader CoreMlImageSize = CoreMlNested(new()
    {
        [1] = new("width", CoreMlUint), [2] = new("height", CoreMlUint),
    });
    private static readonly CoreMlReader CoreMlImage = CoreMlNested(new()
    {
        [1] = new("width", CoreMlInt), [2] = new("height", CoreMlInt),
        [3] = new("colorSpace", CoreMlEnumeration(new() { [10] = "GRAYSCALE", [20] = "RGB", [30] = "BGR", [40] = "GRAYSCALE_FLOAT16" })),
        [21] = new("flexibility", CoreMlNested(new() { [1] = new("sizes", CoreMlImageSize, Repeated: true) }), "enumeratedSizes"),
        [31] = new("flexibility", CoreMlNested(new() { [1] = new("widthRange", CoreMlSizeRange), [2] = new("heightRange", CoreMlSizeRange) }), "imageSizeRange"),
    });
    private static CoreMlMessage CoreMlFloatValue(ModelBytes bytes, ProtoField field, int wire)
    {
        bytes.Require(field, wire);
        var bits = bytes.Fixed(field.Start, wire == 5 ? 4 : 8);
        if (wire == 5)
        {
            var number = BitConverter.UInt32BitsToSingle((uint)bits);
            return new() { ["value"] = float.IsFinite(number) ? (double)number : null };
        }
        var value = BitConverter.UInt64BitsToDouble(bits);
        return new() { ["value"] = double.IsFinite(value) ? value : null };
    }
    private static readonly CoreMlReader CoreMlMultiArray = CoreMlNested(new()
    {
        [1] = new("shape", CoreMlShape),
        [2] = new("dataType", CoreMlEnumeration(new() { [65552] = "FLOAT16", [65568] = "FLOAT32", [65600] = "DOUBLE", [131080] = "INT8", [131104] = "INT32" })),
        [21] = new("flexibility", CoreMlNested(new() { [1] = new("shapes", CoreMlNested(new() { [1] = new("shape", CoreMlShape) }), Repeated: true) }), "enumeratedShapes"),
        [31] = new("flexibility", CoreMlNested(new() { [1] = new("sizeRanges", CoreMlSizeRange, Repeated: true) }), "shapeRange"),
        [41] = new("defaultOptionalValue", (bytes, field, _) => new CoreMlMessage { ["value"] = unchecked((int)bytes.Integer(field)) }, "int"),
        [51] = new("defaultOptionalValue", (bytes, field, _) => CoreMlFloatValue(bytes, field, 5), "float"),
        [61] = new("defaultOptionalValue", (bytes, field, _) => CoreMlFloatValue(bytes, field, 1), "double"),
    });
    private static readonly CoreMlReader CoreMlDictionary = CoreMlNested(new()
    {
        [1] = new("keyType", CoreMlEmpty, "int64"), [2] = new("keyType", CoreMlEmpty, "string"),
    });
    private static readonly CoreMlReader CoreMlSequence = CoreMlNested(new()
    {
        [1] = new("elementType", CoreMlEmpty, "int64"), [3] = new("elementType", CoreMlEmpty, "string"), [101] = new("sizeRange", CoreMlSizeRange),
    });
    private static readonly CoreMlReader CoreMlFeature = CoreMlNested(new()
    {
        [1] = new("name", CoreMlString), [2] = new("shortDescription", CoreMlString),
        [3] = new("type", CoreMlNested(new()
        {
            [1] = new("value", CoreMlEmpty, "int64"), [2] = new("value", CoreMlEmpty, "double"), [3] = new("value", CoreMlEmpty, "string"),
            [4] = new("value", CoreMlImage, "image"), [5] = new("value", CoreMlMultiArray, "multiArray"), [6] = new("value", CoreMlDictionary, "dictionary"),
            [7] = new("value", CoreMlSequence, "sequence"), [8] = new("value", CoreMlNested(new() { [1] = new("arrayType", CoreMlMultiArray) }), "state"),
            [1000] = new("isOptional", CoreMlBoolean),
        })),
    });
    private static readonly CoreMlReader CoreMlFunction = CoreMlNested(new()
    {
        [1] = new("name", CoreMlString), [2] = new("inputs", CoreMlFeature, Repeated: true), [3] = new("outputs", CoreMlFeature, Repeated: true),
        [4] = new("predictedFeatureName", CoreMlString), [5] = new("predictedProbabilitiesName", CoreMlString), [6] = new("states", CoreMlFeature, Repeated: true),
    });
    private static readonly CoreMlReader CoreMlMetadata = CoreMlNested(new()
    {
        [1] = new("shortDescription", CoreMlString), [2] = new("versionString", CoreMlString), [3] = new("author", CoreMlString), [4] = new("license", CoreMlString),
        [100] = new("userDefined", CoreMlNested(new() { [1] = new("key", CoreMlString), [2] = new("value", CoreMlString) }), Repeated: true),
    });
    private static readonly CoreMlSchema CoreMlDescription = new()
    {
        [1] = new("inputs", CoreMlFeature, Repeated: true), [10] = new("outputs", CoreMlFeature, Repeated: true),
        [11] = new("predictedFeatureName", CoreMlString), [12] = new("predictedProbabilitiesName", CoreMlString),
        [13] = new("states", CoreMlFeature, Repeated: true), [20] = new("functions", CoreMlFunction, Repeated: true),
        [21] = new("defaultFunctionName", CoreMlString), [50] = new("trainingInputs", CoreMlFeature, Repeated: true),
        [100] = new("metadata", CoreMlMetadata),
    };

    private static CoreMlMessage ReadCoreMlMessage(ModelBytes bytes, IEnumerable<ProtoField> fields, CoreMlSchema schema, CoreMlMessage? previous)
    {
        var result = previous ?? new CoreMlMessage();
        foreach (var field in fields)
        {
            if (!schema.TryGetValue(field.Number, out var descriptor)) continue;
            var prior = result.GetValueOrDefault(descriptor.Key);
            if (descriptor.Repeated)
            {
                var list = prior as List<CoreMlMessage> ?? [];
                list.Add((CoreMlMessage)descriptor.Read(bytes, field, null));
                result[descriptor.Key] = list;
            }
            else if (descriptor.Kind is { } kind)
            {
                var priorMessage = prior as CoreMlMessage;
                var message = (CoreMlMessage)descriptor.Read(bytes, field, Equals(priorMessage?.GetValueOrDefault("kind"), kind) ? priorMessage : null);
                message["kind"] = kind;
                result[descriptor.Key] = message;
            }
            else result[descriptor.Key] = descriptor.Read(bytes, field, prior);
        }
        return result;
    }

    private static Dictionary<string, object?> ReadCoreMl(SelectedFile primary, CancellationToken cancellationToken)
    {
        using var bytes = new ModelBytes(primary, "Core ML protobuf", cancellationToken);
        var warnings = new Dictionary<string, object>();
        void Partial(string code, string message) => warnings[code] = NativeReport.Warning("coreml." + code, message, primary.Path);
        ulong specificationVersion = 0;
        var isUpdatable = false;
        CoreMlMessage? description = null;
        int? modelTypeField = null;
        int? unknownTypeField = null;
        foreach (var field in bytes.Fields(0, bytes.Length))
        {
            if (field.Number == 1) specificationVersion = bytes.Integer(field);
            else if (field.Number == 2) description = ReadCoreMlMessage(bytes, bytes.Message(field), CoreMlDescription, description);
            else if (field.Number == 10) isUpdatable = bytes.Integer(field) != 0;
            else if (CoreMlModelTypes.ContainsKey(field.Number)) { bytes.Require(field, 2); modelTypeField = field.Number; }
            else if (field is { Number: >= 200, Wire: 2 }) unknownTypeField = field.Number;
        }
        if (specificationVersion is 0 or > int.MaxValue) throw bytes.Invalid("invalid specification version");
        if (description is null) throw bytes.Invalid("missing model description");
        if (modelTypeField is null && unknownTypeField is null) throw bytes.Invalid("missing model type");
        if (specificationVersion > 10)
            Partial("specification_version", $"Specification version {specificationVersion} is newer than the inspected schema.");

        void NormalizeFeatures(CoreMlMessage interfaceDescription, params string[] keys)
        {
            foreach (var key in keys)
            {
                var features = interfaceDescription.GetValueOrDefault(key) as List<CoreMlMessage> ?? [];
                interfaceDescription[key] = features;
                foreach (var feature in features)
                {
                    if (feature.GetValueOrDefault("name") is not string { Length: > 0 } || feature.GetValueOrDefault("type") is not CoreMlMessage rawType)
                        throw bytes.Invalid("feature requires a name and type");
                    var type = rawType.GetValueOrDefault("value") as CoreMlMessage ?? new() { ["kind"] = "unknown" };
                    feature["type"] = type;
                    feature["isOptional"] = rawType.GetValueOrDefault("isOptional") ?? false;
                    var unsupported = type.GetValueOrDefault("kind") switch
                    {
                        "unknown" => true,
                        "image" => type.GetValueOrDefault("colorSpace") is not CoreMlEnum { name: not null },
                        "multiArray" => type.GetValueOrDefault("dataType") is not CoreMlEnum { name: not null },
                        "state" => type.GetValueOrDefault("arrayType") is not CoreMlMessage array || array.GetValueOrDefault("dataType") is not CoreMlEnum { name: not null },
                        "dictionary" => !type.ContainsKey("keyType"),
                        "sequence" => !type.ContainsKey("elementType"),
                        _ => false,
                    };
                    if (unsupported) Partial("feature_type", "One or more features have an unsupported or incomplete type description.");
                }
            }
        }
        description.Remove("metadata", out var rawMetadata);
        var functions = description.GetValueOrDefault("functions") as List<CoreMlMessage> ?? [];
        description["functions"] = functions;
        NormalizeFeatures(description, "inputs", "outputs", "states", "trainingInputs");
        foreach (var function in functions)
        {
            if (function.GetValueOrDefault("name") is not string { Length: > 0 }) throw bytes.Invalid("function requires a name");
            NormalizeFeatures(function, "inputs", "outputs", "states");
        }
        var defaultFunction = description.GetValueOrDefault("defaultFunctionName") as string;
        if ((functions.Count > 0 || !string.IsNullOrEmpty(defaultFunction))
            && !functions.Any(function => Equals(function.GetValueOrDefault("name"), defaultFunction)))
            throw bytes.Invalid("default function is absent from the function descriptions");
        if ((functions.Count > 0 ? functions : [description]).Any(item => item.GetValueOrDefault("outputs") is List<CoreMlMessage> { Count: 0 }))
            Partial("model_interface", "One or more Core ML interfaces declare no outputs.");
        var modelType = modelTypeField is { } typeField ? CoreMlModelTypes[typeField] : null;
        if (modelType is null) Partial("model_type", $"Unrecognized Core ML model type field {unknownTypeField}.");
        else if (modelType is "linkedModel" or "serializedModel")
            Partial("model_payload", "Only the declared interface and metadata are available for this Core ML model type.");
        var result = new Dictionary<string, object?>
        {
            ["specificationVersion"] = specificationVersion, ["modelType"] = modelType, ["modelTypeField"] = modelTypeField ?? unknownTypeField,
            ["isUpdatable"] = isUpdatable, ["description"] = description,
        };
        if (rawMetadata is CoreMlMessage metadata)
        {
            var userDefined = new Dictionary<string, object?>();
            if (metadata.GetValueOrDefault("userDefined") is List<CoreMlMessage> properties)
                foreach (var entry in properties) userDefined[(string?)entry.GetValueOrDefault("key") ?? ""] = entry.GetValueOrDefault("value") ?? "";
            metadata["userDefined"] = userDefined;
            result["metadata"] = metadata;
            result["metadataEntries"] = metadata.Where(item => item.Key != "userDefined")
                .Concat(userDefined.Select(item => KeyValuePair.Create("userDefined." + item.Key, item.Value)))
                .Select(item => new { key = item.Key, value = item.Value, valueTypeName = "string", path = primary.Path }).ToArray();
        }
        return NativeReport.Create("coreml", result, modelType is null ? "unsupported" : warnings.Count > 0 ? "partial" : "complete", warnings.Values);
    }
}
