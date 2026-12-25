namespace HarnessCli.Clip;

/// <summary>One picture of a clip: RGB24 rows top-down, shown from <see cref="TimeMs"/> until the next one.</summary>
public sealed record ClipFrame(long TimeMs, byte[] Rgb);

/// <summary>How hard the GIF is squeezed. Tolerance: a pixel that moved by at most this much per channel is not painted again.</summary>
public sealed record GifQuality(int Colors, int Tolerance, int Dither, int Step);

/// <summary>
/// A small GIF89a writer: a median cut palette per scene (dark gradients get their own colors), light ordered dithering (stable from picture to
/// picture, so unchanged areas stay unchanged), only the changed rectangle of each picture with unchanged pixels transparent, real frame times.
/// </summary>
public static class GifEncoder {
    /// <summary>From best to smallest; <see cref="EncodeWithin"/> takes the first that fits.</summary>
    public static readonly GifQuality[] Levels = [new(255, 2, 8, 1), new(192, 5, 6, 1), new(128, 8, 4, 1), new(96, 10, 0, 1), new(96, 12, 0, 2)];

    public static (byte[] gif, GifQuality quality) EncodeWithin(IReadOnlyList<ClipFrame> frames, int width, int height, long maxBytes) {
        byte[] gif = [];
        var used = Levels[0];
        foreach (var q in Levels) {
            used = q;
            gif = Encode(frames, width, height, q);
            if (gif.Length <= maxBytes) break;
        }

        return (gif, used);
    }

    public static byte[] Encode(IReadOnlyList<ClipFrame> all, int width, int height, GifQuality? quality = null) {
        if (all.Count == 0) throw new ArgumentException("no pictures");
        if (width < 1 || height < 1 || width > 65535 || height > 65535) throw new ArgumentException($"bad size {width}x{height}");
        foreach (var f in all)
            if (f.Rgb.Length != width * height * 3) throw new ArgumentException("a picture has the wrong size");
        var q = quality ?? Levels[0];
        var frames = q.Step <= 1 ? all.ToList() : all.Where((_, i) => i % q.Step == 0).ToList();
        var delays = Delays(frames, all[^1].TimeMs);
        var scenes = Scenes(frames);
        var palettes = new Palette[scenes.Count];
        for (var s = 0; s < scenes.Count; s++) {
            var end = s + 1 < scenes.Count ? scenes[s + 1] : frames.Count;
            palettes[s] = new Palette(frames, scenes[s], end, Math.Clamp(q.Colors, 2, 255), q.Dither);
        }

        var images = new List<Image>();
        var shown = new byte[width * height * 3];
        var scene = 0;
        for (var i = 0; i < frames.Count; i++) {
            while (scene + 1 < scenes.Count && i >= scenes[scene + 1]) scene++;
            var image = Paint(frames[i].Rgb, shown, width, height, palettes[scene], images.Count == 0, q.Tolerance);
            if (image == null) {
                // Nothing changed: the picture before simply stays longer
                images[^1].Delay += delays[i];
                continue;
            }

            image.Delay = delays[i];
            images.Add(image);
        }

        using var o = new MemoryStream();
        o.Write("GIF89a"u8);
        Short(o, width);
        Short(o, height);
        o.Write([0x00, 0, 0]); // no global palette
        o.Write([0x21, 0xFF, 11]);
        o.Write("NETSCAPE2.0"u8);
        o.Write([3, 1, 0, 0, 0]); // loop forever
        foreach (var image in images) {
            var bits = 1;
            while (1 << bits < image.Colors.Length / 3 + 1) bits++; // + the transparent entry
            o.Write([0x21, 0xF9, 4, (byte) ((1 << 2) | (image.Transparent ? 1 : 0))]); // keep the picture below
            Short(o, Math.Min(image.Delay, 65535));
            o.Write([(byte) (image.Colors.Length / 3), 0]);
            o.WriteByte(0x2C);
            Short(o, image.X);
            Short(o, image.Y);
            Short(o, image.W);
            Short(o, image.H);
            o.WriteByte((byte) (0x80 | (bits - 1)));
            var table = new byte[(1 << bits) * 3];
            image.Colors.CopyTo(table, 0);
            o.Write(table);
            Lzw(o, image.Indices, Math.Max(2, bits));
        }

        o.WriteByte(0x3B);
        return o.ToArray();
    }

    /// <summary>
    /// Centiseconds per picture from the real times; rounding errors do not add up. Below 2 viewers play slowly, so that is the least. The last
    /// picture stays as long as the usual one.
    /// </summary>
    internal static int[] Delays(IReadOnlyList<ClipFrame> frames, long lastTime) {
        var delays = new int[frames.Count];
        var gaps = new List<long>();
        for (var i = 1; i < frames.Count; i++) gaps.Add(frames[i].TimeMs - frames[i - 1].TimeMs);
        gaps.Sort();
        var usual = gaps.Count == 0 ? 100 : Math.Max(20, gaps[gaps.Count / 2]);
        var start = frames[0].TimeMs;
        var done = 0L;
        for (var i = 0; i < frames.Count; i++) {
            var until = i + 1 < frames.Count ? frames[i + 1].TimeMs : Math.Max(lastTime, frames[i].TimeMs) + usual;
            var delay = (int) Math.Clamp((until - start + 5) / 10 - done, 2, 65535);
            delays[i] = delay;
            done += delay;
        }

        return delays;
    }

    /// <summary>Where a new palette starts: the colors differ a lot from those the current one was started with (another room, a fade).</summary>
    internal static List<int> Scenes(IReadOnlyList<ClipFrame> frames) {
        const int minFrames = 6;
        var starts = new List<int> { 0 };
        var first = Coarse(frames[0].Rgb);
        for (var i = 1; i < frames.Count; i++) {
            if (i - starts[^1] < minFrames) continue;
            var now = Coarse(frames[i].Rgb);
            double distance = 0;
            for (var b = 0; b < now.Length; b++) distance += Math.Abs(now[b] - first[b]);
            if (distance <= 0.7) continue;
            starts.Add(i);
            first = now;
        }

        return starts;
    }

    private static double[] Coarse(byte[] rgb) {
        var h = new double[512];
        const int step = 3 * 7;
        var n = (rgb.Length + step - 1) / step;
        for (var i = 0; i < rgb.Length; i += step) h[(rgb[i] >> 5 << 6) | (rgb[i + 1] >> 5 << 3) | (rgb[i + 2] >> 5)] += 1.0 / n;
        return h;
    }

    private sealed class Image {
        public int X, Y, W, H, Delay;
        public bool Transparent;
        public byte[] Indices = [];
        public byte[] Colors = [];
    }

    /// <summary>The changed part of a picture against what is shown (kept as the source colors last painted), or null when nothing changed.</summary>
    private static Image? Paint(byte[] rgb, byte[] shown, int width, int height, Palette palette, bool first, int tolerance) {
        var changed = new bool[width * height];
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width; x++) {
                var p = y * width + x;
                var at = p * 3;
                // A fade to black ends in true black, however small the last step
                var toBlack = (rgb[at] | rgb[at + 1] | rgb[at + 2]) == 0 && (shown[at] | shown[at + 1] | shown[at + 2]) != 0;
                if (!first && !toBlack && Math.Abs(rgb[at] - shown[at]) <= tolerance && Math.Abs(rgb[at + 1] - shown[at + 1]) <= tolerance
                    && Math.Abs(rgb[at + 2] - shown[at + 2]) <= tolerance) continue;
                changed[p] = true;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }

        if (maxX < 0) return null;
        var image = new Image { X = minX, Y = minY, W = maxX - minX + 1, H = maxY - minY + 1, Colors = palette.Colors, Transparent = !first };
        image.Indices = new byte[image.W * image.H];
        var transparent = (byte) (palette.Colors.Length / 3);
        for (var y = 0; y < image.H; y++) {
            for (var x = 0; x < image.W; x++) {
                int px = x + minX, py = y + minY, p = py * width + px, at = p * 3;
                if (!changed[p]) {
                    image.Indices[y * image.W + x] = transparent;
                    continue;
                }

                image.Indices[y * image.W + x] = palette.Index(rgb[at], rgb[at + 1], rgb[at + 2], px, py);
                Array.Copy(rgb, at, shown, at, 3);
            }
        }

        return image;
    }

    private sealed class Palette {
        private static readonly int[] Bayer = [0, 32, 8, 40, 2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44, 4, 36, 14, 46, 6, 38, 60, 28,
            52, 20, 62, 30, 54, 22, 3, 35, 11, 43, 1, 33, 9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47, 7, 39, 13, 45, 5, 37, 63, 31, 55, 23, 61,
            29, 53, 21];

        public readonly byte[] Colors;
        private readonly short[] _nearest = new short[1 << 21];
        private readonly int _dither;

        /// <summary>Median cut over the colors of the pictures from..to; rare colors weigh in by the root of their count, so dark areas keep shades.</summary>
        public Palette(IReadOnlyList<ClipFrame> frames, int from, int to, int colors, int dither) {
            _dither = dither;
            Array.Fill(_nearest, (short) -1);
            var count = new int[1 << 18];
            var sum = new long[(1 << 18) * 3];
            for (var f = from; f < to; f++) {
                var rgb = frames[f].Rgb;
                // Every third pixel, shifted per picture, is plenty for the colors
                for (var i = (f % 3) * 3; i + 2 < rgb.Length; i += 9) {
                    var key = (rgb[i] >> 2 << 12) | (rgb[i + 1] >> 2 << 6) | (rgb[i + 2] >> 2);
                    count[key]++;
                    sum[key * 3] += rgb[i];
                    sum[key * 3 + 1] += rgb[i + 1];
                    sum[key * 3 + 2] += rgb[i + 2];
                }
            }

            var entries = new List<(double[] c, double w)>();
            for (var key = 0; key < count.Length; key++) {
                if (count[key] == 0) continue;
                double n = count[key];
                entries.Add(([sum[key * 3] / n, sum[key * 3 + 1] / n, sum[key * 3 + 2] / n], Math.Sqrt(n)));
            }

            var all = entries.ToArray();
            var boxes = new List<Box> { new(all, 0, all.Length) };
            while (boxes.Count < colors - 1) {
                var best = -1;
                for (var i = 0; i < boxes.Count; i++)
                    if (boxes[i].Length > 1 && (best < 0 || boxes[i].Score > boxes[best].Score)) best = i;
                if (best < 0) break;
                var box = boxes[best];
                var channel = box.Channel;
                Array.Sort(all, box.Start, box.Length, Comparer<(double[] c, double w)>.Create((a, b) => a.c[channel].CompareTo(b.c[channel])));
                var half = box.Weight / 2;
                double seen = 0;
                var cut = box.Start;
                while (cut < box.Start + box.Length - 1 && seen < half) seen += all[cut++].w;
                cut = Math.Max(cut, box.Start + 1);
                boxes[best] = new Box(all, box.Start, cut - box.Start);
                boxes.Add(new Box(all, cut, box.Start + box.Length - cut));
            }

            // The last entry stays true black: a faded out screen must not glow
            Colors = new byte[(boxes.Count + 1) * 3];
            for (var i = 0; i < boxes.Count; i++)
                for (var c = 0; c < 3; c++) Colors[i * 3 + c] = (byte) Math.Clamp(Math.Round(boxes[i].Mean[c]), 0, 255);
        }

        private readonly struct Box {
            public readonly int Start, Length, Channel;
            public readonly double Weight, Score;
            public readonly double[] Mean;

            public Box((double[] c, double w)[] all, int start, int length) {
                Start = start;
                Length = length;
                Mean = new double[3];
                double weight = 0;
                for (var i = start; i < start + length; i++) {
                    weight += all[i].w;
                    for (var c = 0; c < 3; c++) Mean[c] += all[i].c[c] * all[i].w;
                }

                var spread = new double[3];
                for (var c = 0; c < 3; c++) Mean[c] /= Math.Max(weight, 1e-9);
                for (var i = start; i < start + length; i++)
                    for (var c = 0; c < 3; c++) spread[c] += (all[i].c[c] - Mean[c]) * (all[i].c[c] - Mean[c]) * all[i].w;
                Channel = spread[0] >= spread[1] && spread[0] >= spread[2] ? 0 : spread[1] >= spread[2] ? 1 : 2;
                Weight = weight;
                Score = spread[0] + spread[1] + spread[2];
            }
        }

        public byte Index(int r, int g, int b, int x, int y) {
            if (_dither > 0) {
                // Weaker in the dark, where the same step is far more visible, and none on true black
                var strength = Math.Min(_dither, (r + g + b) / 6 + 0);
                var offset = (Bayer[(y & 7) * 8 + (x & 7)] - 32) * strength / 64;
                r = Math.Clamp(r + offset, 0, 255);
                g = Math.Clamp(g + offset, 0, 255);
                b = Math.Clamp(b + offset, 0, 255);
            }

            var key = (r >> 1 << 14) | (g >> 1 << 7) | (b >> 1);
            var found = _nearest[key];
            if (found >= 0) return (byte) found;
            var best = 0;
            var distance = int.MaxValue;
            for (var i = 0; i < Colors.Length / 3; i++) {
                int dr = Colors[i * 3] - r, dg = Colors[i * 3 + 1] - g, db = Colors[i * 3 + 2] - b;
                var d = 3 * dr * dr + 4 * dg * dg + 2 * db * db;
                if (d >= distance) continue;
                distance = d;
                best = i;
            }

            _nearest[key] = (short) best;
            return (byte) best;
        }
    }

    /// <summary>GIF's LZW: codes of growing width, cleared when the table is full, packed into blocks of up to 255 bytes.</summary>
    private static void Lzw(Stream o, byte[] pixels, int minBits) {
        o.WriteByte((byte) minBits);
        var clear = 1 << minBits;
        var table = new Dictionary<int, int>(5000);
        var width = minBits + 1;
        var next = clear + 2;
        var block = new byte[255];
        var used = 0;
        uint buffer = 0;
        var bits = 0;

        void Flush() {
            if (used == 0) return;
            o.WriteByte((byte) used);
            o.Write(block, 0, used);
            used = 0;
        }

        void Emit(int code) {
            buffer |= (uint) code << bits;
            bits += width;
            while (bits >= 8) {
                block[used++] = (byte) buffer;
                if (used == 255) Flush();
                buffer >>= 8;
                bits -= 8;
            }
        }

        Emit(clear);
        int prefix = pixels[0];
        for (var i = 1; i < pixels.Length; i++) {
            var key = (prefix << 8) | pixels[i];
            if (table.TryGetValue(key, out var code)) {
                prefix = code;
                continue;
            }

            Emit(prefix);
            if (next < 4096) {
                // The decoder is one entry behind, so the width grows when the entry just added no longer fits the old width
                table[key] = next;
                if (next == 1 << width && width < 12) width++;
                next++;
            } else {
                Emit(clear);
                table.Clear();
                width = minBits + 1;
                next = clear + 2;
            }

            prefix = pixels[i];
        }

        Emit(prefix);
        Emit(clear + 1);
        if (bits > 0) block[used++] = (byte) buffer;
        Flush();
        o.WriteByte(0);
    }

    private static void Short(Stream o, int v) {
        o.WriteByte((byte) v);
        o.WriteByte((byte) (v >> 8));
    }
}
