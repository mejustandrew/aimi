using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Inspector.Engine;

internal static partial class TensorParsers
{
    private sealed class UnsupportedNumpyException(string message) : Exception(message);
    private static readonly Regex NpyScalar = new(@"^[<>|=]?([biufcmMSUV])(\d+)(\[[^\[\]]+\])?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex NpyObject = new(@"^[<>|=]?O\d*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static bool HasNpyMagic(ReadOnlySpan<byte> prefix) =>
        prefix.Length >= 6 && prefix[0] == 0x93 && prefix[1..].StartsWith("NUMPY"u8);

    private sealed record NpyTensor(string name, string path, long[] shape, object dtype, bool fortranOrder,
        string order, long? byteLength, string version);

    private static Dictionary<string, object?> ParseNpy(SelectedFile file, CancellationToken token)
    {
        using var stream = File.OpenRead(file.FullPath);
        NpyTensor tensor;
        try
        {
            tensor = ReadNpy(stream, stream.Length, file.Name, file.Path, token);
        }
        catch (UnsupportedNumpyException error)
        {
            return UnsupportedNumpy("npy", error.Message, file.Path);
        }
        object[] warnings = tensor.byteLength is null ? [ObjectArrayWarning(file.Path)] : [];
        return NativeReport.Create("npy", new()
        {
            ["tensors"] = new[] { tensor },
            ["metadataEntries"] = new[] { new { key = "npy.version", value = tensor.version, path = file.Path } },
        }, warnings.Length == 0 ? "complete" : "partial", warnings);
    }

    private static object ObjectArrayWarning(string path) => NativeReport.Warning("numpy.object_array",
        "The array metadata is available. Its pickled object data is unsupported.", path);

    private static Dictionary<string, object?> UnsupportedNumpy(string format, string message, string path) =>
        NativeReport.Create(format, new(), "unsupported", [NativeReport.Warning(format + ".unsupported", message, path)]);

    private static NpyTensor ReadNpy(Stream stream, long length, string name, string path, CancellationToken token)
    {
        var magic = ReadBytes(stream, 8, token);
        if (!HasNpyMagic(magic))
            throw new InvalidDataException("Invalid NPY signature.");
        var major = magic[6];
        var version = $"{major}.{magic[7]}";
        if (major is < 1 or > 3 || magic[7] != 0)
            throw new UnsupportedNumpyException($"Unsupported NPY format version {version}.");
        var lengthBytes = major == 1 ? 2 : 4;
        var prefix = ReadBytes(stream, lengthBytes, token);
        var headerLength = major == 1 ? BinaryPrimitives.ReadUInt16LittleEndian(prefix) : BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        var dataOffset = 8L + lengthBytes + headerLength;
        if (dataOffset > length || headerLength == 0)
            throw new InvalidDataException("Truncated NPY header.");
        if (headerLength > MaxHeaderBytes)
            throw new UnsupportedNumpyException("The NPY header exceeds the 100 MB inspection limit.");
        var header = ReadBytes(stream, (int)headerLength, token);
        if (header[^1] != 10)
            throw InvalidNpy();
        var parser = new NpyHeaderParser((major == 3 ? StrictUtf8 : Encoding.Latin1).GetString(header), major, token);
        var (shape, fortran, dtype) = parser.Read();
        long? byteLength = null;
        if (!dtype.HasObject)
        {
            var size = NpyByteLength(shape, dtype.ItemSize);
            if (size > length - dataOffset)
                throw new InvalidDataException("Truncated NPY array data.");
            byteLength = (long)size;
        }
        return new(name, path, shape, dtype.Descriptor, fortran, fortran ? "F" : "C", byteLength, version);
    }

    private static InvalidDataException InvalidNpy() => new("Invalid NPY header.");

    private static BigInteger NpyByteLength(long[] shape, BigInteger itemSize)
    {
        if (itemSize == 0 || shape.Contains(0))
            return 0;
        foreach (var dimension in shape)
        {
            itemSize *= dimension;
            if (itemSize > long.MaxValue)
                break;
        }
        return itemSize;
    }

    private sealed record NpyDtype(object Descriptor, bool HasObject, BigInteger ItemSize);

    private sealed class NpyHeaderParser(string text, int major, CancellationToken token)
    {
        private int position;

        public (long[] Shape, bool Fortran, NpyDtype Dtype) Read()
        {
            Require('{');
            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            Sequence('}', () =>
            {
                var name = Quoted();
                Require(':');
                if (fields.ContainsKey(name))
                    throw InvalidNpy();
                fields[name] = name switch
                {
                    "shape" => Shape(),
                    "descr" => Dtype(0),
                    "fortran_order" => ReadBoolean(),
                    _ => throw InvalidNpy(),
                };
                return name;
            });
            Whitespace();
            if (fields.Count != 3 || position != text.Length)
                throw InvalidNpy();
            return ((long[])fields["shape"], (bool)fields["fortran_order"], (NpyDtype)fields["descr"]);
        }

        private long[] Shape()
        {
            Require('(');
            var (items, commas) = Sequence(')', Number);
            if (items.Count == 1 && commas == 0)
                throw InvalidNpy();
            return items.ToArray();
        }

        private long Number()
        {
            Whitespace();
            var start = position;
            if (position == text.Length || !char.IsAsciiDigit(text[position]))
                throw InvalidNpy();
            if (text[position++] != '0')
                while (position < text.Length && char.IsAsciiDigit(text[position]))
                    position++;
            if (!long.TryParse(text.AsSpan(start, position - start), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value > MaxSafeInteger)
                throw InvalidNpy();
            if (major < 3 && position < text.Length && text[position] == 'L')
                position++;
            return value;
        }

        private NpyDtype Dtype(int depth)
        {
            if (depth == 96)
                throw new UnsupportedNumpyException("The nested NPY dtype exceeds the supported descriptor depth.");
            if (!Accept('['))
            {
                var descriptor = Quoted();
                if (NpyObject.IsMatch(descriptor))
                    return new(descriptor, true, 0);
                var parts = NpyScalar.Match(descriptor);
                if (!parts.Success || parts.Groups[3].Success && parts.Groups[1].Value is not ("M" or "m"))
                    throw new UnsupportedNumpyException("The NPY array has an unsupported dtype descriptor.");
                var count = parts.Groups[2].ValueSpan;
                var size = long.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                    ? new BigInteger(parsed) : new BigInteger(long.MaxValue) + 1;
                return new(descriptor, false, size * (parts.Groups[1].Value == "U" ? 4 : 1));
            }

            var itemSize = BigInteger.Zero;
            var hasObject = false;
            var (values, _) = Sequence(']', () =>
            {
                Require('(');
                object fieldName;
                if (Accept('('))
                {
                    var (names, _) = Sequence(')', Quoted);
                    if (names.Count != 2)
                        throw InvalidNpy();
                    fieldName = names;
                }
                else
                {
                    fieldName = Quoted();
                }
                Require(',');
                var field = Dtype(depth + 1);
                var values = new List<object> { fieldName, field.Descriptor };
                long[] fieldShape = [];
                var comma = Accept(',');
                if (!Accept(')'))
                {
                    if (!comma)
                        throw InvalidNpy();
                    fieldShape = Shape();
                    values.Add(fieldShape);
                    Accept(',');
                    Require(')');
                }
                hasObject |= field.HasObject;
                itemSize += NpyByteLength(fieldShape, field.ItemSize);
                return values;
            });
            return new(values, hasObject, itemSize);
        }

        private bool ReadBoolean()
        {
            Whitespace();
            if (text.AsSpan(position).StartsWith("True", StringComparison.Ordinal))
            {
                position += 4;
                return true;
            }
            if (!text.AsSpan(position).StartsWith("False", StringComparison.Ordinal))
                throw InvalidNpy();
            position += 5;
            return false;
        }

        private (List<T>, int) Sequence<T>(char end, Func<T> read)
        {
            var items = new List<T>();
            var commas = 0;
            while (!Accept(end))
            {
                token.ThrowIfCancellationRequested();
                items.Add(read());
                if (Accept(end))
                    break;
                Require(',');
                commas++;
            }
            return (items, commas);
        }

        private string Quoted()
        {
            Whitespace();
            if (position == text.Length || text[position] is not ('\'' or '"'))
                throw InvalidNpy();
            var delimiter = text[position++];
            var result = new StringBuilder();
            while (position < text.Length)
            {
                var current = text[position++];
                if (current == delimiter)
                    return result.ToString();
                if (current is '\r' or '\n')
                    throw InvalidNpy();
                if (current != '\\')
                {
                    result.Append(current);
                    continue;
                }
                if (position == text.Length)
                    throw InvalidNpy();
                current = text[position++];
                if (current is 'x' or 'u' or 'U')
                {
                    var count = current == 'x' ? 2 : current == 'u' ? 4 : 8;
                    if (count > text.Length - position ||
                        !uint.TryParse(text.AsSpan(position, count), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var codepoint) ||
                        codepoint > 0x10ffff)
                        throw InvalidNpy();
                    result.Append(codepoint <= char.MaxValue ? ((char)codepoint).ToString() : char.ConvertFromUtf32((int)codepoint));
                    position += count;
                }
                else
                {
                    result.Append(current switch
                    {
                        'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t',
                        'v' => '\v', '\\' or '\'' or '"' => current, _ => throw InvalidNpy(),
                    });
                }
            }
            throw InvalidNpy();
        }

        private bool Accept(char character)
        {
            Whitespace();
            if (position == text.Length || text[position] != character)
                return false;
            position++;
            return true;
        }

        private void Require(char character)
        {
            if (!Accept(character))
                throw InvalidNpy();
        }

        private void Whitespace()
        {
            while (position < text.Length && text[position] is ' ' or '\t' or '\r' or '\n')
                position++;
        }
    }
}
