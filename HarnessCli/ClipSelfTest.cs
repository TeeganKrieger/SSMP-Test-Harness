using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Clip;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Screen clips: frame codec and ring (shared with the plugin), the GIF writer (read back with a small decoder), the command.</summary>
internal static class ClipSelfTest {
    private static int _failures;

    public static int Run() {
        _failures = 0;
        Codec();
        Ring();
        Gif();
        Command().GetAwaiter().GetResult();
        return _failures;
    }

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private static byte[] Picture(int w, int h, Func<int, int, (int r, int g, int b)> color) {
        var rgb = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++) {
                var c = color(x, y);
                rgb[(y * w + x) * 3] = (byte) c.r;
                rgb[(y * w + x) * 3 + 1] = (byte) c.g;
                rgb[(y * w + x) * 3 + 2] = (byte) c.b;
            }

        return rgb;
    }

    private static void Codec() {
        var rgb = Picture(16, 10, (x, y) => (x * 16, y * 25, 7));
        Check(ScreenCodec.Unpack(ScreenCodec.Pack(rgb), 16, 10).SequenceEqual(rgb), "clip: frame codec round trip");
        var flipped = (byte[]) rgb.Clone();
        ScreenCodec.FlipRows(flipped, 16, 10);
        Check(flipped[0] == 0 && flipped[1] == 225, "clip: rows flip");
        var marked = Picture(64, 40, (x, y) => x < 16 && y < 5 ? (255, 0, 255) : (10, 10, 10));
        var (first, last) = ScreenCodec.MarkerShare(marked, 64, 40);
        Check(ScreenCodec.BottomUpFromMarker(first, last) == false, "clip: marker in the first rows = rows top-down");
        ScreenCodec.FlipRows(marked, 64, 40);
        (first, last) = ScreenCodec.MarkerShare(marked, 64, 40);
        Check(ScreenCodec.BottomUpFromMarker(first, last) == true, "clip: marker in the last rows = rows bottom-up");
        (first, last) = ScreenCodec.MarkerShare(new byte[64 * 40 * 3], 64, 40);
        Check(ScreenCodec.BottomUpFromMarker(first, last) == null && ScreenCodec.BottomUpFromMarker(1, 1) == null, "clip: no marker (or both ends) decides nothing");

        // Side by side, then turned: the pictures turn, the caption row stays
        var one = Picture(8, 6, (_, y) => y == 0 ? (200, 0, 0) : (0, 0, 50));
        var (both, w, h) = ClipImage.SideBySide([new ClipFrame(0, one)], 8, 6, "a", [new ClipFrame(0, one)], 8, 6, "b");
        var turned = (byte[]) both[0].Rgb.Clone();
        ClipImage.Flip(turned, w, h, ClipImage.Band);
        var band = ClipImage.Band * w * 3;
        Check(turned.Take(band).SequenceEqual(both[0].Rgb.Take(band)) && turned[(h - 1) * w * 3] == 200 && turned[band] == 0,
            "clip: --flip turns the pictures and leaves the caption row");
        Check(ClipImage.GuessBand(both[0].Rgb, w, h) == ClipImage.Band && ClipImage.GuessBand(Picture(20, 20, (_, _) => (9, 9, 9)), 20, 20) == 0,
            "clip: an old folder of two games is recognised by its gap");
    }

    private static void Ring() {
        ScreenFrame F(long i, long t, int bytes = 10) => new() { Index = i, TimeMs = t, Data = new byte[bytes] };
        var ring = new ScreenRing(1000, 1000, 100);
        ring.Add(F(0, 0));
        ring.Add(F(2, 200));
        ring.Add(F(1, 100));
        var all = ring.After(-1, 10, 1000, out var more);
        Check(all.Select(f => f.Index).SequenceEqual([0L, 1L, 2L]) && !more, "clip: ring keeps frames in order though they arrive otherwise");
        ring.Add(F(3, 1150));
        Check(ring.After(-1, 10, 1000, out _)[0].Index == 2 && ring.Stats().evicted == 2, "clip: ring drops frames older than it keeps");
        var first = ring.After(-1, 1, 1000, out more);
        Check(first.Count == 1 && more && ring.After(first[0].Index, 10, 1000, out more).Single().Index == 3 && !more, "clip: ring answers in parts after since");
        var small = new ScreenRing(60000, 25, 100);
        for (var i = 0; i < 5; i++) small.Add(F(i, i));
        Check(small.Stats() is { count: 2, bytes: 20 }, "clip: ring has a fixed size in bytes");
        Check(small.After(-1, 10, 5, out more).Count == 1 && more, "clip: an answer over the byte limit still carries one frame");
    }

    /// <summary>Reads our GIFs back: the canvas after every picture, and its delay.</summary>
    internal static List<(byte[] rgb, int delay)> Decode(byte[] gif, out int width, out int height) {
        width = gif[6] | gif[7] << 8;
        height = gif[8] | gif[9] << 8;
        var canvas = new byte[width * height * 3];
        var result = new List<(byte[], int)>();
        var at = 13;
        var delay = 0;
        var transparent = -1;

        byte[] Blocks(ref int p) {
            var data = new MemoryStream();
            while (gif[p] != 0) {
                data.Write(gif, p + 1, gif[p]);
                p += gif[p] + 1;
            }

            p++;
            return data.ToArray();
        }

        while (gif[at] != 0x3B) {
            if (gif[at] == 0x21) {
                var label = gif[at + 1];
                at += 2;
                var data = Blocks(ref at);
                if (label == 0xF9) {
                    delay = data[1] | data[2] << 8;
                    transparent = (data[0] & 1) != 0 ? data[3] : -1;
                }

                continue;
            }

            if (gif[at] != 0x2C) throw new InvalidDataException($"unexpected block {gif[at]:x2} at {at}");
            int x = gif[at + 1] | gif[at + 2] << 8, y = gif[at + 3] | gif[at + 4] << 8, w = gif[at + 5] | gif[at + 6] << 8, h = gif[at + 7] | gif[at + 8] << 8;
            var size = 2 << (gif[at + 9] & 7);
            var table = gif.AsSpan(at + 10, size * 3).ToArray();
            at += 10 + size * 3;
            var minBits = gif[at++];
            var stream = Blocks(ref at);

            int clear = 1 << minBits, codeWidth = minBits + 1, bit = 0;
            var dictionary = new List<byte[]>();
            byte[]? previous = null;
            var pixels = new List<byte>(w * h);
            while (true) {
                var code = 0;
                for (var i = 0; i < codeWidth; i++, bit++) code |= ((stream[bit / 8] >> (bit % 8)) & 1) << i;
                if (code == clear) {
                    dictionary = Enumerable.Range(0, clear + 2).Select(i => new[] { (byte) i }).ToList();
                    codeWidth = minBits + 1;
                    previous = null;
                    continue;
                }

                if (code == clear + 1) break;
                if (code > dictionary.Count || (code == dictionary.Count && previous == null)) throw new InvalidDataException("bad LZW code");
                var entry = code < dictionary.Count ? dictionary[code] : [.. previous!, previous![0]];
                pixels.AddRange(entry);
                if (previous != null && dictionary.Count < 4096) {
                    dictionary.Add([.. previous, entry[0]]);
                    if (dictionary.Count == 1 << codeWidth && codeWidth < 12) codeWidth++;
                }

                previous = entry;
            }

            if (pixels.Count != w * h) throw new InvalidDataException($"{pixels.Count} pixels for {w}x{h}");
            for (var i = 0; i < pixels.Count; i++)
                if (pixels[i] != transparent) Array.Copy(table, pixels[i] * 3, canvas, ((y + i / w) * width + x + i % w) * 3, 3);
            result.Add(((byte[]) canvas.Clone(), delay));
        }

        return result;
    }

    private static int Worst(byte[] a, byte[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Max();

    private static void Gif() {
        // Few flat colors come back exactly; a moving square changes only its surroundings
        const int w = 40, h = 30;
        var frames = Enumerable.Range(0, 4).Select(i => new ClipFrame(i * 66 + 1000,
            Picture(w, h, (x, y) => x >= i * 5 && x < i * 5 + 5 && y < 5 ? (255, 0, 0) : (0, 0, 0)))).ToList();
        var gif = GifEncoder.Encode(frames, w, h, new GifQuality(255, 0, 0, 1));
        var decoded = Decode(gif, out var dw, out var dh);
        Check(dw == w && dh == h && decoded.Count == 4 && decoded.Select((d, i) => Worst(d.rgb, frames[i].Rgb)).Max() == 0, "clip: gif of flat colors reads back exactly");
        Check(decoded.Sum(d => d.delay) is >= 25 and <= 28 && decoded.All(d => d.delay is >= 6 and <= 8), "clip: gif delays follow the real times without drifting");

        var still = new List<ClipFrame> { frames[0], frames[0] with { TimeMs = 2000 }, frames[0] with { TimeMs = 2500 } };
        var one = Decode(GifEncoder.Encode(still, w, h), out _, out _);
        Check(one.Count == 1 && one[0].delay >= 150, "clip: unchanged pictures become one that stays longer");

        // Noise makes the LZW table fill up and clear many times
        var random = new Random(5);
        var noise = new byte[200 * 150 * 3];
        for (var i = 0; i < noise.Length; i += 3) noise[i] = noise[i + 1] = noise[i + 2] = (byte) (random.Next(8) * 32);
        var back = Decode(GifEncoder.Encode([new ClipFrame(0, noise)], 200, 150, new GifQuality(255, 0, 0, 1)), out _, out _);
        Check(Worst(back[0].rgb, noise) == 0, "clip: gif round trip through many LZW table resets");

        // A dark gradient fading to black, as in a death: close to the source, black stays black
        var fade = Enumerable.Range(0, 20).Select(i => new ClipFrame(i * 66,
            Picture(160, 90, (x, y) => (x * 60 / 160 * (19 - i) / 19, y * 50 / 90 * (19 - i) / 19, 40 * (19 - i) / 19)))).ToList();
        var faded = Decode(GifEncoder.Encode(fade, 160, 90), out _, out _);
        var time = 0;
        var worst = 0;
        foreach (var (rgb, delay) in faded) {
            var source = fade.Last(f => f.TimeMs <= time * 10 + 30);
            worst = Math.Max(worst, Worst(rgb, source.Rgb));
            time += delay;
        }

        Check(worst <= 20 && faded[^1].rgb.All(v => v <= 3), $"clip: a dark fade stays close to the source (worst {worst}) and ends black");
        var scenes = GifEncoder.Scenes([.. Enumerable.Range(0, 20).Select(i => new ClipFrame(i, Picture(20, 20, (_, _) => i < 10 ? (10, 10, 10) : (200, 100, 50))))]);
        Check(scenes.SequenceEqual([0, 10]), "clip: a new palette where the colors change");
        var (limited, quality) = GifEncoder.EncodeWithin(fade, 160, 90, 10);
        Check(limited.Length > 10 && quality == GifEncoder.Levels[^1], "clip: over the size limit the strongest squeeze is used");
    }

    private sealed class ClipBackend(long eventMs) : IHarnessBackend {
        public readonly List<string> Calls = [];
        public string Description => "clip";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string op, JsonObject? body) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) {
            var list = new JsonArray();
            if (since < 1) list.Add(new JsonObject { ["seq"] = 1, ["name"] = "player_downed", ["sourceTime"] = DateTimeOffset.FromUnixTimeMilliseconds(eventMs).UtcDateTime.ToString("o") });
            return Task.FromResult(new JsonObject { ["events"] = list });
        }

        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            Calls.Add($"{instance} {command} {(string?) args?["action"]}".Trim());
            var result = new JsonObject();
            if (command == "screen/read") {
                var since = (long) args!["since"]!;
                var frames = new JsonArray();
                // One per answer, stored bottom-up: red on top once turned around. Times from 5 s before the event to 1 s after it
                if (since < 2) {
                    var rgb = Picture(8, 6, (_, y) => y == 5 ? (255, 0, 0) : (0, 0, 40));
                    long[] times = [eventMs - 5000, eventMs - 500, eventMs + 100];
                    frames.Add(new JsonObject { ["i"] = since + 1, ["t"] = times[since + 1], ["data"] = Convert.ToBase64String(ScreenCodec.Pack(rgb)) });
                }

                result = new JsonObject {
                    ["format"] = ScreenCodec.Format, ["width"] = 8, ["height"] = 6, ["bottomUp"] = true, ["orientationChecked"] = true,
                    ["more"] = since + 1 < 2, ["frames"] = frames
                };
            }

            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = result });
        }
    }

    private static async Task Command() {
        Check(ClipCommand.Duration("15s", "for") == 15 && ClipCommand.Duration("1500ms", "for") == 1.5 && ClipCommand.Duration("2m", "for") == 120, "clip: durations");
        Check(ClipCommand.Cut("2s..4.5") == (2, 4.5) && ClipCommand.Cut("..3").to == 3 && ClipCommand.Cut(null).from == 0, "clip: --cut");
        Check(SaveFilePolicy.IsHarmless("screen/record") && SaveFilePolicy.IsHarmless("screen/read"), "clip: recording the screen is read-only for the save guard");

        var dir = Path.Combine(Path.GetTempPath(), "harness-clip-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var gif = Path.Combine(dir, "a.gif");
            var backend = new ClipBackend(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var exit = await ClipCommand.Record(new Args(["pc-a", "pc-a-2", "--until-event", "player_downed", "--for", "100ms", "--pre", "1s", "--frames", Path.Combine(dir, "f"), "--out", gif]), backend);
            var decoded = Decode(File.ReadAllBytes(gif), out var w, out var h);
            Check(exit == 0 && w == 20 && h == 20, "clip: two instances side by side under their names");
            // Row 14 is the first picture row below the captions
            Check(decoded[0].rgb[(14 * w) * 3] > 200 && decoded[0].rgb[(19 * w) * 3] < 40, "clip: bottom-up frames are turned upright");
            Check(Directory.GetFiles(Path.Combine(dir, "f"), "*.png").Length == 2, "clip: keeps the --pre seconds before the event and --for after it");
            Check(backend.Calls.SequenceEqual(["pc-a screen/record start", "pc-a-2 screen/record start", "pc-a screen/record stop", "pc-a-2 screen/record stop",
                "pc-a screen/read", "pc-a screen/read", "pc-a screen/read", "pc-a-2 screen/read", "pc-a-2 screen/read", "pc-a-2 screen/read"]),
                "clip: only screen/record and screen/read are called");
            var cut = Path.Combine(dir, "b.gif");
            ClipCommand.Recut(new Args(["--from-frames", Path.Combine(dir, "f"), "--cut", "0.3..", "--out", cut]), Path.Combine(dir, "f"));
            Check(Decode(File.ReadAllBytes(cut), out _, out _).Count == 1, "clip: cut anew from the single pictures");
            ClipCommand.Recut(new Args(["--from-frames", Path.Combine(dir, "f"), "--flip", "--out", cut]), Path.Combine(dir, "f"));
            var turned = Decode(File.ReadAllBytes(cut), out var cw, out var ch);
            Check(turned[0].rgb[((ch - 1) * cw) * 3] > 200 && turned[0].rgb[(14 * cw) * 3] < 40, "clip: --from-frames --flip turns the saved pictures");
            await ClipCommand.Record(new Args(["pc-a", "--for", "100ms", "--flip", "--out", cut]), new ClipBackend(0));
            var single = Decode(File.ReadAllBytes(cut), out var sw, out var sh);
            Check(single[0].rgb[((sh - 1) * sw) * 3] > 200 && single[0].rgb[0] < 40, "clip: --flip while recording");
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
