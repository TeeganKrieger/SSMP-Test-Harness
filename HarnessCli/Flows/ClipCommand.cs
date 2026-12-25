using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Clip;
using HarnessCli.Daemon;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// `harness clip`: a short recording of what one or two games really show (screen/record: fades and UI included), written as a GIF. Only reads
/// the games. See README "Screen clips".
/// </summary>
public static class ClipCommand {
    private sealed record Recording(string Instance, List<ClipFrame> Frames, int Width, int Height);

    public static async Task<int> Command(Args a) {
        var from = a.Option("from-frames");
        return from != null ? Recut(a, from) : await Record(a, await Program.BackendFor(a));
    }

    /// <summary>Exit 0 written; 1 the awaited event never came (the last seconds are still written); 2 nothing could be recorded.</summary>
    internal static async Task<int> Record(Args a, IHarnessBackend backend) {
        var instances = a.Positional.ToList();
        if (instances.Count is < 1 or > 2) throw new UsageException("clip needs one or two instances: harness clip INSTANCE [INSTANCE2] --out FILE.gif");
        var output = a.Option("out");
        var framesDir = a.Option("frames");
        if (output == null && framesDir == null) throw new UsageException("clip needs --out FILE.gif (and/or --frames DIR)");
        var eventName = a.Option("until-event");
        var length = Seconds(a, "for", eventName == null ? 10 : 5);
        var pre = eventName == null ? 0 : Seconds(a, "pre", 3);
        var timeout = eventName == null ? 0 : Seconds(a, "timeout", 120);
        var hz = Number(a, "hz", 15, 1, 30);
        var width = Number(a, "width", 480, 64, 960);
        if (length <= 0 || length + pre > 57) throw new UsageException("a clip is at most 57 s (--for plus --pre)");
        if (timeout + length > 590) throw new UsageException("--timeout plus --for is at most 590 s");

        var started = new List<string>();
        var recordings = new List<Recording>();
        var seen = true;
        long eventMs = 0;
        try {
            var cursor = eventName == null ? 0 : await backend.LatestEventSeq();
            foreach (var instance in instances) {
                var args = new JsonObject {
                    ["action"] = "start", ["hz"] = hz, ["width"] = width, ["seconds"] = timeout + length + 5, ["keep"] = pre + length + 3
                };
                Result(await Hx.Call(backend, instance, "screen/record", args, 15000), instance, "screen/record");
                started.Add(instance);
            }

            var clock = Stopwatch.StartNew();
            if (eventName != null) {
                Console.Error.WriteLine($"recording; waiting up to {timeout:0.#} s for {eventName} ...");
                var found = await WaitEvent(backend, instances, eventName, cursor, TimeSpan.FromSeconds(timeout));
                seen = found != null;
                eventMs = found ?? 0;
                if (seen) await Task.Delay(TimeSpan.FromSeconds(length), FlowContext.Ct);
                else Console.Error.WriteLine($"{eventName} did not come within {timeout:0.#} s; keeping the last {pre + length:0.#} s");
            } else {
                Console.Error.WriteLine($"recording {length:0.#} s ...");
                var rest = TimeSpan.FromSeconds(length) - clock.Elapsed;
                if (rest > TimeSpan.Zero) await Task.Delay(rest, FlowContext.Ct);
            }

            foreach (var instance in instances) {
                Result(await Hx.Call(backend, instance, "screen/record", new JsonObject { ["action"] = "stop" }, 20000), instance, "screen/record");
                started.Remove(instance);
            }

            foreach (var instance in instances) recordings.Add(await Fetch(backend, instance));
            if (a.Flag("flip"))
                foreach (var r in recordings)
                    foreach (var f in r.Frames) ClipImage.Flip(f.Rgb, r.Width, r.Height);
        } finally {
            // Also after Ctrl-C or a failure: recording stops by itself, but need not run that long
            foreach (var instance in started) {
                try {
                    await backend.Call(instance, "screen/record", new JsonObject { ["action"] = "stop" }, 10000);
                } catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or HubException) {
                    Console.Error.WriteLine($"{instance}: could not stop the recording (it stops by itself): {e.Message}");
                }
            }
        }

        if (eventName != null && seen) {
            var low = eventMs - (long) (pre * 1000);
            var high = eventMs + (long) (length * 1000);
            recordings = recordings.Select(r => r with { Frames = r.Frames.Where(f => f.TimeMs >= low && f.TimeMs <= high).ToList() }).ToList();
        }

        foreach (var r in recordings) {
            if (r.Frames.Count == 0) throw new HubException(0, "no_frames", $"{r.Instance}: no pictures (is the game drawing? minimized windows may not)");
            Console.Error.WriteLine($"{r.Instance}: {r.Frames.Count} pictures of {r.Width}x{r.Height} over {(r.Frames[^1].TimeMs - r.Frames[0].TimeMs) / 1000.0:0.0} s");
        }

        var (frames, w, h) = (recordings[0].Frames, recordings[0].Width, recordings[0].Height);
        if (recordings.Count == 2)
            (frames, w, h) = ClipImage.SideBySide(frames, w, h, instances[0], recordings[1].Frames, recordings[1].Width, recordings[1].Height, instances[1]);
        if (framesDir != null) SaveFrames(framesDir, frames, w, h, recordings.Count == 2 ? ClipImage.Band : 0);
        if (output != null) Write(a, output, frames, w, h);
        return seen ? 0 : 1;
    }

    /// <summary>The event's time on the game PC (the clock the pictures carry), or null when it did not come.</summary>
    private static async Task<long?> WaitEvent(IHarnessBackend backend, List<string> instances, string name, long since, TimeSpan timeout) {
        var cursors = instances.Select(_ => since).ToArray();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout) {
            for (var i = 0; i < instances.Count; i++) {
                var response = await backend.Events(instances[i], cursors[i], 2000);
                foreach (var e in (response["events"] as JsonArray ?? []).OfType<JsonObject>()) {
                    cursors[i] = Math.Max(cursors[i], Hx.Long(e["seq"]) ?? cursors[i]);
                    if (!EventStore.KindMatches(e, name)) continue;
                    var time = (string?) e["sourceTime"] ?? (string?) e["time"];
                    return DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                        ? t.ToUnixTimeMilliseconds()
                        : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
            }

            await Task.Delay(200, FlowContext.Ct);
        }

        return null;
    }

    private static async Task<Recording> Fetch(IHarnessBackend backend, string instance) {
        var frames = new List<ClipFrame>();
        long since = -1;
        int width = 0, height = 0;
        while (true) {
            var response = await Hx.Call(backend, instance, "screen/read", new JsonObject { ["since"] = since, ["limit"] = 40 }, 60000);
            var result = Result(response, instance, "screen/read");
            if ((string?) result["format"] != ScreenCodec.Format) throw new HubException(0, "bad_format", $"{instance}: unknown frame format {result["format"]}");
            (width, height) = ((int) result["width"]!, (int) result["height"]!);
            var bottomUp = (bool) result["bottomUp"]!;
            var list = result["frames"]!.AsArray();
            foreach (var f in list.OfType<JsonObject>()) {
                var rgb = ScreenCodec.Unpack(Convert.FromBase64String((string) f["data"]!), width, height);
                if (bottomUp) ScreenCodec.FlipRows(rgb, width, height);
                frames.Add(new ClipFrame(Hx.Long(f["t"])!.Value, rgb));
                since = Hx.Long(f["i"])!.Value;
            }

            if ((bool?) result["more"] != true || list.Count == 0) {
                if ((bool?) result["orientationChecked"] == false)
                    Console.Error.WriteLine($"{instance}: note: which way up the pictures are could not be measured; if they are upside down, add --flip");
                if (result["orientation"] is JsonObject o)
                    Console.Error.WriteLine($"{instance}: orientation by {o["method"]}: rows {(bottomUp ? "bottom-up" : "top-down")} " +
                        $"(marker in first rows {o["markerFirstRows"]}, last rows {o["markerLastRows"]}, {o["graphics"]})");
                return new Recording(instance, frames, width, height);
            }
        }
    }

    private static JsonObject Result(JsonObject response, string instance, string command) {
        if (!Hx.Ok(response)) throw new HubException(0, "clip_failed", $"{instance}: {command}: {Hx.Err(response)}");
        return Hx.R(response) as JsonObject ?? throw new HubException(0, "clip_failed", $"{instance}: {command} answered nothing");
    }

    private static void SaveFrames(string dir, List<ClipFrame> frames, int width, int height, int band) {
        Directory.CreateDirectory(dir);
        var list = new JsonArray();
        for (var i = 0; i < frames.Count; i++) {
            var name = $"{i:0000}.png";
            ClipImage.WritePng(Path.Combine(dir, name), frames[i].Rgb, width, height);
            list.Add(new JsonObject { ["file"] = name, ["t"] = frames[i].TimeMs });
        }

        File.WriteAllText(Path.Combine(dir, "frames.json"), new JsonObject { ["width"] = width, ["height"] = height, ["band"] = band, ["frames"] = list }.ToJsonString());
        Console.WriteLine($"{frames.Count} pictures in {Path.GetFullPath(dir)}");
    }

    /// <summary>A new GIF from the pictures of an earlier clip; --cut A..B in seconds from its first picture.</summary>
    public static int Recut(Args a, string dir) {
        var output = a.Option("out") ?? throw new UsageException("clip --from-frames needs --out FILE.gif");
        var index = Path.Combine(dir, "frames.json");
        if (!File.Exists(index)) throw new UsageException($"{index} not found (a folder written by clip --frames)");
        var json = JsonNode.Parse(File.ReadAllText(index))!;
        var (low, high) = Cut(a.Option("cut"));
        var all = json["frames"]!.AsArray().OfType<JsonObject>().ToList();
        if (all.Count == 0) throw new UsageException("no pictures in " + dir);
        var start = Hx.Long(all[0]["t"])!.Value;
        var frames = new List<ClipFrame>();
        int? band = null;
        int width = (int) json["width"]!, height = (int) json["height"]!;
        foreach (var f in all) {
            var t = Hx.Long(f["t"])!.Value;
            var seconds = (t - start) / 1000.0;
            if (seconds < low || seconds > high) continue;
            var rgb = ClipImage.ReadPng(Path.Combine(dir, (string) f["file"]!)).rgb;
            if (a.Flag("flip")) ClipImage.Flip(rgb, width, height, band ??= (int?) json["band"] ?? ClipImage.GuessBand(rgb, width, height));
            frames.Add(new ClipFrame(t, rgb));
        }

        if (frames.Count == 0) throw new UsageException($"no pictures in --cut {a.Option("cut")}");
        Write(a, output, frames, width, height);
        return 0;
    }

    internal static (double from, double to) Cut(string? cut) {
        if (cut == null) return (0, double.MaxValue);
        var parts = cut.Split("..");
        if (parts.Length != 2) throw new UsageException("--cut A..B (seconds, either end may be left out)");
        var from = parts[0].Length == 0 ? 0 : Duration(parts[0], "cut");
        var to = parts[1].Length == 0 ? double.MaxValue : Duration(parts[1], "cut");
        return to > from ? (from, to) : throw new UsageException("--cut: the end must be after the start");
    }

    private static void Write(Args a, string output, List<ClipFrame> frames, int width, int height) {
        var megabytes = a.Option("max-mb") is { } m ? Duration(m, "max-mb") : 8;
        var (gif, quality) = GifEncoder.EncodeWithin(frames, width, height, (long) (megabytes * 1024 * 1024));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllBytes(output, gif);
        var squeezed = quality == GifEncoder.Levels[0] ? "" : $" (squeezed to stay under {megabytes:0.#} MB: {quality.Colors} colors{(quality.Step > 1 ? ", every other picture" : "")})";
        Console.WriteLine($"{Path.GetFullPath(output)}: {width}x{height}, {(frames[^1].TimeMs - frames[0].TimeMs) / 1000.0:0.0} s, {gif.Length / 1048576.0:0.00} MB{squeezed}");
    }

    private static double Seconds(Args a, string option, double otherwise) => a.Option(option) is { } text ? Duration(text, option) : otherwise;

    /// <summary>"15s", "1500ms", "2m" or a number of seconds.</summary>
    internal static double Duration(string text, string option) {
        var t = text.Trim().ToLowerInvariant();
        var factor = 1.0;
        if (t.EndsWith("ms")) (t, factor) = (t[..^2], 0.001);
        else if (t.EndsWith('s')) t = t[..^1];
        else if (t.EndsWith('m')) (t, factor) = (t[..^1], 60);
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= 0
            ? n * factor
            : throw new UsageException($"--{option}: '{text}' is not a duration or number");
    }

    private static int Number(Args a, string option, int otherwise, int min, int max) {
        if (a.Option(option) is not { } text) return otherwise;
        return int.TryParse(text, out var n) && n >= min && n <= max ? n : throw new UsageException($"--{option} is {min}..{max}");
    }
}
