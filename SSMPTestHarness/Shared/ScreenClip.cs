using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace SSMPTestHarness.Shared;

/// <summary>One recorded screen picture: RGB24, deflate-compressed, with the wall clock time it was taken.</summary>
internal sealed class ScreenFrame {
    public long Index;
    /// <summary>Unix time in ms (the game machine's clock, the same as the event times).</summary>
    public long TimeMs;
    public byte[] Data = [];
}

/// <summary>Frame data as sent by screen/read: the raw RGB24 bytes, deflated (no image decoder needed on either side).</summary>
internal static class ScreenCodec {
    public const string Format = "rgb24-deflate";

    public static byte[] Pack(byte[] rgb) {
        using var output = new MemoryStream(rgb.Length / 3);
        using (var z = new DeflateStream(output, CompressionLevel.Fastest, true)) z.Write(rgb, 0, rgb.Length);
        return output.ToArray();
    }

    public static byte[] Unpack(byte[] data, int width, int height) {
        var rgb = new byte[width * height * 3];
        using var z = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        var at = 0;
        while (at < rgb.Length) {
            var read = z.Read(rgb, at, rgb.Length - at);
            if (read <= 0) throw new InvalidDataException($"frame too short: {at} of {rgb.Length} bytes");
            at += read;
        }

        return rgb;
    }

    /// <summary>Turns bottom-up rows into top-down ones (or back).</summary>
    public static void FlipRows(byte[] rgb, int width, int height) {
        var row = width * 3;
        var tmp = new byte[row];
        for (var y = 0; y < height / 2; y++) {
            var other = (height - 1 - y) * row;
            Array.Copy(rgb, y * row, tmp, 0, row);
            Array.Copy(rgb, other, rgb, y * row, row);
            Array.Copy(tmp, 0, rgb, other, row);
        }
    }

    /// <summary>The orientation marker covers this part of the screen, from its top left corner.</summary>
    public const int MarkerWidthDivisor = 4, MarkerHeightDivisor = 8;

    /// <summary>
    /// Where the magenta marker, drawn at the top left of the screen, ended up in a picture: the share of marker colored pixels in the first rows
    /// and in the last rows (inner part of the marker's area, so scaled edges do not count).
    /// </summary>
    public static (double first, double last) MarkerShare(byte[] rgb, int width, int height) {
        var w = width / MarkerWidthDivisor;
        var h = height / MarkerHeightDivisor;
        long first = 0, last = 0, total = 0;
        for (var y = 1; y < h - 1; y++) {
            for (var x = 1; x < w - 1; x++) {
                total++;
                if (IsMarker(rgb, (y * width + x) * 3)) first++;
                if (IsMarker(rgb, ((height - 1 - y) * width + x) * 3)) last++;
            }
        }

        return total == 0 ? (0, 0) : (first / (double) total, last / (double) total);
    }

    private static bool IsMarker(byte[] rgb, int at) => rgb[at] > 180 && rgb[at + 1] < 80 && rgb[at + 2] > 180;

    /// <summary>Whether the stored rows are bottom-up, from the marker shares; null when the marker is not clearly at one end.</summary>
    public static bool? BottomUpFromMarker(double first, double last) =>
        first >= 0.9 && last <= 0.1 ? false : last >= 0.9 && first <= 0.1 ? true : null;
}

/// <summary>
/// The recorded frames in memory: at most <see cref="KeepMs"/> old (counted back from the newest), at most maxBytes and maxFrames; the oldest go
/// first. Thread safe (frames are compressed on worker threads and may arrive out of order).
/// </summary>
internal sealed class ScreenRing {
    private readonly object _lock = new();
    private readonly List<ScreenFrame> _frames = [];
    private readonly long _maxBytes;
    private readonly int _maxFrames;
    private long _bytes, _evicted;

    public long KeepMs { get; }

    public ScreenRing(long keepMs, long maxBytes, int maxFrames) {
        KeepMs = keepMs;
        _maxBytes = maxBytes;
        _maxFrames = maxFrames;
    }

    public void Add(ScreenFrame frame) {
        lock (_lock) {
            var at = _frames.Count;
            while (at > 0 && _frames[at - 1].Index > frame.Index) at--;
            _frames.Insert(at, frame);
            _bytes += frame.Data.Length;
            var newest = _frames[_frames.Count - 1].TimeMs;
            while (_frames.Count > 1 && (newest - _frames[0].TimeMs > KeepMs || _bytes > _maxBytes || _frames.Count > _maxFrames)) {
                _bytes -= _frames[0].Data.Length;
                _frames.RemoveAt(0);
                _evicted++;
            }
        }
    }

    public (int count, long bytes, long evicted, long spanMs) Stats() {
        lock (_lock) return (_frames.Count, _bytes, _evicted, _frames.Count == 0 ? 0 : _frames[_frames.Count - 1].TimeMs - _frames[0].TimeMs);
    }

    /// <summary>Frames with an index above <paramref name="since"/>, at most limit and (beyond the first) maxBytes of data.</summary>
    public List<ScreenFrame> After(long since, int limit, long maxBytes, out bool more) {
        var result = new List<ScreenFrame>();
        long bytes = 0;
        more = false;
        lock (_lock) {
            foreach (var f in _frames) {
                if (f.Index <= since) continue;
                if (result.Count >= limit || (result.Count > 0 && bytes + f.Data.Length > maxBytes)) {
                    more = true;
                    break;
                }

                result.Add(f);
                bytes += f.Data.Length;
            }
        }

        return result;
    }
}
