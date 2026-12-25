using System.Buffers.Binary;
using System.IO.Compression;

namespace HarnessCli.Clip;

/// <summary>Putting two recordings side by side with captions, and the single pictures of a clip as PNG (only our own kind of PNG is read back).</summary>
public static class ClipImage {
    private const int Gap = 4;
    /// <summary>Height of the caption row above two games side by side.</summary>
    public const int Band = 14;

    /// <summary>A 3x5 font, five rows of three bits each from the top, for instance names.</summary>
    private static readonly Dictionary<char, int> Font = new() {
        ['a'] = 0x2BED, ['b'] = 0x6BAE, ['c'] = 0x3923, ['d'] = 0x6B6E, ['e'] = 0x79A7, ['f'] = 0x79A4, ['g'] = 0x396B, ['h'] = 0x5BED, ['i'] = 0x7497,
        ['j'] = 0x126A, ['k'] = 0x5BAD, ['l'] = 0x4927, ['m'] = 0x5F6D, ['n'] = 0x6B6D, ['o'] = 0x2B6A, ['p'] = 0x6BA4, ['q'] = 0x2B73, ['r'] = 0x6BAD,
        ['s'] = 0x388E, ['t'] = 0x7492, ['u'] = 0x5B6F, ['v'] = 0x5B6A, ['w'] = 0x5B7D, ['x'] = 0x5AAD, ['y'] = 0x5A92, ['z'] = 0x72A7,
        ['0'] = 0x7B6F, ['1'] = 0x2C97, ['2'] = 0x73E7, ['3'] = 0x72CF, ['4'] = 0x5BC9, ['5'] = 0x79CF, ['6'] = 0x79EF, ['7'] = 0x7292, ['8'] = 0x7BEF,
        ['9'] = 0x7BCF, ['-'] = 0x01C0, ['_'] = 0x0007, [':'] = 0x0410, ['.'] = 0x0002
    };

    /// <summary>
    /// The two recordings on one time line (the first one's picture times, the other's picture of that moment), each under its name; only the
    /// time both have, unless they never overlap.
    /// </summary>
    public static (List<ClipFrame> frames, int width, int height) SideBySide(
        IReadOnlyList<ClipFrame> left, int lw, int lh, string leftName, IReadOnlyList<ClipFrame> right, int rw, int rh, string rightName) {
        var width = lw + Gap + rw;
        var height = Band + Math.Max(lh, rh);
        var from = Math.Max(left[0].TimeMs, right[0].TimeMs);
        var to = Math.Min(left[^1].TimeMs, right[^1].TimeMs);
        var times = left.Select(f => f.TimeMs).Where(t => t >= from && t <= to).ToList();
        if (times.Count == 0) times = left.Select(f => f.TimeMs).Concat(right.Select(f => f.TimeMs)).Distinct().Order().ToList();

        var result = new List<ClipFrame>(times.Count);
        int l = 0, r = 0;
        foreach (var t in times) {
            // Within half a picture the next one of the other game is the closer one
            while (l + 1 < left.Count && left[l + 1].TimeMs <= t + 30) l++;
            while (r + 1 < right.Count && right[r + 1].TimeMs <= t + 30) r++;
            var rgb = new byte[width * height * 3];
            Put(rgb, width, 0, Band, left[l].Rgb, lw, lh);
            Put(rgb, width, lw + Gap, Band, right[r].Rgb, rw, rh);
            Text(rgb, width, 3, 2, leftName, lw - 3);
            Text(rgb, width, lw + Gap + 3, 2, rightName, rw - 3);
            result.Add(new ClipFrame(t, rgb));
        }

        return (result, width, height);
    }

    /// <summary>Turns the picture below the first <paramref name="band"/> rows upside down, in place (the captions stay).</summary>
    public static void Flip(byte[] rgb, int width, int height, int band = 0) {
        var row = width * 3;
        var tmp = new byte[row];
        for (int top = band, bottom = height - 1; top < bottom; top++, bottom--) {
            Array.Copy(rgb, top * row, tmp, 0, row);
            Array.Copy(rgb, bottom * row, rgb, top * row, row);
            Array.Copy(tmp, 0, rgb, bottom * row, row);
        }
    }

    /// <summary>
    /// The caption row of a saved picture that does not say (folders of the first `clip --frames`): two games side by side have a black gap down
    /// the middle, one game has none.
    /// </summary>
    public static int GuessBand(byte[] rgb, int width, int height) {
        if (width <= Gap || (width - Gap) % 2 != 0 || height <= Band) return 0;
        var left = (width - Gap) / 2;
        for (var y = 0; y < height; y++)
            for (var at = (y * width + left) * 3; at < (y * width + left + Gap) * 3; at++)
                if (rgb[at] != 0) return 0;
        return Band;
    }

    private static void Put(byte[] target, int targetWidth, int x, int y, byte[] rgb, int width, int height) {
        for (var row = 0; row < height; row++) Array.Copy(rgb, row * width * 3, target, ((y + row) * targetWidth + x) * 3, width * 3);
    }

    private static void Text(byte[] rgb, int width, int x, int y, string text, int room) {
        const int scale = 2;
        var at = 0;
        foreach (var c in text.ToLowerInvariant()) {
            if (at + 3 * scale > room) return;
            if (Font.TryGetValue(c, out var glyph))
                for (var row = 0; row < 5 * scale; row++)
                    for (var col = 0; col < 3 * scale; col++)
                        if ((glyph & (1 << (14 - (row / scale * 3 + col / scale)))) != 0)
                            rgb.AsSpan(((y + row) * width + x + at + col) * 3, 3).Fill(230);
            at += 4 * scale;
        }
    }

    public static void WritePng(string file, byte[] rgb, int width, int height) {
        var raw = new byte[height * (1 + width * 3)];
        for (var y = 0; y < height; y++) Array.Copy(rgb, y * width * 3, raw, y * (1 + width * 3) + 1, width * 3);
        using var data = new MemoryStream();
        using (var z = new ZLibStream(data, CompressionLevel.Fastest, true)) z.Write(raw);
        using var f = File.Create(file);
        f.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), height);
        head[8] = 8;
        head[9] = 2;
        Chunk(f, "IHDR", head);
        Chunk(f, "IDAT", data.ToArray());
        Chunk(f, "IEND", []);
    }

    /// <summary>Reads a picture written by <see cref="WritePng"/> (RGB, unfiltered rows).</summary>
    public static (byte[] rgb, int width, int height) ReadPng(string file) {
        var bytes = File.ReadAllBytes(file);
        var at = 8;
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        while (at + 8 <= bytes.Length) {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            var type = System.Text.Encoding.ASCII.GetString(bytes, at + 4, 4);
            if (type == "IHDR") {
                width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 8));
                height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 12));
                if (bytes[at + 16] != 8 || bytes[at + 17] != 2) throw new InvalidDataException($"{file}: not an 8 bit RGB picture of a clip");
            } else if (type == "IDAT") {
                idat.Write(bytes, at + 8, length);
            }

            at += 12 + length;
        }

        idat.Position = 0;
        var raw = new byte[height * (1 + width * 3)];
        using (var z = new ZLibStream(idat, CompressionMode.Decompress)) z.ReadExactly(raw);
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++) {
            if (raw[y * (1 + width * 3)] != 0) throw new InvalidDataException($"{file}: filtered rows; only pictures written by harness clip can be read");
            Array.Copy(raw, y * (1 + width * 3) + 1, rgb, y * width * 3, width * 3);
        }

        return (rgb, width, height);
    }

    private static void Chunk(Stream o, string type, byte[] data) {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        o.Write(number);
        var typed = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        o.Write(typed);
        var crc = 0xFFFFFFFFu;
        foreach (var b in typed) {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }

        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        o.Write(number);
    }
}
