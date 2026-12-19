using System.IO;

namespace Inspector.Engine;

internal static partial class GraphParsers
{
    private readonly record struct FlatTable(long Start, long End, long Vtable, int Size);
    private sealed class Flat(ModelBytes bytes)
    {
        internal long Reference(long offset, long minimum)
        {
            var relative = bytes.UInt32(offset);
            var target = offset + relative;
            if (relative < 4 || target < minimum) throw bytes.Invalid("invalid forward offset");
            bytes.Check(target, 4, 4);
            return target;
        }
        internal FlatTable Table(long start)
        {
            var vtable = start - unchecked((int)bytes.UInt32(start));
            if (vtable < 8) throw bytes.Invalid("invalid vtable offset");
            var size = bytes.UInt16(vtable);
            var objectSize = bytes.UInt16(vtable + 2);
            bytes.Check(vtable, size, 2);
            bytes.Check(start, objectSize, 4);
            var end = start + objectSize;
            if (size < 4 || size % 2 != 0 || objectSize < 4 || vtable < end && start < vtable + size)
                throw bytes.Invalid("invalid vtable or object size");
            return new(start, end, vtable, size);
        }
        private long? Field(FlatTable table, int index, int width)
        {
            var entry = 4 + 2 * index;
            if (entry >= table.Size) return null;
            var relative = bytes.UInt16(table.Vtable + entry);
            if (relative == 0) return null;
            var offset = table.Start + relative;
            if (relative < 4 || offset % width != 0 || offset + width > table.End)
                throw bytes.Invalid("field extends outside its table or is unaligned");
            return offset;
        }
        internal uint? UInt(FlatTable table, int index) => Field(table, index, 4) is { } offset ? bytes.UInt32(offset) : null;
        internal int? Int(FlatTable table, int index) => unchecked((int?)UInt(table, index));
        internal int Int8(FlatTable table, int index) => Field(table, index, 1) is { } offset ? unchecked((sbyte)bytes.Byte(offset)) : 0;
        internal bool Boolean(FlatTable table, int index) => Field(table, index, 1) is { } offset && bytes.Byte(offset) != 0;
        internal long? FieldReference(FlatTable table, int index) => Field(table, index, 4) is { } offset ? Reference(offset, table.End) : null;
        internal (long Start, uint Count)? Vector(FlatTable table, int index)
        {
            if (FieldReference(table, index) is not { } offset) return null;
            var count = bytes.UInt32(offset);
            var start = offset + 4;
            bytes.Check(start, 4L * count, 4);
            return (start, count);
        }
        internal List<T> Tables<T>(FlatTable table, int field, Func<FlatTable, int, T> read)
        {
            var values = new List<T>();
            if (Vector(table, field) is not { } vector) return values;
            var end = vector.Start + 4L * vector.Count;
            for (var offset = vector.Start; offset < end; offset += 4)
                values.Add(read(Table(Reference(offset, end)), values.Count));
            return values;
        }
        internal List<int>? Integers(FlatTable table, int field)
        {
            if (Vector(table, field) is not { } vector) return null;
            var values = new List<int>();
            var end = vector.Start + 4L * vector.Count;
            for (var offset = vector.Start; offset < end; offset += 4)
                values.Add(unchecked((int)bytes.UInt32(offset)));
            return values;
        }
        internal string? String(FlatTable table, int index)
        {
            if (FieldReference(table, index) is not { } offset) return null;
            var start = offset + 4;
            var end = start + bytes.UInt32(offset);
            if (bytes.Byte(end) != 0) throw bytes.Invalid("unterminated string");
            return bytes.String(start, end, strict: true);
        }
    }

    private static Dictionary<string, object?> ReadTflite(SelectedFile primary, CancellationToken cancellationToken)
    {
        using var bytes = new ModelBytes(primary, "TFLite FlatBuffer", cancellationToken);
        var reader = new Flat(bytes);
        var root = reader.Table(reader.Reference(0, 8));
        var version = reader.UInt(root, 0) ?? 0;
        var metadata = new List<object> { new { key = "tflite.version", value = version, path = primary.Path } };
        var warnings = new Dictionary<string, object>();
        void Warn(string code, string message) => warnings[code] = NativeReport.Warning("tflite." + code, message, primary.Path);
        if (version != 3)
        {
            Warn("unsupported_version", $"TFLite schema version {version} is unsupported. This inspector reads version 3.");
            return NativeReport.Create("tflite", new() { ["metadataEntries"] = metadata }, "unsupported", warnings.Values);
        }
        var operatorCodes = reader.Tables(root, 1, (table, index) =>
        {
            var code = Math.Max(reader.Int8(table, 0), reader.Int(table, 3) ?? 0);
            var builtin = code == 127 ? null : OperatorCodes.ElementAtOrDefault(code);
            var customCode = reader.String(table, 1);
            var version = reader.Int(table, 2) ?? 1;
            if (builtin is null) Warn("unknown_operator_code", "At least one operator code has no recognized built-in name.");
            else if (builtin is "CUSTOM" or "DELEGATE") Warn("custom_operator", "Custom or delegated operators are listed by code. Their implementations and options are unavailable.");
            return new { index, code, builtin, customCode, version };
        });
        var description = reader.String(root, 3);
        if (description is not null) metadata.Add(new { key = "tflite.description", value = description, path = primary.Path });
        var bufferCount = reader.Vector(root, 4)?.Count ?? 0;
        List<int> Indices(FlatTable table, int field, int count, bool optional = false)
        {
            var indices = reader.Integers(table, field) ?? [];
            if (indices.Any(index => !(optional && index == -1) && (index < 0 || index >= count)))
                throw bytes.Invalid("invalid tensor index");
            return indices;
        }
        var subgraphs = reader.Tables(root, 2, (table, subgraphIndex) =>
        {
            var tensors = reader.Tables(table, 0, (tensor, index) =>
            {
                var shape = reader.Integers(tensor, 0);
                var typeCode = reader.Int8(tensor, 1);
                var dtype = TensorTypes.ElementAtOrDefault(typeCode);
                if (dtype is null) Warn("unknown_tensor_type", "At least one tensor uses an unrecognized data type.");
                var bufferIndex = reader.UInt(tensor, 2) ?? 0;
                if (bufferIndex != 0 && bufferIndex >= bufferCount) throw bytes.Invalid("invalid tensor buffer index");
                var name = reader.String(tensor, 3);
                var hasQuantization = reader.FieldReference(tensor, 4) is not null;
                var variable = reader.Boolean(tensor, 5);
                var sparse = reader.FieldReference(tensor, 6) is not null;
                var shapeSignature = reader.Integers(tensor, 7);
                var hasRank = reader.Boolean(tensor, 8) || shape?.Count > 0;
                var variants = reader.Vector(tensor, 9);
                var externalBufferId = reader.UInt(tensor, 10) ?? 0;
                if (hasQuantization) Warn("quantization", "Quantization descriptors are present. Their parameters are unavailable.");
                if (sparse) Warn("sparsity", "Sparse tensors are identified. Their sparse storage layout is unavailable.");
                if (variants?.Count > 0) Warn("variant_tensors", "Nested variant tensor descriptors are unavailable.");
                if (externalBufferId != 0) Warn("external_buffers", "External weight buffers are unavailable for inspection.");
                return new { index, subgraphIndex, name, dtype, typeCode, shape = shape ?? (hasRank ? [] : null),
                    shapeSignature, hasRank, bufferIndex, externalBufferId, variable, hasQuantization, sparse };
            });
            var inputs = Indices(table, 1, tensors.Count);
            var outputs = Indices(table, 2, tensors.Count);
            var operators = reader.Tables(table, 3, (operation, index) =>
            {
                var opcodeIndex = reader.UInt(operation, 0) ?? 0;
                if (opcodeIndex >= operatorCodes.Count) throw bytes.Invalid("invalid operator code index");
                return new { index, opcodeIndex, inputs = Indices(operation, 1, tensors.Count, true), outputs = Indices(operation, 2, tensors.Count) };
            });
            return new { index = subgraphIndex, name = reader.String(table, 4), tensors, inputs, outputs, operators };
        });
        var legacyMetadata = reader.Vector(root, 5);
        var embeddedMetadata = reader.Vector(root, 6);
        if (legacyMetadata?.Count > 0 || embeddedMetadata?.Count > 0) Warn("embedded_metadata", "Embedded metadata buffers are unavailable for inspection.");
        if (reader.Vector(root, 7)?.Count > 0) Warn("signature_defs", "Signature aliases are unavailable. The subgraph interfaces use tensor indices.");
        var externalGroups = reader.Vector(root, 8);
        var externalBuffers = reader.Vector(root, 9);
        if (externalGroups?.Count > 0 || externalBuffers?.Count > 0) Warn("external_buffers", "External weight buffers are unavailable for inspection.");
        if (subgraphs.Count == 0) Warn("missing_subgraphs", "The model has no subgraphs to inspect.");
        return NativeReport.Create("tflite", new()
        {
            ["metadataEntries"] = metadata,
            ["tensors"] = subgraphs.SelectMany(graph => graph.tensors),
            ["graph"] = new { subgraphs, operatorCodes, bufferCount },
        }, warnings.Count > 0 ? "partial" : "complete", warnings.Values);
    }
// TensorType and BuiltinOperator values from the TensorFlow Lite schema.
// https://github.com/tensorflow/tensorflow/blob/master/tensorflow/compiler/mlir/lite/schema/schema.fbs
    private static readonly string[] TensorTypes = [
  "FLOAT32", "FLOAT16", "INT32", "UINT8", "INT64", "STRING", "BOOL", "INT16",
  "COMPLEX64", "INT8", "FLOAT64", "COMPLEX128", "UINT64", "RESOURCE", "VARIANT",
  "UINT32", "UINT16", "INT4", "BFLOAT16", "INT2", "UINT4", "FLOAT8_E4M3FN", "FLOAT8_E5M2",
];

    private static readonly string[] OperatorCodes = [
  "ADD", "AVERAGE_POOL_2D", "CONCATENATION", "CONV_2D", "DEPTHWISE_CONV_2D",
  "DEPTH_TO_SPACE", "DEQUANTIZE", "EMBEDDING_LOOKUP", "FLOOR", "FULLY_CONNECTED",
  "HASHTABLE_LOOKUP", "L2_NORMALIZATION", "L2_POOL_2D", "LOCAL_RESPONSE_NORMALIZATION", "LOGISTIC",
  "LSH_PROJECTION", "LSTM", "MAX_POOL_2D", "MUL", "RELU",
  "RELU_N1_TO_1", "RELU6", "RESHAPE", "RESIZE_BILINEAR", "RNN",
  "SOFTMAX", "SPACE_TO_DEPTH", "SVDF", "TANH", "CONCAT_EMBEDDINGS",
  "SKIP_GRAM", "CALL", "CUSTOM", "EMBEDDING_LOOKUP_SPARSE", "PAD",
  "UNIDIRECTIONAL_SEQUENCE_RNN", "GATHER", "BATCH_TO_SPACE_ND", "SPACE_TO_BATCH_ND", "TRANSPOSE",
  "MEAN", "SUB", "DIV", "SQUEEZE", "UNIDIRECTIONAL_SEQUENCE_LSTM",
  "STRIDED_SLICE", "BIDIRECTIONAL_SEQUENCE_RNN", "EXP", "TOPK_V2", "SPLIT",
  "LOG_SOFTMAX", "DELEGATE", "BIDIRECTIONAL_SEQUENCE_LSTM", "CAST", "PRELU",
  "MAXIMUM", "ARG_MAX", "MINIMUM", "LESS", "NEG",
  "PADV2", "GREATER", "GREATER_EQUAL", "LESS_EQUAL", "SELECT",
  "SLICE", "SIN", "TRANSPOSE_CONV", "SPARSE_TO_DENSE", "TILE",
  "EXPAND_DIMS", "EQUAL", "NOT_EQUAL", "LOG", "SUM",
  "SQRT", "RSQRT", "SHAPE", "POW", "ARG_MIN",
  "FAKE_QUANT", "REDUCE_PROD", "REDUCE_MAX", "PACK", "LOGICAL_OR",
  "ONE_HOT", "LOGICAL_AND", "LOGICAL_NOT", "UNPACK", "REDUCE_MIN",
  "FLOOR_DIV", "REDUCE_ANY", "SQUARE", "ZEROS_LIKE", "FILL",
  "FLOOR_MOD", "RANGE", "RESIZE_NEAREST_NEIGHBOR", "LEAKY_RELU", "SQUARED_DIFFERENCE",
  "MIRROR_PAD", "ABS", "SPLIT_V", "UNIQUE", "CEIL",
  "REVERSE_V2", "ADD_N", "GATHER_ND", "COS", "WHERE",
  "RANK", "ELU", "REVERSE_SEQUENCE", "MATRIX_DIAG", "QUANTIZE",
  "MATRIX_SET_DIAG", "ROUND", "HARD_SWISH", "IF", "WHILE",
  "NON_MAX_SUPPRESSION_V4", "NON_MAX_SUPPRESSION_V5", "SCATTER_ND", "SELECT_V2", "DENSIFY",
  "SEGMENT_SUM", "BATCH_MATMUL", "PLACEHOLDER_FOR_GREATER_OP_CODES", "CUMSUM", "CALL_ONCE",
  "BROADCAST_TO", "RFFT2D", "CONV_3D", "IMAG", "REAL",
  "COMPLEX_ABS", "HASHTABLE", "HASHTABLE_FIND", "HASHTABLE_IMPORT", "HASHTABLE_SIZE",
  "REDUCE_ALL", "CONV_3D_TRANSPOSE", "VAR_HANDLE", "READ_VARIABLE", "ASSIGN_VARIABLE",
  "BROADCAST_ARGS", "RANDOM_STANDARD_NORMAL", "BUCKETIZE", "RANDOM_UNIFORM", "MULTINOMIAL",
  "GELU", "DYNAMIC_UPDATE_SLICE", "RELU_0_TO_1", "UNSORTED_SEGMENT_PROD", "UNSORTED_SEGMENT_MAX",
  "UNSORTED_SEGMENT_SUM", "ATAN2", "UNSORTED_SEGMENT_MIN", "SIGN", "BITCAST",
  "BITWISE_XOR", "RIGHT_SHIFT", "STABLEHLO_LOGISTIC", "STABLEHLO_ADD", "STABLEHLO_DIVIDE",
  "STABLEHLO_MULTIPLY", "STABLEHLO_MAXIMUM", "STABLEHLO_RESHAPE", "STABLEHLO_CLAMP", "STABLEHLO_CONCATENATE",
  "STABLEHLO_BROADCAST_IN_DIM", "STABLEHLO_CONVOLUTION", "STABLEHLO_SLICE", "STABLEHLO_CUSTOM_CALL", "STABLEHLO_REDUCE",
  "STABLEHLO_ABS", "STABLEHLO_AND", "STABLEHLO_COSINE", "STABLEHLO_EXPONENTIAL", "STABLEHLO_FLOOR",
  "STABLEHLO_LOG", "STABLEHLO_MINIMUM", "STABLEHLO_NEGATE", "STABLEHLO_OR", "STABLEHLO_POWER",
  "STABLEHLO_REMAINDER", "STABLEHLO_RSQRT", "STABLEHLO_SELECT", "STABLEHLO_SUBTRACT", "STABLEHLO_TANH",
  "STABLEHLO_SCATTER", "STABLEHLO_COMPARE", "STABLEHLO_CONVERT", "STABLEHLO_DYNAMIC_SLICE", "STABLEHLO_DYNAMIC_UPDATE_SLICE",
  "STABLEHLO_PAD", "STABLEHLO_IOTA", "STABLEHLO_DOT_GENERAL", "STABLEHLO_REDUCE_WINDOW", "STABLEHLO_SORT",
  "STABLEHLO_WHILE", "STABLEHLO_GATHER", "STABLEHLO_TRANSPOSE", "DILATE", "STABLEHLO_RNG_BIT_GENERATOR",
  "REDUCE_WINDOW", "STABLEHLO_COMPOSITE", "STABLEHLO_SHIFT_LEFT", "STABLEHLO_CBRT", "STABLEHLO_CASE",
];

}
