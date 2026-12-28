using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// `harness late-batch`: <see cref="RoomDiff.LateEntry"/> over a list of bosses, boss-restore after each, one summary table. The state is kept in
/// DIR/batch.json after every step, so the same command with the same --out goes on where it stopped.
/// </summary>
internal static class LateBatch {
    private const string Usage = "usage: harness late-batch --host INSTANCE --client INSTANCE --bosses all|ID,ID,... [--out DIR (again: resume)] [--retry-failed] [--after 15] " +
                                 "[--admin INSTANCE] [--staging Bay_01] [--var k=v]... [--ledger --by A|B|C|D|main [--kit N]]" + "\n       harness late-batch --stop --host INSTANCE   (ends after the current boss is put back)";

    /// <summary>One row of the table. Result: "ok", "fight not started ...", "error: ...", "skipped: ...", "running".</summary>
    internal sealed class Row : IBatchRow {
        public string Boss { get; set; } = "";
        public string Result { get; set; } = "";
        public int? Settings { get; set; }
        public int? Late { get; set; }
        public double Minutes { get; set; }
        /// <summary>The boss was put back (or nothing was ever changed for it).</summary>
        public bool Restored { get; set; } = true;
        [JsonPropertyName("restored extra")]
        public List<string> RestoredExtra { get; set; } = new();
    }

    public static async Task<int> Command(Args a) {
        var host = a.Option("host") ?? throw new UsageException(Usage);
        if (a.Flag("stop")) return BatchControl.Stop("late-batch", host, Console.Out);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        var list = a.Option("bosses") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var after = int.TryParse(a.Option("after") ?? "15", out var n) && n >= 0 ? n : throw new UsageException(Usage);
        var extra = new Dictionary<string, string>();
        if (a.Option("admin") is { } admin) extra["admin"] = admin;
        foreach (var kv in a.Options("var")) {
            var i = kv.IndexOf('=');
            if (i <= 0) throw new UsageException("--var expects key=value");
            extra[kv[..i]] = kv[(i + 1)..];
        }

        var bosses = Select(RoomDiff.AllBosses(), list, SlowScenes.Load().Keys.ToHashSet(StringComparer.Ordinal));
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"late-batch-{DateTime.Now:yyyyMMdd-HHmmss}");
        var staging = a.Option("staging") ?? "Bay_01";
        using var control = BatchControl.Start("late-batch", host, dir);
        Environment.SetEnvironmentVariable("HARNESS_NO_RECIPES", "1");
        await using var transport = new TransportWatch(await Program.BackendFor(a));
        IHarnessBackend backend = transport;

        Dictionary<string, string> Vars(JsonObject b) {
            var v = RoomDiff.BossVars(b);
            foreach (var (k, value) in extra) v[k] = value;
            return v;
        }

        Task<RoomDiff.LateOutcome> RunOne(JsonObject boss) => RoomDiff.RunLate(backend, host, client, Vars(boss), Path.Combine(dir, boss["id"]!.ToString()), after, staging);

        var baseline = await BatchBaseline.Open(backend, host, client, extra.GetValueOrDefault("admin", host), staging, dir,
            bosses.Where(x => x.skip == null).Select(x => Vars(x.boss)).ToList(), Console.Out);

        baseline.Protect(bosses.Where(x => x.skip == null).Select(x => x.boss));

        // out of the arena first (a scene writes its saved data when it is left), then every changed value back, then whatever still differs from the baseline
        async Task<bool> Restore(JsonObject boss) => await WaitAlive(backend, host, client, staging, Console.Out) &&
                                                   await PutBack(backend, host, client, Vars(boss), staging, Console.Out) & await baseline.Restore(Console.Out);

        var ledger = BossLedger.From(a);
        var rows = await Run(bosses, dir, a.Flag("retry-failed"), transport.Retrying(RunOne, Restore), boss => transport.Once(() => Restore(boss), ok => ok, () => Task.FromResult(true)),
            ledger == null ? null : row => ledger.Write(row.Boss, LedgerEntries(row, Path.Combine(dir, row.Boss))), baseline.Drain);
        var final = await baseline.Final(Console.Out);
        File.AppendAllText(Path.Combine(dir, "summary.md"), "\n## Final put-back\n\n" + string.Concat(final.Select(l => $"- {Hx.Md(l)}\n")));
        Console.WriteLine();
        Console.Write(Table(rows));
        Console.WriteLine($"late-batch: {Path.Combine(dir, "summary.md")}");
        return rows.All(r => r.Restored) && rows.Count(r => r.Result != "") == bosses.Count ? 0 : 2;
    }

    /// <summary>
    /// Nothing may be written to a game whose hero is dying: the death has chosen its respawn scene and loads it ahead, and another one written meanwhile
    /// leaves the game in a black screen for good. A downed player dies only once nobody stands in the fight, so whoever is up is taken out of the room
    /// first. False: a hero is still not back after <paramref name="seconds"/>.
    /// </summary>
    internal static async Task<bool> WaitAlive(IHarnessBackend backend, string host, string client, string staging, TextWriter output, int seconds = 90, int pollMs = 2000) {
        async Task<bool> Busy(string inst) {
            var r = await Hx.Call(backend, inst, "status", null, 15000);
            if (!Hx.Ok(r)) return true;
            var hero = Hx.R(r)?["hero"];
            return (bool?) hero?["dead"] == true || Hx.Num(hero?["health"]) is <= 0 ||
                   (string?) Hx.R(r)?["game"]?["gameState"] is "EXITING_LEVEL" or "ENTERING_LEVEL" or "LOADING";
        }

        var both = new[] { client, host };
        var busy = new List<string>();
        foreach (var inst in both)
            if (await Busy(inst)) busy.Add(inst);
        if (busy.Count == 0) return true;
        output.WriteLine($"batch: {string.Join(", ", busy)}: the hero is down or dying, nothing is written until that is over");
        foreach (var inst in both.Except(busy))
            await Hx.Call(backend, inst, "scene/load", new JsonObject { ["scene"] = staging, ["gate"] = "left1", ["noRecipes"] = true }, 90000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var calm = 0; calm < 2;) {
            if (clock.Elapsed.TotalSeconds > seconds) {
                output.WriteLine($"batch: a hero is still down or dying after {seconds} s: nothing is put back");
                return false;
            }

            await Task.Delay(pollMs, FlowContext.Ct);
            calm = await Busy(client) || await Busy(host) ? 0 : calm + 1;
        }

        return true;
    }

    /// <summary>Out of the arena first (a scene writes its saved data when it is left), then boss-restore. True: every changed value is back.</summary>
    internal static async Task<bool> PutBack(IHarnessBackend backend, string host, string client, Dictionary<string, string> startVars, string staging, TextWriter output) {
        foreach (var inst in new[] { client, host }) {
            var r = await Hx.Call(backend, inst, "scene/load", new JsonObject { ["scene"] = staging, ["gate"] = "left1", ["noRecipes"] = true }, 90000);
            var error = !Hx.Ok(r) ? Hx.Err(r) : await Hx.EnsureHeroReady(backend, inst, staging, "left1", 90000);
            if (error != null) output.WriteLine($"batch: {inst}: {staging}: {error}");
        }

        return await Program.RunFlowAny(backend, "boss-restore", RestoreVars(startVars, client), new JsonObject { ["game"] = host }, output, 240000) == "passed";
    }

    /// <summary>The ledger's 'late' check: ok when a late joiner found nothing, partly with the number of real late-only lines; nothing for a run that did not get there.</summary>
    internal static List<BossLedger.Entry> LedgerEntries(Row row, string dir) {
        if (row.Result != "ok" || row.Late == null || row.Settings == null) return new();
        var src = Path.Combine(dir, "late-later", "summary.md");
        // the grouped intro leftovers are not something a player notices
        var real = row.Late.Value - IntroLines(dir);
        if (real <= 0 && row.Settings == 0) return [new("late", "ok", "Late joiner: room compared with being there from the start, nothing differs", src)];
        var parts = new List<string>();
        if (real > 0) parts.Add($"{real} thing(s) in the room");
        if (row.Settings > 0) parts.Add($"{row.Settings} room setting(s)");
        return [new("late", "partly", $"Late joiner: {string.Join(" and ", parts)} differ(s)", src)];
    }

    private static int IntroLines(string dir) => new[] { "late-early", "late-later" }.Select(l => Path.Combine(dir, l, "summary.json"))
        .Any(f => File.Exists(f) && (JsonNode.Parse(File.ReadAllText(f))?["findings"] as JsonArray ?? []).Any(x => (string?) x?["object"] == RoomCompare.IntroLeftovers)) ? 1 : 0;

    /// <summary>The vars of boss-restore that undo what boss-start did with these.</summary>
    internal static Dictionary<string, string> RestoreVars(Dictionary<string, string> start, string client) {
        var v = new Dictionary<string, string> { ["otherInstance"] = client, ["defeatedFlag"] = start.GetValueOrDefault("defeatedFlag", ""), ["restoreFromSnapshot"] = "true" };
        if (start.TryGetValue("admin", out var admin)) v["admin"] = admin;
        if (start.GetValueOrDefault("resetId", "").Length > 0) { v["serverScene"] = start["dataScene"]; v["serverId"] = start["resetId"]; }
        if (start.TryGetValue("quests", out var quests)) v["quests"] = quests;
        return v;
    }

    /// <summary>"all" or ids/names; each with the reason why it is not run (null: run it).</summary>
    internal static List<(JsonObject boss, string? skip)> Select(List<JsonObject> known, string list, HashSet<string> slow) {
        // noFight: entries that are no single boss fight (guard flags, crews, gauntlets, NPC games) say why instead of what field is empty
        string? Cannot(JsonObject b) => (b["noFight"]?.ToString() ?? "") is { Length: > 0 } why ? $"no single boss fight: {why}"
            : (b["scene"]?.ToString() ?? "") == "" ? "no scene in bosses.json" : (b["bossEntityName"]?.ToString() ?? "") == "" ? "no boss entity name" : null;
        if (list == "all")
            return known.Select(b => (b, Cannot(b) ?? ((bool?) b["noArena"] == true ? "no arena"
                : b["confidence"]?.ToString() is "guess" or "unknown" ? "scene is a guess"
                : slow.Contains(b["scene"]!.ToString()) && (bool?) b["slowVerified"] != true ? "slow scene" : null))).ToList();
        return list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(name => {
            var found = known.FirstOrDefault(b => new[] { "id", "name", "bossEntityName" }.Any(k => string.Equals(b[k]?.ToString(), name, StringComparison.OrdinalIgnoreCase)))
                        ?? throw new CliError($"late-batch: no boss '{name}' in data/bosses.json");
            return (found, Cannot(found));
        }).DistinctBy(x => x.found["id"]!.ToString()).ToList();
    }

    /// <summary>The table of a late batch: what a finished boss's run was, and the late-entry specific part of <see cref="Batch"/>.</summary>
    internal static Task<List<Row>> Run(List<(JsonObject boss, string? skip)> bosses, string dir, bool retryFailed,
        Func<JsonObject, Task<RoomDiff.LateOutcome>> run, Func<JsonObject, Task<bool>> restore, Func<Row, Task>? done = null, Func<List<string>>? extra = null) =>
        Batch<Row>.Run(bosses, dir, "batch.json", retryFailed, async (boss, row) => {
            (row.Settings, row.Late) = (null, null);
            var outcome = await run(boss);
            (row.Result, row.Settings, row.Late) = (outcome.Result, outcome.Settings, outcome.Late);
        }, restore, rows => "# Late entry, all bosses\n\n" + Table(rows), done, extra);

    internal static string Table(List<Row> rows) {
        var s = new StringBuilder("| boss | settings lines | late-only lines | result | minutes |\n|---|---|---|---|---|\n");
        foreach (var r in rows)
            s.Append($"| {r.Boss} | {r.Settings?.ToString() ?? "-"} | {r.Late?.ToString() ?? "-"} | {Hx.Md(r.Result)}{(r.Restored ? "" : " (NOT put back)")} | {Hx.F(r.Minutes)} |\n");
        return s.ToString();
    }
}
