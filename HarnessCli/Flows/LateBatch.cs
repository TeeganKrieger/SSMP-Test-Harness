using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// `harness late-batch`: <see cref="RoomDiff.LateEntry"/> over a list of bosses, boss-restore after each, one summary table. The state is kept in
/// DIR/batch.json after every step, so the same command with the same --out goes on where it stopped.
/// </summary>
internal static class LateBatch {
    private const string Usage = "usage: harness late-batch --host INSTANCE --client INSTANCE --bosses all|ID,ID,... [--out DIR (again: resume)] [--retry-failed] [--after 15] " +
                                 "[--admin INSTANCE] [--staging Bay_01] [--var k=v]...";

    /// <summary>One row of the table. Result: "ok", "fight not started ...", "error: ...", "skipped: ...", "running".</summary>
    internal sealed class Row {
        public string Boss { get; set; } = "";
        public string Result { get; set; } = "";
        public int? Settings { get; set; }
        public int? Late { get; set; }
        public double Minutes { get; set; }
        /// <summary>The boss was put back (or nothing was ever changed for it).</summary>
        public bool Restored { get; set; } = true;
    }

    public static async Task<int> Command(Args a) {
        var host = a.Option("host") ?? throw new UsageException(Usage);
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
        Environment.SetEnvironmentVariable("HARNESS_NO_RECIPES", "1");
        await using var backend = await Program.BackendFor(a);

        Dictionary<string, string> Vars(JsonObject b) {
            var v = RoomDiff.BossVars(b);
            foreach (var (k, value) in extra) v[k] = value;
            return v;
        }

        Task<RoomDiff.LateOutcome> RunOne(JsonObject boss) => RoomDiff.RunLate(backend, host, client, Vars(boss), Path.Combine(dir, boss["id"]!.ToString()), after, staging);

        // out of the arena first (a scene writes its saved data when it is left), then every changed value back
        async Task<bool> Restore(JsonObject boss) {
            var vars = Vars(boss);
            foreach (var inst in new[] { client, host }) {
                var r = await Hx.Call(backend, inst, "scene/load", new JsonObject { ["scene"] = staging, ["gate"] = "left1", ["noRecipes"] = true }, 90000);
                var error = !Hx.Ok(r) ? Hx.Err(r) : await Hx.EnsureHeroReady(backend, inst, staging, "left1", 90000);
                if (error != null) Console.Error.WriteLine($"late-batch: {inst}: {staging}: {error}");
            }

            return await Program.RunFlowAny(backend, "boss-restore", RestoreVars(vars, client), new JsonObject { ["game"] = host }, Console.Out, 240000) == "passed";
        }

        var rows = await Run(bosses, dir, a.Flag("retry-failed"), RunOne, Restore);
        Console.WriteLine();
        Console.Write(Table(rows));
        Console.WriteLine($"late-batch: {Path.Combine(dir, "summary.md")}");
        return rows.All(r => r.Restored) && rows.Count(r => r.Result != "") == bosses.Count ? 0 : 2;
    }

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
        string? Cannot(JsonObject b) => (b["scene"]?.ToString() ?? "") == "" ? "no scene in bosses.json" : (b["bossEntityName"]?.ToString() ?? "") == "" ? "no boss entity name" : null;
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

    /// <summary>
    /// Each boss: run, then restore (also after a failure). A boss with a result is not run again (errors and unfinished ones are; "fight not started" with
    /// retryFailed). A boss that cannot be put back ends the batch: the next one would start from changed values.
    /// </summary>
    internal static async Task<List<Row>> Run(List<(JsonObject boss, string? skip)> bosses, string dir, bool retryFailed,
        Func<JsonObject, Task<RoomDiff.LateOutcome>> run, Func<JsonObject, Task<bool>> restore) {
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "batch.json");
        var rows = File.Exists(file) ? JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(file))! : new List<Row>();

        void Save() {
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(file + ".tmp", file, true);
            File.WriteAllText(Path.Combine(dir, "summary.md"), "# Late entry, all bosses\n\n" + Table(rows));
        }

        async Task<bool> PutBack(JsonObject boss, Row row) {
            try {
                row.Restored = await restore(boss);
            } catch (Exception e) when (e is not (SaveAlertException or OperationCanceledException)) {
                Console.Error.WriteLine($"late-batch: boss-restore of {row.Boss}: {e.Message}");
                row.Restored = false;
            }

            Save();
            if (!row.Restored) Console.Error.WriteLine($"late-batch: {row.Boss} could not be put back; stopping. Fix it (boss-restore), then run the same command again.");
            return row.Restored;
        }

        // first what an earlier run left changed
        foreach (var (boss, _) in bosses) {
            var left = rows.FirstOrDefault(r => r.Boss == boss["id"]!.ToString());
            if (left is { Restored: false } && !await PutBack(boss, left)) return rows;
        }

        foreach (var (boss, skip) in bosses) {
            var id = boss["id"]!.ToString();
            var row = rows.FirstOrDefault(r => r.Boss == id);
            var done = row != null && row.Result != "running" && !row.Result.StartsWith("error", StringComparison.Ordinal) && !row.Result.StartsWith("skipped", StringComparison.Ordinal) &&
                       !(retryFailed && row.Result != "ok");
            if (done) continue;
            if (row == null) rows.Add(row = new Row { Boss = id });
            if (skip != null) {
                row.Result = "skipped: " + skip;
                Save();
                continue;
            }

            Console.WriteLine($"=== late-batch: {id} ===");
            (row.Result, row.Settings, row.Late, row.Restored) = ("running", null, null, false);
            Save();
            var clock = Stopwatch.StartNew();
            try {
                var outcome = await run(boss);
                (row.Result, row.Settings, row.Late) = (outcome.Result, outcome.Settings, outcome.Late);
            } catch (Exception e) when (e is not (SaveAlertException or OperationCanceledException)) {
                Console.Error.WriteLine($"late-batch: {id}: {e.Message}");
                row.Result = "error: " + e.Message;
            }

            var restored = await PutBack(boss, row);
            row.Minutes = Math.Round(clock.Elapsed.TotalMinutes, 1);
            Save();
            if (!restored) break;
        }

        return rows;
    }

    internal static string Table(List<Row> rows) {
        var s = new StringBuilder("| boss | settings lines | late-only lines | result | minutes |\n|---|---|---|---|---|\n");
        foreach (var r in rows)
            s.Append($"| {r.Boss} | {r.Settings?.ToString() ?? "-"} | {r.Late?.ToString() ?? "-"} | {Hx.Md(r.Result)}{(r.Restored ? "" : " (NOT put back)")} | {Hx.F(r.Minutes)} |\n");
        return s.ToString();
    }
}
