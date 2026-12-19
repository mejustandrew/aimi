using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace Inspector.Engine;

internal static partial class TensorParsers
{
    private const uint ZipLocal = 0x04034b50;
    private const uint ZipDirectory = 0x02014b50;
    private const uint ZipEnd = 0x06054b50;
    private const ushort ZipFlags = 0x080e;

    private sealed record ZipMember(string? Name, byte[] RawName, ushort Flags, ushort Method, uint CompressedSize,
        uint Size, ushort Disk, uint Offset);

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);

    private static bool HasZipMagic(ReadOnlySpan<byte> prefix) =>
        prefix.Length >= 4 && U32(prefix, 0) is ZipLocal or ZipEnd or 0x08074b50;

    private static bool IsNumpyArchive(SelectedFile file, CancellationToken token)
    {
        try
        {
            using var stream = File.OpenRead(file.FullPath);
            var (members, _) = ReadZipDirectory(stream, token);
            var files = members.Where(item => item.Name?.EndsWith('/') != true).ToArray();
            return files.Length > 0 && files.All(item => item.Name?.EndsWith(".npy", StringComparison.OrdinalIgnoreCase) == true);
        }
        catch (Exception error) when (IsInputError(error) || error is UnsupportedNumpyException)
        {
            return false;
        }
    }

    private static Dictionary<string, object?> ParseNpz(SelectedFile file, CancellationToken token)
    {
        using var stream = File.OpenRead(file.FullPath);
        List<ZipMember> members;
        long centralOffset;
        try
        {
            (members, centralOffset) = ReadZipDirectory(stream, token);
        }
        catch (UnsupportedNumpyException error)
        {
            return UnsupportedNumpy("npz", error.Message, file.Path);
        }
        var counts = members.Where(item => item.Name is not null).GroupBy(item => item.Name!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var warnings = new List<object>();
        var tensors = new List<NpyTensor>();
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            var name = member.Name;
            if (name is null)
            {
                warnings.Add(NativeReport.Warning("npz.invalid_member_name",
                    "The ZIP member name is invalid or uses an unsupported encoding.", file.Path));
                continue;
            }
            if (counts[name] > 1)
            {
                warnings.Add(NativeReport.Warning("npz.duplicate_member", "The ZIP member name is duplicated.", name));
                continue;
            }
            if (!name.EndsWith(".npy", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(NativeReport.Warning("npz.unsupported_member", "The ZIP member is not an NPY array.", name));
                continue;
            }
            try
            {
                using var payload = OpenZipMember(stream, member, centralOffset, token);
                var header = ReadNpy(payload, member.Size, name[..^4], name, token);
                tensors.Add(header);
                if (header.byteLength is null)
                    warnings.Add(ObjectArrayWarning(name));
            }
            catch (Exception error) when (IsInputError(error) || error is UnsupportedNumpyException)
            {
                warnings.Add(NativeReport.Warning(error is UnsupportedNumpyException ? "npz.unsupported_member" : "npz.invalid_member",
                    error.Message, name));
            }
        }
        var status = warnings.Count == 0 ? "complete" : tensors.Count > 0 ? "partial" : "unsupported";
        var data = new Dictionary<string, object?>
        {
            ["metadataEntries"] = new[] { new { key = "npz.member_count", value = members.Count, path = file.Path } },
        };
        if (status != "unsupported")
            data["tensors"] = tensors;
        return NativeReport.Create("npz", data, status, warnings);
    }

    private static (List<ZipMember> Members, long CentralOffset) ReadZipDirectory(FileStream stream, CancellationToken token)
    {
        const int footerSize = 22;
        if (stream.Length < footerSize)
            throw new InvalidDataException("Truncated NPZ archive.");
        var footerOffset = stream.Length - footerSize;
        stream.Position = footerOffset;
        var footer = ReadBytes(stream, footerSize, token);
        if (U32(footer, 0) != ZipEnd || U16(footer, 20) != 0)
        {
            var tailOffset = Math.Max(0, footerOffset - ushort.MaxValue);
            stream.Position = tailOffset;
            var tail = ReadBytes(stream, (int)(stream.Length - tailOffset), token);
            var index = tail.Length - footerSize;
            while (index >= 0 && (U32(tail, index) != ZipEnd || index + footerSize + U16(tail, index + 20) != tail.Length))
                index--;
            if (index < 0)
                throw new InvalidDataException("Missing NPZ ZIP central directory footer.");
            footerOffset = tailOffset + index;
            footer = tail.AsSpan(index, footerSize).ToArray();
        }
        var count = U16(footer, 10);
        long size = U32(footer, 12), start = U32(footer, 16);
        if (count == ushort.MaxValue || size == uint.MaxValue || start == uint.MaxValue)
            throw new UnsupportedNumpyException("ZIP64 central directories are unsupported.");
        if (U16(footer, 4) != 0 || U16(footer, 6) != 0 || U16(footer, 8) != count)
            throw new UnsupportedNumpyException("Multi-disk ZIP archives are unsupported.");
        var end = start + size;
        if (end != footerOffset || count * 46L > size)
            throw new InvalidDataException("Invalid NPZ ZIP central directory range.");

        var members = new List<ZipMember>();
        stream.Position = start;
        for (var index = 0; index < count; index++)
        {
            if (stream.Position + 46 > end)
                throw new InvalidDataException("Truncated NPZ ZIP central directory.");
            var record = ReadBytes(stream, 46, token);
            if (U32(record, 0) != ZipDirectory)
                throw new InvalidDataException("Invalid NPZ ZIP record signature.");
            var flags = U16(record, 8);
            var nameLength = U16(record, 28);
            var next = stream.Position + nameLength + U16(record, 30) + U16(record, 32);
            if (next > end)
                throw new InvalidDataException("Invalid NPZ ZIP central directory entry range.");
            var rawName = ReadBytes(stream, nameLength, token);
            members.Add(new(DecodeZipName(rawName, flags), rawName, flags, U16(record, 10), U32(record, 20),
                U32(record, 24), U16(record, 34), U32(record, 42)));
            stream.Position = next;
        }
        if (stream.Position != end)
            throw new InvalidDataException("Unexpected data in the NPZ ZIP central directory.");
        return (members, start);
    }

    private static string? DecodeZipName(byte[] bytes, ushort flags)
    {
        if ((flags & 0x0800) == 0 && bytes.Any(value => value > 0x7f))
            return null;
        try
        {
            var name = StrictUtf8.GetString(bytes);
            var path = name.EndsWith('/') ? name[..^1] : name;
            if (path.Contains('\\') || !IsRelativeModelPath(path))
                return null;
            return name;
        }
        catch (System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private static Stream OpenZipMember(FileStream stream, ZipMember member, long centralOffset, CancellationToken token)
    {
        if (member.Disk != 0 || (member.Flags & ~ZipFlags) != 0)
            throw new UnsupportedNumpyException("The ZIP member uses unsupported flags or spans multiple disks.");
        if (member.Method is not (0 or 8))
            throw new UnsupportedNumpyException($"ZIP compression method {member.Method} is unsupported.");
        if (member.Offset == uint.MaxValue || member.Size == uint.MaxValue || member.CompressedSize == uint.MaxValue)
            throw new UnsupportedNumpyException("ZIP64 central directory entries are unsupported.");
        if (member.Offset + 30L > centralOffset)
            throw new InvalidDataException("Invalid NPZ ZIP local header offset.");
        stream.Position = member.Offset;
        var local = ReadBytes(stream, 30, token);
        if (U32(local, 0) != ZipLocal)
            throw new InvalidDataException("Invalid NPZ ZIP record signature.");
        var nameLength = U16(local, 26);
        var offset = stream.Position + nameLength + U16(local, 28);
        if (U16(local, 6) != member.Flags || U16(local, 8) != member.Method || nameLength != member.RawName.Length ||
            offset + member.CompressedSize > centralOffset || member.Method == 0 && member.Size != member.CompressedSize)
            throw new InvalidDataException("Inconsistent NPZ ZIP local header or member range.");
        if (!ReadBytes(stream, nameLength, token).AsSpan().SequenceEqual(member.RawName))
            throw new InvalidDataException("Inconsistent NPZ ZIP member name.");
        stream.Position = offset;
        var compressed = new ZipPayloadStream(stream, member.CompressedSize, member.Method == 8 ? 1024 : 65536, token);
        return member.Method == 0 ? compressed : new DeflateStream(compressed, CompressionMode.Decompress);
    }

    private sealed class ZipPayloadStream(Stream stream, long length, int chunkSize, CancellationToken token) : Stream
    {
        private long remaining = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length { get; } = length;
        public override long Position { get => Length - remaining; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            var count = stream.Read(buffer[..(int)Math.Min(Math.Min(buffer.Length, chunkSize), remaining)]);
            remaining -= count;
            return count;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
