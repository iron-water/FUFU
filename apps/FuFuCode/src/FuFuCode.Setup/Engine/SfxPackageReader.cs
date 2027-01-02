using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// 48-byte trailer written at EOF of single-file SFX installers (FuFuCode-Native-Setup.exe).
/// Shared binary contract with apps/FuFuCode/tools/fufucode-setup-stub/setup_stub.c and
/// eng/packaging/build-setup-package.ps1.
/// Layout:
///   [0..8)   Magic "FFSFX001"
///   [8..16)  BootOffset (uint64 LE) — SetupOverlay.zip offset
///   [16..24) BootSize (uint64 LE)
///   [24..32) PayloadOffset (uint64 LE) — FuFuCodeNative.zip offset
///   [32..40) PayloadSize (uint64 LE)
///   [40..44) Flags (uint32 LE: bit0=SelfContained, bit1=HasBundledAvatar)
///   [44..48) HeaderCrc32 (uint32 LE over bytes [0..44))
/// </summary>
public readonly record struct SfxTrailer(
    ulong BootOffset,
    ulong BootSize,
    ulong PayloadOffset,
    ulong PayloadSize,
    uint Flags)
{
    public const int ByteSize = 48;
    public const uint FlagSelfContained = 1u << 0;
    public const uint FlagHasBundledAvatar = 1u << 1;
    public static ReadOnlySpan<byte> MagicBytes => "FFSFX001"u8;

    public bool IsSelfContained => (Flags & FlagSelfContained) != 0;
    public bool HasBundledAvatar => (Flags & FlagHasBundledAvatar) != 0;

    public byte[] ToBytes()
    {
        var buf = new byte[ByteSize];
        var span = buf.AsSpan();
        MagicBytes.CopyTo(span[..8]);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], BootOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(span[16..24], BootSize);
        BinaryPrimitives.WriteUInt64LittleEndian(span[24..32], PayloadOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(span[32..40], PayloadSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], Flags);
        var crc = ComputeCrc32(span[..44]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[44..48], crc);
        return buf;
    }

    public static bool TryReadFromStream(Stream stream, out SfxTrailer trailer)
    {
        trailer = default;
        if (!stream.CanSeek || stream.Length < ByteSize) return false;
        stream.Seek(-ByteSize, SeekOrigin.End);
        Span<byte> buf = stackalloc byte[ByteSize];
        if (stream.Read(buf) != ByteSize) return false;
        return TryParse(buf, (ulong)stream.Length, out trailer);
    }

    public static bool TryReadFromFile(string filePath, out SfxTrailer trailer)
    {
        trailer = default;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return TryReadFromStream(fs, out trailer);
    }

    public static bool TryParse(ReadOnlySpan<byte> buf, ulong totalFileLength, out SfxTrailer trailer)
    {
        trailer = default;
        if (buf.Length < ByteSize) return false;
        if (!buf[..8].SequenceEqual(MagicBytes)) return false;

        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(buf[44..48]);
        var actualCrc = ComputeCrc32(buf[..44]);
        if (expectedCrc != actualCrc) return false;

        var bootOff = BinaryPrimitives.ReadUInt64LittleEndian(buf[8..16]);
        var bootLen = BinaryPrimitives.ReadUInt64LittleEndian(buf[16..24]);
        var payOff = BinaryPrimitives.ReadUInt64LittleEndian(buf[24..32]);
        var payLen = BinaryPrimitives.ReadUInt64LittleEndian(buf[32..40]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(buf[40..44]);

        var maxDataEnd = totalFileLength - ByteSize;
        if (bootOff > maxDataEnd || bootLen > maxDataEnd - bootOff) return false;
        if (payOff > maxDataEnd || payLen > maxDataEnd - payOff) return false;

        trailer = new SfxTrailer(bootOff, bootLen, payOff, payLen, flags);
        return true;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}

/// <summary>
/// Zero-copy seekable read-only window into a parent stream so ZipArchive can stream directly
/// from an embedded payload slice inside FuFuCode-Native-Setup.exe without copying to %TEMP%.
/// </summary>
public sealed class SubReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _baseOffset;
    private readonly long _length;
    private readonly bool _leaveOpen;
    private long _position;
    private bool _disposed;

    public SubReadStream(Stream inner, long offset, long length, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!inner.CanSeek) throw new ArgumentException("Inner stream must be seekable.", nameof(inner));
        if (offset < 0 || length < 0 || offset + length > inner.Length)
            throw new ArgumentOutOfRangeException(nameof(length));

        _inner = inner;
        _baseOffset = offset;
        _length = length;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var remaining = _length - _position;
        if (remaining <= 0) return 0;

        var toRead = (int)Math.Min(buffer.Length, remaining);
        _inner.Seek(_baseOffset + _position, SeekOrigin.Begin);
        var read = _inner.Read(buffer[..toRead]);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > _length)
            throw new IOException("Attempted to seek outside SubReadStream bounds.");
        _position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && !_leaveOpen) _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}

public static class PayloadStreamOpener
{
    public static ZipArchive OpenPayloadArchive(SetupArguments args)
    {
        var path = args.PayloadPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("未找到安装包主载荷文件（FuFuCodeNative.zip 或自解压安装器）。", path ?? "(null)");

        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            if (args.PayloadSize > 0 && args.PayloadOffset >= 0 && args.PayloadOffset + args.PayloadSize <= fs.Length)
            {
                var sub = new SubReadStream(fs, args.PayloadOffset, args.PayloadSize, leaveOpen: false);
                return new ZipArchive(sub, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
            }

            if (SfxTrailer.TryReadFromStream(fs, out var trailer) && trailer.PayloadSize > 0)
            {
                var sub = new SubReadStream(fs, (long)trailer.PayloadOffset, (long)trailer.PayloadSize, leaveOpen: false);
                return new ZipArchive(sub, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
            }

            fs.Seek(0, SeekOrigin.Begin);
            return new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }
}
