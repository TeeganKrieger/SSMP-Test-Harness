using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// `harness visual-check`: record what two games draw (plugin visual/record + visual/read), compare the recordings (<see cref="VisualCompare"/>), write the report.
/// Informational only: the exit code does not depend on findings.
/// </summary>
internal static class VisualCheck {
    private const string Usage = "usage: harness visual-check --host INSTANCE --client INSTANCE [--for 60s] [--hz 2] [--out DIR] [--record-only] [--no-image] [--duration 1.5] [--baseline DIR] [--accepted FILE] [--importance] [--no-timing] [--no-log] [--client2 INSTANCE]\n" +
                                 "       harness visual-check --replay DIR [--out DIR] [--duration 1.5] [--baseline DIR] [--accepted FILE] [--importance] [--no-timing] [--no-log]";

    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };

    public static async Task<int> Command(Args a) {
        var cfg = new VisualConfig { Importance = a.Flag("importance"), Timing = !a.Flag("no-timing"), Log = !a.Flag("no-log") };
        if (double.TryParse(a.Option("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0) cfg.DurationSec = d;
        var replay = a.Option("replay");
        if (replay != null) return Analyse(replay, a.Option("out") ?? replay, a.Option("baseline"), a.Option("accepted"), cfg);

        var host = a.Option("host") ?? throw new UsageException(Usage);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var client2 = a.Option("client2");
        if (client2 != null && (client2 == host || client2 == client)) throw new UsageException("--client2 must be a third instance");
        var forSec = WatchSync.ParseDuration(a.Option("for") ?? "60s");
        if (!double.TryParse(a.Option("hz"), NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) || hz <= 0) hz = 2;
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"visual-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(dir);
        await using var backend = await Program.BackendFor(a);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var sides = new List<(string inst, string file)> { (host, "host"), (client, "client") };
        // a third game that cannot record leaves a pair; files of an earlier recording into the same folder must not pass for it
        foreach (var f in new[] { "client2.jsonl", "client2.events.jsonl" }) File.Delete(Path.Combine(dir, f));
        if (client2 != null) {
            var r = await Hx.Call(backend, client2, "visual/record", new JsonObject { ["action"] = "status" }, 10000);
            if (Hx.Ok(r)) sides.Add((client2, "client2"));
            else Console.Error.WriteLine($"visual-check: {client2}: {Hx.Err(r)}; recording the pair only");
        }

        if (await Record(backend, sides.ToArray(), dir, forSec, hz, !a.Flag("no-image"), cfg.Log, cts.Token) is not { } clocks) return 2;
        var meta = new JsonObject { ["host"] = host, ["client"] = client, ["hz"] = hz, ["clocks"] = clocks };
        if (client2 != null) meta["client2"] = client2;
        File.WriteAllText(Path.Combine(dir, "meta.json"), meta.ToJsonString());
        Console.WriteLine($"recorded into {dir}");
        return a.Flag("record-only") ? 0 : Analyse(dir, dir, a.Option("baseline"), a.Option("accepted"), cfg);
    }

    /// <summary>
    /// How far each game's clock is from this one's (status answers carry "now"), from the quickest of five calls, so to half that call's time. All
    /// games of one PC share a clock; only a difference of more than 100 ms between them (two machines) is corrected.
    /// </summary>
    private static async Task<JsonObject> Clocks(IHarnessBackend backend, (string inst, string file)[] sides) {
        var res = new JsonObject();
        foreach (var (inst, file) in sides) {
            (double rtt, double offset)? best = null;
            for (var k = 0; k < 5; k++) {
                var sent = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var r = await Hx.Call(backend, inst, "visual/record", new JsonObject { ["action"] = "status" }, 10000);
                var got = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (Hx.Ok(r) && Hx.Long(Hx.R(r)?["now"]) is { } now && (best == null || got - sent < best.Value.rtt)) best = (got - sent, now - (sent + got) / 2.0);
            }

            if (best is { } b) res[file] = new JsonObject { ["offsetMs"] = Math.Round(b.offset), ["errorMs"] = Math.Round(b.rtt / 2) };
        }

        return res;
    }

    private static async Task<JsonObject?> Record(IHarnessBackend backend, (string inst, string file)[] sides, string dir, double forSec, double hz, bool image, bool log, CancellationToken stop) {
        var writers = sides.Select(s => new StreamWriter(Path.Combine(dir, s.file + ".jsonl"))).ToArray();
        var since = new long[sides.Length];
        var count = new int[sides.Length];
        var lost = new long[sides.Length];
        var events = new StreamWriter?[sides.Length];
        var next = new long[sides.Length];
        var clocks = new JsonObject();
        try {
            for (var i = 0; i < sides.Length; i++) {
                var r = await Hx.Call(backend, sides[i].inst, "visual/record", new JsonObject { ["action"] = "start", ["hz"] = hz, ["image"] = image, ["log"] = log }, 10000);
                if (!Hx.Ok(r)) {
                    Console.Error.WriteLine($"visual-check: {sides[i].inst}: {Hx.Err(r)}");
                    return null;
                }

                // the events file says that this side kept a log; an old plugin does not
                var file = Path.Combine(dir, sides[i].file + ".events.jsonl");
                File.Delete(file);
                if ((bool?) Hx.R(r)?["activation"] == true) events[i] = new StreamWriter(file);

                since[i] = Hx.Long(Hx.R(r)?["latestSeq"]) ?? 0;
            }

            clocks = await Clocks(backend, sides);
            Console.WriteLine($"clocks against this one: {clocks.ToJsonString(Json.Compact)}");
            var end = DateTime.UtcNow.AddSeconds(forSec);
            var stopped = false;
            while (true) {
                if (!stopped && (DateTime.UtcNow >= end || stop.IsCancellationRequested)) {
                    foreach (var s in sides) {
                        var r = await Hx.Call(backend, s.inst, "visual/record", new JsonObject { ["action"] = "stop" }, 10000);
                        // what recording cost that game; also the answer of visual/record action=status until the next start
                        if (Hx.Ok(r)) Console.WriteLine($"{s.file} ({s.inst}) recording cost: {Hx.R(r)!.ToJsonString(Json.Compact)}");
                        // a log with holes would report what is not there
                        var n = Array.IndexOf(sides, s);
                        if (Hx.Ok(r) && Hx.Long(Hx.R(r)?["activationDropped"]) > 0 && events[n] != null) {
                            events[n]!.Dispose();
                            events[n] = null;
                            File.Delete(Path.Combine(dir, s.file + ".events.jsonl"));
                            Console.WriteLine($"{s.file}: the activation log overflowed and is left out; short things are judged from the samples");
                        }
                    }

                    stopped = true;
                    await Task.Delay(500); // the last images are still on their way from the GPU
                }

                var more = false;
                for (var i = 0; i < sides.Length; i++) {
                    var r = await Hx.Call(backend, sides[i].inst, "visual/read", new JsonObject { ["since"] = since[i], ["limit"] = 4, ["eventsSince"] = next[i] }, 20000);
                    if (!Hx.Ok(r)) {
                        Console.Error.WriteLine($"visual-check: {sides[i].inst}: {Hx.Err(r)}");
                        continue;
                    }

                    var res = Hx.R(r)!;
                    foreach (var s in res["samples"] as JsonArray ?? []) {
                        // packed (see VisualPack); an older plugin sends the object itself
                        writers[i].WriteLine(s is JsonValue packed ? JsonSerializer.Serialize(VisualPack.Read((string) packed!), Options) : s!.ToJsonString(Json.Compact));
                        count[i]++;
                    }

                    foreach (var e in res["events"] as JsonArray ?? []) events[i]?.WriteLine(e!.ToJsonString(Json.Compact));
                    next[i] = Hx.Long(res["eventsNext"]) ?? next[i];
                    since[i] = Hx.Long(res["lastSeq"]) ?? since[i];
                    lost[i] += Hx.Long(res["lost"]) ?? 0;
                    more |= (bool?) res["more"] == true;
                }

                if (stopped && !more) break;
                if (!more) await Task.Delay(1000);
            }

            for (var i = 0; i < sides.Length; i++)
                Console.WriteLine($"{sides[i].file} ({sides[i].inst}): {count[i]} samples{(lost[i] > 0 ? $", {lost[i]} lost (read too slowly)" : "")}");
            return clocks;
        } finally {
            // never leave a game recording
            foreach (var s in sides) await Hx.Call(backend, s.inst, "visual/record", new JsonObject { ["action"] = "stop" }, 10000);
            foreach (var w in writers) w.Dispose();
            foreach (var w in events) w?.Dispose();
        }
    }

    internal static void WriteSamples(string file, IEnumerable<VisualSample> samples) {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllLines(file, samples.Select(s => JsonSerializer.Serialize(s, Options)));
    }

    internal static List<VisualSample> ReadSamples(string file) {
        if (!File.Exists(file)) throw new UsageException($"visual-check: {file} not found");
        var res = new List<VisualSample>();
        foreach (var line in File.ReadLines(file)) {
            if (line.Length == 0) continue;
            try {
                if (JsonSerializer.Deserialize<VisualSample>(line, Options) is not { } s) continue;
                foreach (var i in s.items) i.key = VisualKey.WithoutContainers(i.key);
                res.Add(s);
            } catch (JsonException) {
                // a cut off last line of an interrupted recording
            }
        }

        return res.OrderBy(s => s.t).ToList();
    }

    /// <summary>A side's activation log; null when the recording has none.</summary>
    internal static List<VisualEvent>? ReadEvents(string file) {
        if (!File.Exists(file)) return null;
        var res = new List<VisualEvent>();
        foreach (var line in File.ReadLines(file)) {
            if (line.Length == 0) continue;
            try {
                if (JsonSerializer.Deserialize<VisualEvent>(line, Options) is not { } e) continue;
                e.key = VisualKey.WithoutContainers(e.key);
                res.Add(e);
            } catch (JsonException) {
                // a cut off last line of an interrupted recording
            }
        }

        return res.OrderBy(e => e.t0).ToList();
    }

    /// <summary>ms to take off a client's times: its clock against the host's, when they really differ (see <see cref="Clocks"/>).</summary>
    private static long Ahead(string dir, string file) {
        try {
            var clocks = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "meta.json")))?["clocks"];
            // not measured: taken to share the host's clock
            if ((double?) clocks?[file]?["offsetMs"] is not { } own || (double?) clocks["host"]?["offsetMs"] is not { } hosts) return 0;
            var d = (long) Math.Round(own - hosts);
            return Math.Abs(d) > 100 ? d : 0;
        } catch (Exception e) when (e is IOException or JsonException) {
            return 0;
        }
    }

    /// <summary>A side's log on the host's clock.</summary>
    internal static List<VisualEvent>? ReadShiftedEvents(string dir, string file) {
        var log = ReadEvents(Path.Combine(dir, file + ".events.jsonl"));
        var ahead = file == "host" ? 0 : Ahead(dir, file);
        foreach (var e in log ?? []) {
            e.t0 -= ahead;
            if (e.t1 != 0) e.t1 -= ahead;
        }

        return log;
    }

    private static List<VisualSample> ReadShifted(string dir, string file) {
        var res = ReadSamples(Path.Combine(dir, file + ".jsonl"));
        var ahead = file == "host" ? 0 : Ahead(dir, file);
        foreach (var s in res) s.t -= ahead;
        return res;
    }

    private static VisualResult Compare(string dir, string first, string second, VisualConfig cfg, out List<VisualSample> a, out List<VisualSample> b) {
        a = ReadShifted(dir, first);
        b = ReadShifted(dir, second);
        return VisualCompare.Run(a, b, cfg, cfg.Log ? ReadShiftedEvents(dir, first) : null, cfg.Log ? ReadShiftedEvents(dir, second) : null);
    }

    /// <summary>The whole pair comparison of two recordings in one folder, up to the report.</summary>
    internal static (VisualResult res, List<VisualSample> a, List<VisualSample> b) Pipeline(string dir, string first, string second, string? baseline,
        List<VisualAccepted> accepted, VisualConfig cfg) {
        var res = Compare(dir, first, second, cfg, out var a, out var b);
        if (baseline != null) VisualCompare.ApplyBaseline(res, Compare(baseline, first, second, cfg, out _, out _), baseline, cfg);
        VisualCompare.ApplyAccepted(res, accepted);
        VisualCompare.Group(res.Findings, cfg);
        VisualCompare.Group(res.Ignored, cfg);
        VisualCompare.Explain(res, a, b, cfg);
        VisualCompare.Join(res, cfg);
        return (res, a, b);
    }

    internal static List<VisualAccepted> ReadAccepted(string? file) {
        file ??= Path.Combine(AppContext.BaseDirectory, "data", "visual-accepted.json");
        if (!File.Exists(file)) throw new UsageException($"visual-check: accepted list {file} not found");
        try {
            var list = JsonSerializer.Deserialize<List<VisualAccepted>>(File.ReadAllText(file), Options) ?? [];
            if (list.Any(e => e.@object.Length == 0 || e.kinds.Length == 0 || e.reason.Length == 0 || e.by.Length == 0 || e.date.Length == 0))
                throw new UsageException($"visual-check: {file}: every entry needs object, kinds, reason, by and date");
            return list;
        } catch (JsonException e) {
            throw new UsageException($"visual-check: {file}: {e.Message}");
        }
    }

    private static JsonNode? Meta(string dir) {
        try {
            return JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "meta.json")));
        } catch (Exception e) when (e is IOException or JsonException) {
            return null;
        }
    }

    private static int Analyse(string dir, string outDir, string? baseline, string? acceptedFile, VisualConfig cfg) {
        var accepted = ReadAccepted(acceptedFile);
        var notes = new List<string>();
        var second = "client";
        bool Recorded(string file) => File.Exists(Path.Combine(dir, file + ".jsonl")) && new FileInfo(Path.Combine(dir, file + ".jsonl")).Length > 0;
        var three = File.Exists(Path.Combine(dir, "client2.jsonl")) || Meta(dir)?["client2"] != null;
        if (three) {
            var missing = VisualThree.Files.Where(f => !Recorded(f)).ToList();
            if (missing.Count == 0) return VisualThree.Analyse(dir, outDir, baseline, accepted, cfg, notes);
            if (missing is ["client"]) second = "client2";
            notes.Add($"TWO GAMES ONLY: no recording of {string.Join(" and ", missing.Select(m => m == "client" ? "client 1" : m == "client2" ? "client 2" : m))}; judged by the pair rules"
                      + (second == "client2" ? " on host and client 2 (shown as client)." : "."));
        }

        var (res, a, b) = Pipeline(dir, "host", second, baseline, accepted, cfg);
        Directory.CreateDirectory(outDir);
        res.Findings = Ordered(res.Findings);
        res.Ignored = Ordered(res.Ignored);
        var pictures = Path.Combine(outDir, "pairs");
        if (Directory.Exists(pictures)) foreach (var f in Directory.GetFiles(pictures, "*.png")) File.Delete(f);
        for (var i = 0; i < res.Findings.Count; i++) {
            var f = res.Findings[i];
            var x = VisualCompare.Rgb(a[f.PairA]);
            var y = VisualCompare.Rgb(b[f.PairB]);
            if (x == null || y == null) continue;
            Directory.CreateDirectory(pictures);
            f.Picture = $"pairs/{i + 1:000}-{f.Kind}.png";
            WritePng(Path.Combine(outDir, f.Picture), [x, y], null);
        }

        var t0 = a.Count > 0 ? a[0].t : 0;
        // where to draw the finding on each side of its picture pair (host left, client right, each 320x180; the client starts at x 324 in the file)
        JsonNode? Boxes(VisualFinding f) {
            if (f.PairA < 0) return null;
            var o = new JsonObject();
            foreach (var (name, s, other) in new[] { ("host", a[f.PairA], b[f.PairB]), ("client", b[f.PairB], a[f.PairA]) }) {
                if (VisualCompare.Box(f, s, other) is not var (box, present)) continue;
                o[name] = new JsonObject { ["rect"] = new JsonArray(box.Select(v => (JsonNode) v).ToArray()), ["drawn"] = present };
            }

            return o;
        }

        JsonObject Json1(VisualFinding f) => new() {
            ["kind"] = f.Kind, ["hint"] = Hint(f) ? true : null, ["level"] = f.Scenery ? "scenery" : "gameplay", ["object"] = f.Key, ["scene"] = f.Scene, ["seconds"] = Math.Round(f.Seconds, 1), ["atSec"] = Math.Round((f.FirstMs - t0) / 1000.0, 1),
            ["from"] = Time(f.FirstMs), ["to"] = Time(f.LastMs), ["times"] = f.Times, ["box"] = Boxes(f), ["samples"] = f.Samples, ["wholeRecording"] = f.Whole, ["count"] = Math.Max(1, f.Count), ["weight"] = Math.Round(f.Weight, 2), ["detail"] = f.Detail, ["picture"] = f.Picture, ["ignored"] = f.Ignored, ["explainedBy"] = f.Explainer is { } e ? $"{e.Kind} {e.Key}" : null
        };
        var cost = a.Concat(b).Select(s => s.costMs).ToList();
        var warnings = notes.Concat(Warnings(res, cfg)).ToList();
        var doc = new JsonObject {
            ["incomplete"] = warnings.Count > 0 ? string.Join(" ", warnings) : null, ["comparedWithoutInput"] = res.Unsure, ["activationLog"] = res.Logged, ["couldNotJudge"] = res.Unjudged,
            ["findings"] = new JsonArray(res.Findings.Select(f => (JsonNode) Json1(f)).ToArray()),
            ["ignored"] = new JsonArray(res.Ignored.Select(f => (JsonNode) Json1(f)).ToArray()),
            ["samplesHost"] = res.SamplesA, ["samplesClient"] = res.SamplesB, ["compared"] = res.Compared, ["imageCompared"] = res.ImageCompared,
            ["cappedPairs"] = res.CappedPairs, ["shortDifferences"] = res.ShortDifferences,
            ["skipped"] = new JsonObject(res.Skipped.Select(k => new KeyValuePair<string, JsonNode?>(k.Key, k.Value))),
            ["sampleCostMsMean"] = cost.Count > 0 ? Math.Round(cost.Average(), 2) : null, ["sampleCostMsMax"] = cost.Count > 0 ? Math.Round(cost.Max(), 2) : null
        };
        File.WriteAllText(Path.Combine(outDir, "summary.json"), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var md = new StringBuilder("# Visual sync check\n\n");
        foreach (var w in warnings) md.Append($"**{w}**\n\n");
        md.Append($"Importance map: {(cfg.Importance ? "on" : "off")}\n\nRecording: {dir}\n\nSamples: host {res.SamplesA}, client {res.SamplesB}; compared {res.Compared} (images {res.ImageCompared}); short differences not reported: {res.ShortDifferences}.\n");
        md.Append($"Short things (out-of-step, one-sided) judged from the {(res.Logged ? "activation logs" : "samples (no activation log on both sides)")}.\n");
        if (res.Unjudged > 0) md.Append($"{res.Unjudged} short appearance(s) could not be judged: the log's looks were too far apart then.\n");
        if (cost.Count > 0) md.Append($"Sample cost in the games: mean {Hx.F(cost.Average())} ms, max {Hx.F(cost.Max())} ms.\n");
        if (res.CappedPairs > 0) md.Append($"CAPPED item list in {res.CappedPairs} compared pair(s): missing/extra were not checked there.\n");
        if (!a.Concat(b).Any(s => s.items.Any(i => i.role != null)))
            md.Append("Levels: the recording does not say which objects are gameplay or scenery; all but entities are unknown and listed (strictly) as gameplay.\n");
        foreach (var (k, n) in res.Skipped) md.Append($"Not compared: {n} x {k}.\n");
        if (res.Unsure > 0) md.Append($"{res.Unsure} compared pair(s) had a hero without input; this recording cannot tell whether that was a cutscene or dialogue.\n");
        void Table(string title, List<VisualFinding> list) {
            md.Append($"\n## {title} ({list.Count(f => f.Explainer == null)})\n\n");
            if (list.Count == 0) { md.Append("none\n"); return; }
            md.Append("| kind | scene | object | weight | times | seconds | first | last | whole recording | detail | picture / reason |\n|---|---|---|---|---|---|---|---|---|---|---|\n");
            foreach (var f in list)
                md.Append($"| {(f.Explainer != null ? "- tiles, explained by the line above" : f.Kind)} | {f.Scene} | {Hx.Md(f.Key)}{(f.Count > 1 ? $" ({f.Count} objects)" : "")} | {Hx.F(f.Weight)} | {f.Times} | {Hx.F(f.Seconds)} | +{Hx.F((f.FirstMs - t0) / 1000.0)} s ({Time(f.FirstMs)}) | +{Hx.F((f.LastMs - t0) / 1000.0)} s | {(f.Whole ? "yes" : "")} | {Hx.Md(f.Detail)} | {Hx.Md(f.Ignored ?? f.Picture)} |\n");
        }

        Table("Gameplay differences", res.Findings.Where(f => !Hint(f) && !(f.Explainer ?? f).Scenery).ToList());
        Table("Scenery differences", res.Findings.Where(f => !Hint(f) && (f.Explainer ?? f).Scenery).ToList());
        var hints = res.Findings.Where(Hint).ToList();
        if (hints.Count > 0) Table("Hints: lasts longer in one game (with a third game this would be judged)", hints);
        Table("Ignored", res.Ignored);
        File.WriteAllText(Path.Combine(outDir, "summary.md"), md.ToString());
        var counts = $"{res.Findings.Count(f => f.Explainer == null && !Hint(f))} difference(s), {(hints.Count > 0 ? $"{hints.Count} hint(s), " : "")}{res.Ignored.Count(f => f.Explainer == null)} ignored, {res.Compared} of {res.SamplesA} pair(s) compared";
        Console.WriteLine($"visual-check: {(warnings.Count > 0 ? "NOT A FULL CHECK (see the last line): " : "")}{counts}. Report: {Path.Combine(outDir, "summary.md")}");
        foreach (var f in res.Findings.Take(30)) Console.WriteLine($"  {(f.Explainer != null ? "  explains: " : "")}{f.Kind} {f.Scene} {f.Key}{(f.Count > 1 ? $" ({f.Count} objects)" : "")} ({Hx.F(f.Seconds)} s{(f.Times > 1 ? $" in {f.Times} times" : "")}{(f.Whole ? ", whole recording" : "")}): {f.Detail}");
        if (warnings.Count > 0) Console.WriteLine($"visual-check: {string.Join(" ", warnings)} [{counts}]");
        return 0;
    }

    /// <summary>What two games alone cannot settle.</summary>
    private static bool Hint(VisualFinding f) => (f.Explainer ?? f).Kind == "lasts";

    /// <summary>What keeps a result from meaning "no differences": too few pairs compared, or the pictures never.</summary>
    internal static List<string> Warnings(VisualResult res, VisualConfig cfg) {
        static string Main(SortedDictionary<string, int> why) => string.Join("; ", why.OrderByDescending(k => k.Value).Take(2).Select(k => $"{k.Value} x {k.Key}"));
        static string Median(IEnumerable<double> v) => Hx.F(v.OrderBy(x => x).ElementAt(v.Count() / 2));
        var res2 = new List<string>();
        if (res.Compared == 0 || res.Compared < cfg.MinCompared * res.SamplesA)
            res2.Add($"INCOMPLETE: only {res.Compared} of {res.SamplesA} pairs compared ({(res.SamplesA > 0 ? 100 * res.Compared / res.SamplesA : 0)}%); "
                     + $"finding nothing does not mean there is nothing. Not compared: {(res.Skipped.Count > 0 ? Main(res.Skipped) : "no samples")}.");
        if (res.ImageCompared == 0)
            res2.Add($"PICTURES NOT COMPARED: {(res.NoImage.Count > 0 ? Main(res.NoImage) : "no pair was compared")}"
                     + (res.CameraGaps.Count > 0 ? $" (client camera minus host camera, typically x {Median(res.CameraGaps.Select(g => g.x))}, y {Median(res.CameraGaps.Select(g => g.y))})" : "") + ".");
        var shared = res.Shared.Count > 0 ? res.Shared.OrderBy(v => v).ElementAt(res.Shared.Count / 2) : 1;
        if (shared < cfg.MinShared)
            res2.Add($"CAMERAS APART: typically {(int) (100 * shared)}% of the picture was on both screens; only what both cameras had in view is judged.");
        if (res.OutOfView > res.Judged)
            res2.Add($"TOO LITTLE OVERLAP for short effects: {res.OutOfView} of {res.OutOfView + res.Judged} appearances could not be judged (not in both views).");
        return res2;
    }

    /// <summary>Unexplained picture differences first, then repeated one-sided or out-of-step things, then by importance; each explained one right under its cause.</summary>
    private static List<VisualFinding> Ordered(List<VisualFinding> list) {
        var res = new List<VisualFinding>();
        foreach (var f in list.Where(f => f.Explainer == null).OrderBy(f => f.Kind != "unexplained").ThenBy(f => f.Kind is not ("one-sided" or "out-of-step" or "aims-own")).ThenByDescending(f => f.Weight).ThenBy(f => f.FirstMs)) {
            res.Add(f);
            res.AddRange(list.Where(p => p.Explainer == f));
        }

        return res;
    }

    private static string Time(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Pictures side by side as PNG; the rows of the samples are bottom-up, a missing one stays black. With names each gets its own above it (the
    /// picture then starts <see cref="LabelHeight"/> rows down).
    /// </summary>
    internal static void WritePng(string file, byte[]?[] images, string[]? names) {
        const int w = VisualCompare.ImgW, h = VisualCompare.ImgH, gap = 4;
        var top = names == null ? 0 : LabelHeight;
        int total = w * images.Length + gap * (images.Length - 1), height = h + top;
        var raw = new byte[height * (1 + total * 3)];
        for (var i = 0; i < images.Length; i++) {
            var left = i * (w + gap);
            for (var y = 0; y < h && images[i] != null; y++) Array.Copy(images[i]!, (h - 1 - y) * w * 3, raw, (y + top) * (1 + total * 3) + 1 + left * 3, w * 3);
            if (names != null) Text(names[i], (x, y) => raw.AsSpan((y + 2) * (1 + total * 3) + 1 + (left + 3 + x) * 3, 3).Fill(255));
        }

        using var data = new MemoryStream();
        using (var z = new ZLibStream(data, CompressionLevel.Optimal, true)) z.Write(raw);
        using var f = File.Create(file);
        f.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, total);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), height);
        head[8] = 8;
        head[9] = 2;
        Chunk(f, "IHDR", head);
        Chunk(f, "IDAT", data.ToArray());
        Chunk(f, "IEND", []);
    }

    private const int LabelHeight = 12;

    /// <summary>The few letters of the labels, 5x7, one number per row.</summary>
    private static readonly Dictionary<char, int[]> Letters = new() {
        ['h'] = [17, 17, 17, 31, 17, 17, 17], ['o'] = [14, 17, 17, 17, 17, 17, 14], ['s'] = [15, 16, 16, 14, 1, 1, 30], ['t'] = [31, 4, 4, 4, 4, 4, 4],
        ['c'] = [14, 17, 16, 16, 16, 17, 14], ['l'] = [16, 16, 16, 16, 16, 16, 31], ['i'] = [14, 4, 4, 4, 4, 4, 14], ['e'] = [31, 16, 16, 30, 16, 16, 31],
        ['n'] = [17, 25, 21, 19, 17, 17, 17], ['1'] = [4, 12, 4, 4, 4, 4, 14], ['2'] = [14, 17, 1, 2, 4, 8, 31]
    };

    private static void Text(string text, Action<int, int> dot) {
        for (var k = 0; k < text.Length; k++)
            if (Letters.TryGetValue(text[k], out var rows))
                for (var y = 0; y < 7; y++)
                    for (var x = 0; x < 5; x++)
                        if ((rows[y] & (16 >> x)) != 0) dot(k * 6 + x, y);
    }

    private static void Chunk(Stream s, string type, byte[] body) {
        var all = Encoding.ASCII.GetBytes(type).Concat(body).ToArray();
        var n = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, body.Length);
        s.Write(n);
        s.Write(all);
        var crc = 0xFFFFFFFFu;
        foreach (var b in all) {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
        }

        BinaryPrimitives.WriteUInt32BigEndian(n, ~crc);
        s.Write(n);
    }
}
