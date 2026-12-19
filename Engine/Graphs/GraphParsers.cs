using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;

namespace Inspector.Engine;

internal static partial class GraphParsers
{
    internal static string? Probe(SelectedFile file, ReadOnlySpan<byte> prefix, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (prefix.Length >= 8 && prefix[4..8].SequenceEqual("TFL3"u8))
        {
            var root = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
            if (file.Path.EndsWith(".tflite", StringComparison.OrdinalIgnoreCase) || root >= 8 && root % 4 == 0)
                return "tflite";
        }
        if (IsOpenVino(prefix, file, cancellationToken))
            return "openvino";
        return null;
    }

    internal static Dictionary<string, object?> Parse(string format, SelectedFile primary,
        IReadOnlyList<SelectedFile> selection, CancellationToken cancellationToken) => format switch
    {
        "onnx" => ReadOnnx(primary, cancellationToken),
        "openvino" => ReadOpenVino(primary, selection, cancellationToken),
        "tflite" => ReadTflite(primary, cancellationToken),
        "coreml" => ReadCoreMl(primary, cancellationToken),
        _ => throw new ArgumentException($"Unsupported graph format: {format}.", nameof(format)),
    };

    private sealed class ModelBytes : IDisposable
    {
        private const int PageSize = 16 * 1024;
        private const int CacheSize = 8;
        private readonly FileStream stream;
        private readonly CancellationToken cancellationToken;
        private readonly string format;
        private readonly Dictionary<long, byte[]> pages = new();
        private readonly Queue<long> pageOrder = new();

        internal ModelBytes(SelectedFile file, string format, CancellationToken cancellationToken)
        {
            this.format = format;
            this.cancellationToken = cancellationToken;
            stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
            Length = stream.Length;
        }

        internal long Length { get; }
        internal InvalidDataException Invalid(string detail) => new($"Invalid {format}: {detail}.");
        internal void Check(long offset, long size, int alignment = 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset < 0 || offset > Length || size < 0 || size > Length - offset || offset % alignment != 0)
                throw Invalid("unaligned or out-of-bounds data");
        }

        private ReadOnlySpan<byte> Page(long offset)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pageStart = offset - offset % PageSize;
            if (!pages.TryGetValue(pageStart, out var page))
            {
                page = new byte[(int)Math.Min(PageSize, Length - pageStart)];
                stream.Position = pageStart;
                stream.ReadExactly(page);
                if (pages.Count == CacheSize)
                    pages.Remove(pageOrder.Dequeue());
                pages.Add(pageStart, page);
                pageOrder.Enqueue(pageStart);
            }
            return page.AsSpan((int)(offset - pageStart));
        }

        internal byte Byte(long offset) { Check(offset, 1); return Page(offset)[0]; }
        internal ushort UInt16(long offset) { Check(offset, 2, 2); return BinaryPrimitives.ReadUInt16LittleEndian(Page(offset)); }
        internal uint UInt32(long offset) { Check(offset, 4, 4); return BinaryPrimitives.ReadUInt32LittleEndian(Page(offset)); }
        internal ulong Fixed(long offset, int width)
        {
            Check(offset, width);
            Span<byte> value = stackalloc byte[8];
            value.Clear();
            for (var index = 0; index < width; index++) value[index] = Byte(offset + index);
            return BinaryPrimitives.ReadUInt64LittleEndian(value);
        }

        internal string String(long start, long end, bool strict)
        {
            Check(start, end - start);
            var decoder = new UTF8Encoding(false, strict).GetDecoder();
            var output = new StringBuilder();
            Span<char> chars = stackalloc char[1024];
            try
            {
                while (start < end)
                {
                    var page = Page(start);
                    var chunk = page[..(int)Math.Min(end - start, page.Length)];
                    decoder.Convert(chunk, chars, start + chunk.Length == end, out var bytesUsed, out var charsUsed, out _);
                    output.Append(chars[..charsUsed]);
                    start += bytesUsed;
                }
            }
            catch (DecoderFallbackException) { throw Invalid("invalid UTF-8 string"); }
            return output.ToString();
        }

        internal ulong Varint(ref long offset, long end)
        {
            ulong result = 0;
            for (var index = 0; index < 10; index++)
            {
                if (offset >= end) throw Invalid("truncated varint");
                var value = Byte(offset++);
                if (index == 9 && value > 1) throw Invalid("varint exceeds 64 bits");
                result |= (ulong)(value & 127) << (7 * index);
                if (value < 128) return result;
            }
            throw Invalid("varint exceeds 64 bits");
        }

        internal IEnumerable<ProtoField> Fields(long start, long end)
        {
            while (start < end)
            {
                var tag = Varint(ref start, end);
                if (tag >> 3 is < 1 or > 0x1fffffff) throw Invalid("invalid field number");
                var wire = (int)(tag & 7);
                var number = (int)(tag >> 3);
                if (wire == 0)
                {
                    yield return new ProtoField(number, wire, Varint(ref start, end), 0, 0);
                    continue;
                }
                var length = wire switch
                {
                    2 => Varint(ref start, end),
                    1 => 8UL,
                    5 => 4UL,
                    _ => throw Invalid($"unsupported wire type {wire}"),
                };
                if (length > (ulong)(end - start)) throw Invalid("field exceeds its enclosing message");
                var next = start + (long)length;
                yield return new ProtoField(number, wire, 0, start, next);
                start = next;
            }
        }

        internal void Require(ProtoField field, int wire)
        {
            if (field.Wire != wire) throw Invalid($"unexpected wire type for field {field.Number}");
        }
        internal IEnumerable<ProtoField> Message(ProtoField field) { Require(field, 2); return Fields(field.Start, field.End); }
        internal ulong Integer(ProtoField field) { Require(field, 0); return field.Value; }
        internal string String(ProtoField field, bool strict = false) { Require(field, 2); return String(field.Start, field.End, strict); }
        public void Dispose() => stream.Dispose();
    }

    private readonly record struct ProtoField(int Number, int Wire, ulong Value, long Start, long End);

    private static string Invariant(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
