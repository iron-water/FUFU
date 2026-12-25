using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuCode.Fufu.Integration.ComputerUse;

public sealed record CaptureLimits(int MaxImageBytes = 8 * 1024 * 1024,
    int MaxTotalBytes = 16 * 1024 * 1024, int MaxCount = 2, int MaxDimension = 8192,
    long MaxPixels = 20_000_000, TimeSpan? TimeToLive = null);

/// <summary>No base64, filenames, or history restoration. Owned by exactly one live session.</summary>
public sealed class ComputerUseCaptureStore : IDisposable
{
    private sealed record Entry(string ToolCallId, string Marker, byte[] Png, DateTimeOffset Expires);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly CaptureLimits _limits;
    private readonly TimeProvider _clock;
    private int _bytes;
    private bool _disposed;

    public ComputerUseCaptureStore(CaptureLimits? limits = null, TimeProvider? clock = null)
    {
        _limits = limits ?? new();
        _clock = clock ?? TimeProvider.System;
        if (_limits.MaxImageBytes < 24 || _limits.MaxTotalBytes < _limits.MaxImageBytes ||
            _limits.MaxCount < 1 || _limits.MaxDimension < 1 || _limits.MaxPixels < 1 ||
            (_limits.TimeToLive ?? TimeSpan.FromMinutes(2)) <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    public string Add(string toolCallId, byte[] png, int width, int height, ScreenPoint origin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolCallId);
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length < 24 || png.Length > _limits.MaxImageBytes || width < 1 || height < 1 ||
            width > _limits.MaxDimension || height > _limits.MaxDimension || (long)width * height > _limits.MaxPixels ||
            !png.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16,4)) != width ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20,4)) != height)
            throw new ArgumentException("Invalid or oversized PNG. Request a smaller region without scaling coordinates.", nameof(png));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Prune();
            while (_entries.Count >= _limits.MaxCount || (long)_bytes + png.Length > _limits.MaxTotalBytes)
                Remove(_entries.First().Key);
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var marker = JsonSerializer.Serialize(new { fufuCapture = id, toolCallId, width, height,
                originX = origin.X, originY = origin.Y, coordinateSpace = "physical-virtual-desktop", scale = 1 });
            _entries.Add(id, new(toolCallId, marker, png.ToArray(), _clock.GetUtcNow() + (_limits.TimeToLive ?? TimeSpan.FromMinutes(2))));
            _bytes += png.Length;
            return marker;
        }
    }

    public byte[]? Resolve(string toolCallId, string exactMarker)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            Prune();
            var entry = _entries.Values.FirstOrDefault(e => e.ToolCallId == toolCallId && e.Marker == exactMarker);
            return entry?.Png.ToArray();
        }
    }
    private void Prune()
    {
        foreach (var key in _entries.Where(e => e.Value.Expires <= _clock.GetUtcNow()).Select(e => e.Key).ToArray()) Remove(key);
    }
    private void Remove(string id)
    {
        if (!_entries.Remove(id, out var entry)) return;
        _bytes -= entry.Png.Length;
        CryptographicOperations.ZeroMemory(entry.Png);
    }
    public void Clear() { lock (_gate) { foreach (var key in _entries.Keys.ToArray()) Remove(key); } }
    public void Dispose() { lock (_gate) { _disposed = true; Clear(); } }
}
