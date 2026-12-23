using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// `harness room-diff`: two takes of the room of two games (plugin room/state), compared (<see cref="RoomCompare"/>), written as summary.md/.json.
/// `harness late-entry`: a boss fight once with both players from the start (baseline) and once with the client entering late, with room-diff in both.
/// Informational only: the exit code does not depend on findings.
/// </summary>
internal static class RoomDiff {
    private const string Usage = "usage: harness room-diff --host INSTANCE --client INSTANCE [--baseline DIR] [--out DIR] [--gap 2]\n" +
                                 "       harness room-diff --replay DIR [--baseline DIR] [--out DIR]";
    private const string LateUsage = "usage: harness late-entry --host INSTANCE --client INSTANCE --boss NAME [--scene SCENE] [--gate GATE] [--after 15] [--admin INSTANCE] [--out DIR] [--staging Bay_01] " +
                                     "[--var k=v (for boss-start)]...\n       --scene: for a boss without a scene in data/bosses.json (or not listed there; --boss is then the boss entity's name)";
    private const int ShownDiffs = 8;
    private static readonly string[] Takes = ["host-1", "host-2", "client-1", "client-2"];

    public static async Task<int> Command(Args a) {
        var replay = a.Option("replay");
        if (replay != null) return Analyse(replay, a.Option("out") ?? replay, a.Option("baseline"));
        var host = a.Option("host") ?? throw new UsageException(Usage);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var gap = double.TryParse(a.Option("gap"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g) && g >= 0 ? g : 2;
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"roomdiff-{DateTime.Now:yyyyMMdd-HHmmss}");
        await using var backend = await Program.BackendFor(a);
        if (!await Take(backend, host, client, dir, gap)) return 2;
        return Analyse(dir, dir, a.Option("baseline"));
    }

    internal static async Task<bool> Take(IHarnessBackend backend, string host, string client, string dir, double gap) {
        Directory.CreateDirectory(dir);
        foreach (var f in Takes) File.Delete(Path.Combine(dir, f + ".room.gz"));
        for (var n = 1; n <= 2; n++) {
            if (n == 2) await Task.Delay(TimeSpan.FromSeconds(gap));
            var answers = await Task.WhenAll(new[] { host, client }.Select(i => Hx.Call(backend, i, "room/state", null, 60000)));
            for (var side = 0; side < 2; side++) {
                var inst = side == 0 ? host : client;
                if (!Hx.Ok(answers[side]) || (string?) Hx.R(answers[side])?["data"] is not { } data) {
                    Console.Error.WriteLine($"room-diff: {inst}: {Hx.Err(answers[side])}");
                    return false;
                }

                File.WriteAllBytes(Path.Combine(dir, $"{(side == 0 ? "host" : "client")}-{n}.room.gz"), Convert.FromBase64String(data));
                var r = Hx.R(answers[side])!;
                Console.WriteLine($"{inst} take {n}: {r["objects"]} objects of {r["scene"]}, {r["ms"]} ms over {r["frames"]} frames (longest {r["maxSliceMs"]} ms)");
            }
        }

        return true;
    }

    private static (RoomResult result, RoomSnapshot host, RoomSnapshot client) LoadDir(string dir) {
        var s = Takes.Select(f => {
            var file = Path.Combine(dir, f + ".room.gz");
            if (!File.Exists(file)) throw new UsageException($"room-diff: {file} not found");
            return RoomCompare.Read(File.ReadAllBytes(file));
        }).ToArray();
        try {
            return (RoomCompare.Run(s[0], s[1], s[2], s[3]), s[1], s[3]);
        } catch (InvalidDataException e) {
            throw new CliError($"room-diff: {dir}: {e.Message}");
        }
    }

    private const string Late = "only with late entry", Second = "whenever a player enters second";

    internal static int Analyse(string dir, string outDir, string? baseline) {
        var (res, host, client) = LoadDir(dir);
        if (baseline != null) RoomCompare.ApplyBaseline(res, LoadDir(baseline).result);
        Directory.CreateDirectory(outDir);

        static JsonObject Diff(RoomDiffEntry d) => new() {
            ["object"] = d.Path, ["what"] = d.Key, ["host"] = d.Host, ["client"] = d.Client, ["objects"] = d.Objects, ["note"] = d.Note
        };
        static JsonArray Json1(List<RoomFinding> list) => new(list.Select(f => (JsonNode) new JsonObject {
            ["object"] = f.Path, ["importance"] = RoomCompare.CategoryNames[f.Category], ["count"] = f.Count, ["x"] = Math.Round(f.X, 2), ["y"] = Math.Round(f.Y, 2),
            ["diffs"] = new JsonArray(f.Diffs.Take(200).Select(d => (JsonNode) Diff(d)).ToArray()), ["moreDiffs"] = Math.Max(0, f.Diffs.Count - 200)
        }).ToArray());

        // room settings first, whichever list they are in
        bool IsSettings(RoomFinding f) => f.Path == "settings";
        var settings = res.Findings.Where(IsSettings).SelectMany(f => f.Diffs).Select(d => (d, when: baseline != null ? Late : ""))
            .Concat(res.WheneverSecond.Where(IsSettings).SelectMany(f => f.Diffs).Select(d => (d, when: Second)))
            .OrderBy(x => x.d.Key, StringComparer.Ordinal).ToList();
        var objects = res.Findings.Where(f => !IsSettings(f)).ToList();
        var second = res.WheneverSecond.Where(f => !IsSettings(f)).ToList();
        var noise = res.Noise.GroupBy(n => n.Note!).OrderByDescending(g => g.Count()).ToList();

        var doc = new JsonObject {
            ["scene"] = host.scene, ["recording"] = dir, ["baseline"] = baseline,
            ["settings"] = new JsonArray(settings.Select(x => (JsonNode) new JsonObject { ["name"] = x.d.Key, ["host"] = x.d.Host, ["client"] = x.d.Client, ["when"] = x.when, ["note"] = x.d.Note }).ToArray()),
            ["findings"] = Json1(objects),
            ["wheneverSecond"] = Json1(second),
            ["noise"] = new JsonArray(noise.Select(g => (JsonNode) new JsonObject {
                ["reason"] = g.Key, ["count"] = g.Count(), ["diffs"] = new JsonArray(g.Take(100).Select(d => (JsonNode) Diff(d)).ToArray())
            }).ToArray()),
            ["objects"] = res.Objects, ["ignoredChanging"] = res.Changing, ["ignoredTransientObjects"] = res.Transient, ["unknownSettings"] = res.UnknownSettings,
            ["warnings"] = new JsonArray(res.Warnings.Select(w => (JsonNode) JsonValue.Create(w)!).ToArray()),
            ["snapshotMsHost"] = host.ms, ["snapshotMsClient"] = client.ms, ["longestSliceMs"] = Math.Max(host.maxSliceMs, client.maxSliceMs)
        };
        File.WriteAllText(Path.Combine(outDir, "summary.json"), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var md = new StringBuilder($"# Room diff: {host.scene}\n\nRecording: {dir}\n");
        if (baseline != null) md.Append($"Baseline (both in the room from the start): {baseline}\n");
        md.Append($"\nObjects (host): {res.Objects}. Left out: {res.Changing} value(s) that changed by themselves, {res.Transient} object(s) that came or went between the takes, {res.UnknownSettings} unknown setting(s).\n");
        md.Append($"Snapshot cost: host {Hx.F(host.ms)} ms over {host.frames} frames, client {Hx.F(client.ms)} ms over {client.frames} frames, longest frame {Hx.F(Math.Max(host.maxSliceMs, client.maxSliceMs), "0.##")} ms.\n");
        foreach (var w in res.Warnings) md.Append($"WARNING: {w}\n");

        md.Append($"\n## Room settings ({settings.Count})\n\n");
        if (settings.Count == 0) md.Append("none differ\n");
        else {
            md.Append("| setting | host | client | when |\n|---|---|---|---|\n");
            foreach (var (d, when) in settings) md.Append($"| {Hx.Md(d.Key)} | {Hx.Md(d.Host ?? "-")} | {Hx.Md(d.Client ?? "-")} | {when}{(d.Note != null ? $" [{d.Note}]" : "")} |\n");
        }

        void Section(string title, List<RoomFinding> list) {
            md.Append($"\n## {title} ({list.Count})\n\n");
            if (list.Count == 0) { md.Append("none\n"); return; }
            md.Append("| importance | object | at | what | host | client |\n|---|---|---|---|---|---|\n");
            foreach (var f in list) {
                if (f.Path == RoomCompare.IntroLeftovers) {
                    var names = f.Diffs.Select(d => d.Path[(d.Path.LastIndexOf('/') + 1)..]).Distinct().ToList();
                    md.Append($"| rest | {f.Path} |  | {f.Diffs.Count} value(s) on {f.Diffs.Select(d => d.Path).Distinct().Count()} object(s), nothing to see, hear or bump into: " +
                              $"{Hx.Md(string.Join(", ", names.Take(8)))}{(names.Count > 8 ? ", ..." : "")} |  |  |\n");
                    continue;
                }

                var first = true;
                foreach (var d in f.Diffs.Take(ShownDiffs)) {
                    var what = d.Path != f.Path && d.Path.StartsWith(f.Path + "/", StringComparison.Ordinal) ? $"{d.Path[(f.Path.Length + 1)..]}: {d.Key}" : d.Key;
                    if (d.Objects > 1) what += $" ({d.Objects} objects)";
                    if (d.Note != null) what += $" [{d.Note}]";
                    var name = first ? Hx.Md(f.Path) + (f.Count > 1 ? $" (x{f.Count})" : "") : "";
                    md.Append($"| {(first ? RoomCompare.CategoryNames[f.Category] : "")} | {name} | {(first ? $"{Hx.F(f.X)}, {Hx.F(f.Y)}" : "")} | {Hx.Md(what)} | {Hx.Md(d.Host ?? "-")} | {Hx.Md(d.Client ?? "-")} |\n");
                    first = false;
                }

                if (f.Diffs.Count > ShownDiffs) md.Append($"| | | | and {f.Diffs.Count - ShownDiffs} more (summary.json) | | |\n");
            }
        }

        Section(baseline != null ? "Only with late entry" : "Differences", objects);
        if (baseline != null) Section("Different whenever a player enters second", second);
        md.Append($"\n## Left out as noise ({res.Noise.Count}, listed in summary.json)\n\n");
        if (noise.Count == 0) md.Append("none\n");
        foreach (var g in noise) md.Append($"- {g.Count()} x {g.Key}\n");
        File.WriteAllText(Path.Combine(outDir, "summary.md"), md.ToString());

        Console.WriteLine($"room-diff: {settings.Count} setting(s), {objects.Count} object finding(s){(baseline != null ? $" only with late entry, {second.Count} whenever a player enters second" : "")}, " +
                          $"{res.Noise.Count} noise. Report: {Path.Combine(outDir, "summary.md")}");
        foreach (var (d, when) in settings) Console.WriteLine($"  setting {d.Key}: {d.Host ?? "-"} / {d.Client ?? "-"}{(when.Length > 0 ? $" ({when})" : "")}");
        void Print(string tag, List<RoomFinding> list) {
            foreach (var f in list.Take(20)) {
                var d = f.Diffs[0];
                Console.WriteLine($"  {tag}{RoomCompare.CategoryNames[f.Category]} {f.Path}: {d.Key} {d.Host ?? "-"} / {d.Client ?? "-"}{(f.Diffs.Count > 1 ? $" (+{f.Diffs.Count - 1})" : "")}");
            }
        }

        Print(baseline != null ? "late: " : "", objects);
        Print("second: ", second);
        return 0;
    }

    // late-entry ---------------------------------------------------------------------------------------------------------

    /// <summary>The boss-start vars of a bosses.json entry (the same ones `gen-plan` uses for a boss session).</summary>
    internal static Dictionary<string, string> BossVars(JsonObject b) {
        string Str(string key) => b[key]?.ToString() ?? "";
        var scene = Str("scene");
        if (scene.Length == 0) throw new CliError($"late-entry: boss '{Str("id")}' has no scene in data/bosses.json: give --scene (and --gate)");
        var flag = (b["defeatedFlags"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
        var resetId = (b["battleSceneIds"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
        var vars = new Dictionary<string, string> {
            ["scene"] = scene, ["gate"] = Str("gate").Length > 0 ? Str("gate") : "left1", ["bossName"] = Str("bossEntityName"), ["bossId"] = Str("id"),
            ["world"] = Str("worldVariant") == "blackthread" ? "blackthread" : "normal", ["god"] = "true", ["waitMs"] = "10000",
            ["serverReset"] = resetId.Length > 0 || flag.Length > 0 ? "true" : "false", ["resetId"] = resetId, ["defeatedFlag"] = flag,
            ["dataScene"] = b["dataScene"]?.ToString() ?? b["additiveScene"]?.ToString() ?? scene,
            ["controllableTimeoutMs"] = b["cutsceneWaitMs"]?.ToString() ?? "60000"
        };
        foreach (var key in new[] { "enterX", "enterY", "enterWalk", "arenaX", "arenaY", "arenaMinX", "arenaMaxX", "arenaRef" })
            if (b[key] != null) vars[key] = Str(key);
        var quests = string.Join(",", (b["questEntries"] as JsonArray ?? []).Select(q => q?.ToString()).Where(q => !string.IsNullOrEmpty(q)));
        if (quests.Length > 0) vars["quests"] = quests;
        return vars;
    }

    /// <summary>Result: "ok" or why not; the line counts are those of both late snapshots together (null: none taken).</summary>
    internal sealed record LateOutcome(string Result, int? Settings, int? Late);

    internal static List<JsonObject> AllBosses() {
        var file = Overrides.Find("data", "bosses.json", [Path.Combine(AppContext.BaseDirectory, "data"), "data"]) ?? throw new CliError("data/bosses.json not found");
        var doc = JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return (doc?["bosses"] as JsonArray ?? []).OfType<JsonObject>().ToList();
    }

    /// <summary>The setting names and object paths named by any of these summary.json files, each once.</summary>
    internal static (int settings, int late) CountLines(IEnumerable<string> summaries) {
        var docs = summaries.Select(f => JsonNode.Parse(File.ReadAllText(f))!).ToList();
        int Count(string list, string key) => docs.SelectMany(d => (d[list] as JsonArray ?? []).Select(x => (string?) x?[key])).Distinct().Count();
        return (Count("settings", "name"), Count("findings", "object"));
    }

    /// <summary>The bosses.json entry, with scene and gate given by hand put over it; a boss that is not listed needs --scene.</summary>
    internal static JsonObject Entry(string name, string? scene, string? gate) {
        var all = AllBosses();
        var found = all.FirstOrDefault(b => new[] { "id", "name", "bossEntityName" }.Any(k => string.Equals(b[k]?.ToString(), name, StringComparison.OrdinalIgnoreCase)));
        if (found == null && scene == null) throw new CliError($"late-entry: no boss '{name}' in data/bosses.json (give --scene, and --boss as the boss entity's name)");
        var entry = found ?? new JsonObject { ["id"] = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()), ["bossEntityName"] = name };
        if (scene != null && scene != entry["scene"]?.ToString()) {
            // what bosses.json says about places belongs to its own scene
            foreach (var key in new[] { "gate", "enterX", "enterY", "enterWalk", "arenaX", "arenaY", "arenaMinX", "arenaMaxX", "arenaRef", "dataScene", "additiveScene", "battleSceneIds" }) entry.Remove(key);
            entry["scene"] = scene;
        }

        if (gate != null) entry["gate"] = gate;
        return entry;
    }

    public static async Task<int> LateEntry(Args a) {
        var host = a.Option("host") ?? throw new UsageException(LateUsage);
        var client = a.Option("client") ?? throw new UsageException(LateUsage);
        var name = a.Option("boss") ?? throw new UsageException(LateUsage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var after = int.TryParse(a.Option("after") ?? "15", out var n) && n >= 0 ? n : throw new UsageException(LateUsage);
        var vars = BossVars(Entry(name, a.Option("scene"), a.Option("gate")));
        if (a.Option("admin") is { } admin) vars["admin"] = admin;
        foreach (var kv in a.Options("var")) {
            var i = kv.IndexOf('=');
            if (i <= 0) throw new UsageException("--var expects key=value");
            vars[kv[..i]] = kv[(i + 1)..];
        }

        var staging = a.Option("staging") ?? "Bay_01";
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"late-entry-{vars["bossId"]}-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(dir);
        // Scene recipes run after every scene/load, also inside boss-start: the host's would start the fight before the client is in the room.
        // boss-start still runs the boss's recipe itself, after both are in.
        Environment.SetEnvironmentVariable("HARNESS_NO_RECIPES", "1");
        await using var backend = await Program.BackendFor(a);
        var outcome = await RunLate(backend, host, client, vars, dir, after, staging);
        if (outcome.Result.StartsWith("error", StringComparison.Ordinal)) {
            Console.Error.WriteLine($"late-entry: {outcome.Result}");
            return 2;
        }

        Console.WriteLine($"late-entry done ({outcome.Result}): {dir}. The fight and god mode are left as they are (boss-restore when finished).");
        return 0;
    }

    /// <summary>Both runs of one boss. Needs HARNESS_NO_RECIPES=1 set before the backend is made.</summary>
    internal static async Task<LateOutcome> RunLate(IHarnessBackend backend, string host, string client, Dictionary<string, string> vars, string dir, int after, string staging) {
        Directory.CreateDirectory(dir);
        static LateOutcome Fail(string why) => new("error: " + why, null, null);
        var failed = new List<string>();

        // the client to the host's spot: darkness regions, light and camera locks depend on where a hero stands
        async Task Join() {
            var status = await Hx.Call(backend, host, "status", null, 15000);
            var pos = Hx.R(status)?["hero"]?["position"];
            if (Hx.Num(pos?["x"]) is not { } x || Hx.Num(pos?["y"]) is not { } y) {
                Console.WriteLine($"late-entry: no position of {host}; {client} not moved");
                return;
            }

            var moved = await Hx.Call(backend, client, "hero/set", new JsonObject { ["x"] = x, ["y"] = y, ["snapToFloor"] = true, ["fallbackToY"] = true }, 20000);
            if (!Hx.Ok(moved)) Console.WriteLine($"late-entry: {client} not moved to {host}: {Hx.Err(moved)}");
        }

        // noRecipes: scene recipes start fights, which a player who only walks in must not do
        async Task<bool> Load(string inst, string scene, string gate) {
            var r = await Hx.Call(backend, inst, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate, ["noRecipes"] = true }, 90000);
            var error = !Hx.Ok(r) ? Hx.Err(r) : await Hx.EnsureHeroReady(backend, inst, scene, gate, 90000);
            if (error != null) Console.Error.WriteLine($"late-entry: {inst}: {scene}: {error}");
            return error == null;
        }

        async Task<bool> Start(Dictionary<string, string> v, int run) {
            var result = await Program.RunFlowAny(backend, "boss-start", new Dictionary<string, string>(v), new JsonObject { ["game"] = host }, Console.Out, 420000);
            if (result != "passed") {
                Console.WriteLine($"late-entry: boss-start {result}; {(result == "error" ? "giving up" : "comparing anyway")}");
                failed.Add($"run {run}");
            }

            return result != "error";
        }

        async Task At(Stopwatch since, double seconds) {
            var wait = seconds - since.Elapsed.TotalSeconds;
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait));
        }

        const int Early = 8, Later = 60, Settle = 2;
        var stagingGate = "left1";

        Console.WriteLine($"late-entry {vars["bossId"]}: run 1, both from the start (baseline) -> {dir}");
        if (!await Load(client, staging, stagingGate) || !await Load(host, staging, stagingGate)) return Fail($"{staging} not loaded");
        var withClient = new Dictionary<string, string>(vars) { ["otherInstance"] = client };
        if (!await Start(withClient, 1)) return Fail("boss-start (run 1)");
        var fight = Stopwatch.StartNew();
        await At(fight, after + Early - Settle);
        await Join();
        await At(fight, after + Early);
        if (!await Take(backend, host, client, Path.Combine(dir, "baseline-early"), 2)) return Fail("snapshot baseline-early");
        await At(fight, after + Later - Settle);
        await Join();
        await At(fight, after + Later);
        if (!await Take(backend, host, client, Path.Combine(dir, "baseline-later"), 2)) return Fail("snapshot baseline-later");

        Console.WriteLine($"late-entry: run 2, {client} enters {after} s after the fight began");
        if (!await Load(client, staging, stagingGate) || !await Load(host, staging, stagingGate)) return Fail($"{staging} not loaded");
        if (!await Start(vars, 2)) return Fail("boss-start (run 2)");
        fight = Stopwatch.StartNew();
        await At(fight, after);
        if (!await Load(client, vars["scene"], vars["gate"])) return Fail($"{client} did not enter {vars["scene"]}");
        var entered = Stopwatch.StartNew();
        var god = await Hx.Call(backend, client, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
        if (!Hx.Ok(god)) Console.WriteLine($"late-entry: god mode on {client}: {Hx.Err(god)}");
        await Join();
        foreach (var (label, at) in new[] { ("early", Early), ("later", Later) }) {
            await At(entered, at - Settle);
            await Join();
            await At(entered, at);
            var late = Path.Combine(dir, "late-" + label);
            if (!await Take(backend, host, client, late, 2)) return Fail($"snapshot late-{label}");
            Console.WriteLine($"--- {at} s after entering:");
            Analyse(late, late, Path.Combine(dir, "baseline-" + label));
        }

        var (settings, lines) = CountLines(new[] { "late-early", "late-later" }.Select(l => Path.Combine(dir, l, "summary.json")));
        return new(failed.Count == 0 ? "ok" : $"fight not started ({string.Join(", ", failed)})", settings, lines);
    }
}
