using System.Text;
using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>
/// `harness coverage`: how much is validated at a glance. Every census entity type in exactly one bucket (planned | boss-matrix | activation-needed |
/// not-synced | unknown) with the last ledger result (pass | fail | skip | never-run) and the SSMP version it ran against, plus bosses (by boss id) and
/// world flags (by class: world / personal / items). Reads the census, data/bosses.json, data/not-synced-types.json and the results ledger; changes nothing.
/// </summary>
internal static class CoverageReport {
    internal sealed record Result(string Status, string? Ssmp, string? At, string? Harness) {
        public static readonly Result Never = new("never-run", null, null, null);
        public static readonly Result NotApplicable = new("n/a", null, null, null);
    }

    /// <summary>pass | fail | skip (every check skipped) for one ledger unit.</summary>
    internal static Result OfUnit(JsonObject? u) {
        if (u == null) return Result.Never;
        var checks = (u["checks"] as JsonObject)?.Select(kv => kv.Value as JsonObject).Where(c => c != null).ToList() ?? [];
        var pass = (bool?) u["pass"] == true;
        var allSkipped = pass && checks.Count > 0 && checks.All(c => (bool?) c!["skipped"] == true);
        var lp = u["lastPass"] as JsonObject;
        var notTestable = !pass && (string?) u["verdict"] == "not-testable";
        return new Result(notTestable ? "not-testable" : !pass ? "fail" : allSkipped ? "skip" : "pass", (string?) u["ssmp"], (string?) u["at"], (string?) u["harness"] ?? (string?) lp?["harness"]);
    }

    /// <summary>Several units (a boss's nonhost/scenehost runs): any fail = fail, any never = the weakest, else pass/skip; version of the newest.</summary>
    internal static Result Combine(IEnumerable<JsonObject?> units) {
        var rs = units.Select(OfUnit).ToList();
        if (rs.Count == 0) return Result.Never;
        var newest = rs.Where(r => r.At != null).OrderByDescending(r => r.At, StringComparer.Ordinal).FirstOrDefault() ?? rs[0];
        var status = rs.Any(r => r.Status == "fail") ? "fail" : rs.Any(r => r.Status == "not-testable") ? "not-testable" : rs.All(r => r.Status == "skip") ? "skip" : rs.Any(r => r.Status == "pass") ? "pass" : "never-run";
        return new Result(status, newest.Ssmp, newest.At, newest.Harness);
    }

    private static string Short(string? s, int n = 10) => s == null ? "-" : s.Length <= n ? s : s[..n];
    private static string Day(string? iso) => iso == null ? "-" : iso[..Math.Min(10, iso.Length)];

    public static int Command(Args a) {
        var ledger = LedgerStore.Open(a.Option("ledger"));
        var census = CensusLocator.Resolve(a.Option("census"));
        if (!File.Exists(census)) throw new CliError($"census file {census} not found (run `harness flow census` first, or pass --census FILE)");
        var doc = JsonNode.Parse(File.ReadAllText(census))!;
        var slow = a.Flag("include-slow") ? new HashSet<string>() : SlowScenes.Load().Keys.ToHashSet(StringComparer.Ordinal);
        var bosses = DataFiles.Load("bosses.json");
        var classes = TypeBuckets.Classify(doc, bosses, DataFiles.Load("not-synced-types.json"), new ClassifyOptions(false, false, slow));
        var units = ledger.All().ToDictionary(x => x.id, x => x.u, StringComparer.Ordinal);
        // "latest" version = the SSMP commit of the newest PASSING unit (a lone failing run on a newer commit must not make everything look stale); --ssmp overrides.
        var latest = a.Option("ssmp") ?? units.Values.Where(u => (bool?) u["pass"] == true).Select(u => ((string?) u["at"], (string?) u["ssmp"])).Where(x => x.Item1 != null && x.Item2 != null).OrderByDescending(x => x.Item1, StringComparer.Ordinal).FirstOrDefault().Item2;

        // --- per type ---
        var rows = new List<(TypeClass c, Result r)>();
        foreach (var c in classes) {
            Result r;
            if (c.BucketName == Bucket.NotSynced) r = Result.NotApplicable;
            else if (c.BucketName == Bucket.BossMatrix && c.Bosses.Count > 0) {
                var bossUnits = c.Bosses.SelectMany(id => units.Where(kv => kv.Key.StartsWith($"boss:{id}/", StringComparison.Ordinal)).Select(kv => (JsonObject?) kv.Value)).ToList();
                r = bossUnits.Count > 0 ? Combine(bossUnits) : OfUnit(units.GetValueOrDefault("entity:" + c.Type));
            } else r = OfUnit(units.GetValueOrDefault("entity:" + c.Type));
            rows.Add((c, r));
        }

        // --- bosses ---
        var bossRows = new List<(string id, string name, string kind, Result r, string detail)>();
        foreach (var b in (bosses?["bosses"] as JsonArray ?? []).OfType<JsonObject>()) {
            var id = (string?) b["id"] ?? "?";
            var bu = units.Where(kv => kv.Key.StartsWith($"boss:{id}/", StringComparison.Ordinal)).ToList();
            var detail = string.Join(" ", bu.Select(kv => $"{kv.Key[(kv.Key.IndexOf('/') + 1)..]}={OfUnit(kv.Value).Status}"));
            bossRows.Add((id, (string?) b["name"] ?? id, (string?) b["kind"] ?? "boss", Combine(bu.Select(kv => (JsonObject?) kv.Value)), detail));
        }

        // --- world flags (every synced key of save-data.json; see WorldModel) ---
        var world = WorldSection(a, doc, units, latest);

        var json = Build(doc, census, ledger.Path, latest, rows, bossRows, world.json);
        if (a.Option("json") is { Length: > 0 } jp) Hx.WriteAtomic(jp, json.ToJsonString(Json.Pretty));
        var text = Render(json, rows, bossRows, a.Flag("summary"), a.Flag("all"), latest, world.text);
        Console.Write(text);
        return 0;
    }

    private static JsonObject Build(JsonNode doc, string census, string ledgerPath, string? latest, List<(TypeClass c, Result r)> rows, List<(string id, string name, string kind, Result r, string detail)> bossRows, JsonObject worldJson) {
        JsonObject Counts(IEnumerable<Result> rs) {
            var l = rs.ToList();
            return new JsonObject { ["total"] = l.Count, ["pass"] = l.Count(x => x.Status == "pass"), ["fail"] = l.Count(x => x.Status == "fail"), ["skip"] = l.Count(x => x.Status == "skip"), ["notTestable"] = l.Count(x => x.Status == "not-testable"), ["neverRun"] = l.Count(x => x.Status == "never-run"), ["notApplicable"] = l.Count(x => x.Status == "n/a"), ["passOnLatestSsmp"] = l.Count(x => x.Status == "pass" && x.Ssmp == latest) };
        }

        var o = new JsonObject { ["census"] = census, ["ledger"] = ledgerPath, ["latestSsmp"] = latest, ["censusTypes"] = rows.Count };
        var buckets = new JsonObject();
        foreach (var b in Bucket.All) buckets[b] = Counts(rows.Where(x => x.c.BucketName == b).Select(x => x.r));
        o["buckets"] = buckets;
        o["entities"] = new JsonArray(rows.Select(x => (JsonNode) new JsonObject { ["type"] = x.c.Type, ["bucket"] = x.c.BucketName, ["result"] = x.r.Status, ["ssmp"] = x.r.Ssmp, ["at"] = x.r.At, ["boss"] = x.c.Bosses.Count > 0 ? string.Join(",", x.c.Bosses) : null, ["ssmpNotRegistered"] = x.c.SsmpNotRegistered, ["reason"] = x.c.Reason }).ToArray());
        o["bosses"] = new JsonObject { ["summary"] = Counts(bossRows.Select(b => b.r)), ["list"] = new JsonArray(bossRows.Select(b => (JsonNode) new JsonObject { ["id"] = b.id, ["name"] = b.name, ["kind"] = b.kind, ["result"] = b.r.Status, ["ssmp"] = b.r.Ssmp, ["at"] = b.r.At, ["detail"] = b.detail }).ToArray()) };
        o["world"] = worldJson;
        return o;
    }

    /// <summary>
    /// World flags by class, counted over EVERY synced key of SSMP's save-data.json (PlayerData world/personal bool|int|float, persistent bool/int scene items by class),
    /// with the exclusions (Sync=false, session, non-scalar ...) and their reasons, per-class planned/pass/fail/skip/never-run, the full-run plan estimate and the part still to run.
    /// </summary>
    private static (JsonObject json, string text) WorldSection(Args a, JsonNode doc, Dictionary<string, JsonObject> units, string? latest) {
        var sb = new StringBuilder();
        var o = new JsonObject();
        sb.AppendLine("WORLD FLAGS (ledger units world:<class>:<key>; every synced key of save-data.json is in the plan, nothing sampled):");
        try {
            var src = GitChangeSource.Locate(a.Option("ssmp-repo"));
            var opts = PlanGen.WorldOpts.From(a, src?.Repo);
            var model = PlanGen.LoadWorldModel(a, opts);
            var cfg = TierConfig.Load(a.Option("tiers"));
            var ledger = LedgerStore.Open(a.Option("ledger"));
            var chunks = model.Chunks(opts.Modes, opts.WorldBatch, opts.PersonalBatch, opts.ItemBatch);
            sb.AppendLine($"  {"class",-22} {"synced",6} {"planned",7} {"pass",6} {"fail",6} {"skip",5} {"never",6} {"pass@latest",11}");
            var classes = new JsonArray();
            foreach (var mode in WorldModel.Modes) {
                var ks = model.Keys.Where(k => k.Mode == mode).ToList();
                var planned = opts.Modes.Contains(mode) ? ks.Count : 0;
                var rs = ks.Select(k => (k, r: units.TryGetValue(k.Unit, out var u) ? OfUnit(u) : Result.Never)).ToList();
                var pass = rs.Count(x => x.r.Status == "pass");
                var fail = rs.Count(x => x.r.Status == "fail");
                var skip = rs.Count(x => x.r.Status == "skip");
                var never = rs.Count(x => x.r.Status == "never-run");
                var atLatest = rs.Count(x => x.r.Status == "pass" && x.r.Ssmp == latest);
                // save-read: units whose last run verified the joiner's slot FILE (plugin save/read): save-merge check passed / failed / not run (skipped or absent)
                int SaveChk(Func<JsonObject, bool> f) => ks.Count(k => units.TryGetValue(k.Unit, out var u) && u["checks"]?["save-merge"] is JsonObject c && f(c));
                var srPass = SaveChk(c => (bool?) c["skipped"] != true && (bool?) c["pass"] == true);
                var srFail = SaveChk(c => (bool?) c["skipped"] != true && (bool?) c["pass"] != true);
                sb.AppendLine($"  {WorldModel.ModeTitle(mode),-22} {ks.Count,6} {planned,7} {pass,6} {fail,6} {skip,5} {never,6} {atLatest,11}   save-read {srPass} ok / {srFail} fail");
                classes.Add(new JsonObject { ["class"] = mode, ["title"] = WorldModel.ModeTitle(mode), ["total"] = ks.Count, ["planned"] = planned, ["pass"] = pass, ["fail"] = fail, ["skip"] = skip, ["neverRun"] = never, ["passOnLatestSsmp"] = atLatest, ["saveRead"] = new JsonObject { ["pass"] = srPass, ["fail"] = srFail } });
            }

            o["classes"] = classes;
            var ex = new JsonArray();
            sb.AppendLine($"  excluded from the plan ({model.Excluded.Count} entries, each with its reason):");
            foreach (var g in model.Excluded.GroupBy(e => (e.Section, e.Reason)).OrderBy(g => g.Key.Section).ThenByDescending(g => g.Count())) {
                var n = g.Key.Section is "geoRocks" or "stringListVariables" or "vectorListVariables" or "intListVariables" ? model.MappingCounts.GetValueOrDefault(g.Key.Section) : g.Count();
                sb.AppendLine($"    {g.Key.Section,-20} {n,5}  {Trunc(g.Key.Reason, 120)}");
                ex.Add(new JsonObject { ["section"] = g.Key.Section, ["count"] = n, ["reason"] = g.Key.Reason, ["keys"] = new JsonArray(g.Select(e => (JsonNode) JsonValue.Create(e.Key)!).ToArray()) });
            }

            o["excluded"] = ex;
            var rejoinEvery = cfg.RejoinEvery(Tier.Full);
            var clients = 1;
            var fullSec = WorldModel.EstimateSeconds(chunks, ledger, cfg, rejoinEvery, clients);
            var head = src?.Head;
            var todo = chunks.Select(c => new WorldChunk(c.Mode, c.Label, c.Index, c.Keys.Where(k => !(units.TryGetValue(k.Unit, out var u) && OfUnit(u).Status is "pass" or "skip" && head != null && (OfUnit(u).Ssmp is { } sv) && (head.StartsWith(sv) || sv.StartsWith(head)))).ToList())).Where(c => c.Keys.Count > 0).ToList();
            var todoSec = WorldModel.EstimateSeconds(todo, ledger, cfg, rejoinEvery, clients);
            var totalKeys = model.Keys.Count;
            sb.AppendLine($"  plan (tier full, every synced key): {totalKeys} keys in {chunks.Count} batches, estimate about {fullSec / 3600.0:0.#} h on one host + {clients} client(s) (late-join rejoin every batch; scene loads on first run)");
            sb.AppendLine($"  not yet passed on the current SSMP commit ({head ?? "unknown"}): {todo.Sum(c => c.Keys.Count)} keys in {todo.Count} batches, about {todoSec / 3600.0:0.#} h; resume with `gen-plan world-matrix --tier full --resume`, split with `--shard I/N`");
            o["plan"] = new JsonObject { ["keys"] = totalKeys, ["batches"] = chunks.Count, ["estimateHours"] = Math.Round(fullSec / 3600.0, 2), ["remainingKeys"] = todo.Sum(c => c.Keys.Count), ["remainingBatches"] = todo.Count, ["remainingHours"] = Math.Round(todoSec / 3600.0, 2), ["saveData"] = model.Source };
            o["note"] = "totals = every synced key of save-data.json; planned = in the default plan";
        } catch (Exception e) when (e is CliError or IOException or System.Text.Json.JsonException) {
            o["note"] = "world coverage unavailable: " + e.Message;
            sb.AppendLine("  (unavailable: " + e.Message + ")");
        }

        return (o, sb.ToString());
    }

    private static string Render(JsonObject json, List<(TypeClass c, Result r)> rows, List<(string id, string name, string kind, Result r, string detail)> bossRows, bool summary, bool all, string? latest, string worldText) {
        var sb = new StringBuilder();
        var b = (JsonObject) json["buckets"]!;
        sb.AppendLine($"COVERAGE  census {json["census"]}  ledger {json["ledger"]}  latest SSMP version (newest pass): {latest ?? "-"}");
        sb.AppendLine();
        sb.AppendLine($"ENTITY TYPES: {rows.Count} census types");
        sb.AppendLine($"  {"bucket",-18} {"types",5} {"pass",5} {"fail",5} {"skip",5} {"never",5} {"n/a",5} {"pass@latest",11}");
        foreach (var k in Bucket.All) {
            var c = (JsonObject) b[k]!;
            sb.AppendLine($"  {k,-18} {c["total"],5} {c["pass"],5} {c["fail"],5} {c["skip"],5} {c["neverRun"],5} {c["notApplicable"],5} {c["passOnLatestSsmp"],11}");
        }

        var nPass = rows.Count(x => x.r.Status == "pass");
        var nPassLatest = rows.Count(x => x.r.Status == "pass" && x.r.Ssmp == latest);
        var syncable = rows.Count(x => x.c.BucketName != Bucket.NotSynced);
        sb.AppendLine($"  fully validated (last result pass): {nPass} of {syncable} syncable types ({rows.Count - syncable} not synced by design); {nPassLatest} of them on the latest SSMP version");
        var notReg = rows.Where(x => x.c.SsmpNotRegistered).ToList();
        sb.AppendLine($"  SSMP: not registered (real enemies, SSMP decides: register or add to not-synced-types.json): {notReg.Count}");
        sb.AppendLine();

        var shown = summary ? [] : rows.Where(x => all || x.c.BucketName != Bucket.Planned || x.r.Status != "pass").ToList();
        if (!summary) {
            sb.AppendLine($"  {"type",-34} {"bucket",-17} {"result",-9} {"ssmp",-10} {"date",-10}  note");
            foreach (var (c, r) in rows.OrderBy(x => Array.IndexOf(Bucket.All, x.c.BucketName)).ThenBy(x => x.r.Status == "pass" ? 1 : 0).ThenBy(x => x.c.Type, StringComparer.Ordinal)) {
                if (!shown.Any(s => s.c == c)) continue;
                var note2 = c.SsmpNotRegistered ? "SSMP: not registered" : c.Bosses.Count > 0 ? "boss " + string.Join(",", c.Bosses) : c.BucketName == Bucket.Planned ? "" : Trunc(c.Reason, 110);
                sb.AppendLine($"  {Trunc(c.Type, 34),-34} {c.BucketName,-17} {r.Status,-9} {Short(r.Ssmp),-10} {Day(r.At),-10}  {note2}");
            }

            if (!all) sb.AppendLine($"  ({rows.Count - shown.Count} planned types with a passing result hidden; --all lists them)");
            sb.AppendLine();
        }

        var bs = (JsonObject) ((JsonObject) json["bosses"]!)["summary"]!;
        sb.AppendLine($"BOSSES (data/bosses.json): {bs["total"]} ids: {bs["pass"]} pass ({bs["passOnLatestSsmp"]} on latest SSMP), {bs["fail"]} fail, {bs["skip"]} skip, {bs["neverRun"]} never-run");
        if (!summary) {
            foreach (var x in bossRows.OrderBy(x => x.r.Status == "pass" ? 1 : 0).ThenBy(x => x.id, StringComparer.Ordinal))
                sb.AppendLine($"  {x.id,-30} {x.r.Status,-9} {Short(x.r.Ssmp),-10} {Day(x.r.At),-10}  {x.detail}");
            sb.AppendLine();
        }

        sb.Append(worldText);
        return sb.ToString();
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "~";
}
