using System.Diagnostics;
using System.Text.Json.Nodes;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftests of the speed/tier tooling: scene set cover, results ledger, staleness, tier selection (no game needed; a temp git repo stands in for SSMP).</summary>
internal static class TierSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    private sealed class FakeSource(string? head, Dictionary<string, List<string>?> changed, Dictionary<(string, string), string?>? files = null) : IChangeSource {
        public string? Head => head;
        public IReadOnlyList<string>? ChangedFiles(string from) => changed.GetValueOrDefault(from);
        public string? FileAt(string commit, string path) => files != null && files.TryGetValue((commit, path), out var v) ? v : null;
    }

    public static int Run() {
        _failures = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "harness-tier-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", Path.Combine(tmp, "reports"));
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", Path.Combine(tmp, "no-overrides")); // shipped flows/data only, never the installed copy
        try {
            SetCover();
            Globs();
            Staleness();
            Selection(tmp);
            Mechanisms();
            GitIntegration(tmp);
            PairBSafety(tmp);
            Killers(tmp);
            SsmpBuildProvenance(tmp);
            DyingPhaseAndBossData(tmp);
        } catch (Exception e) {
            Check(false, "tier selftest threw " + e);
        } finally {
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }

        return _failures;
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> Scenes(params (string scene, string[] types)[] s) =>
        s.ToDictionary(x => x.scene, x => (IReadOnlySet<string>) x.types.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    private static void SetCover() {
        var by = Scenes(("S1", ["A", "B", "C"]), ("S2", ["C", "D"]), ("S3", ["D"]), ("S4", ["A"]));
        var cost = new Dictionary<string, (int, long)> { ["S1"] = (3, 100), ["S2"] = (2, 100), ["S3"] = (1, 100), ["S4"] = (1, 100) };
        var (b, un) = SceneCover.Group(by, cost, ["A", "B", "C", "D"], 10);
        Check(b.Count == 2 && b[0].Scene == "S1" && b[0].Types.SequenceEqual(["A", "B", "C"]) && b[1].Scene == "S3" && b[1].Types.SequenceEqual(["D"]) && un.Count == 0,
            $"set cover: greedy picks the scene covering most types first, then the cheapest for the rest ({string.Join(" | ", b.Select(x => x.Scene + ":" + string.Join(",", x.Types)))})");
        var cost2 = new Dictionary<string, (int, long)> { ["S1"] = (1, 100), ["S2"] = (2, 100), ["S3"] = (3, 100), ["S4"] = (3, 100) };
        var (b2, _) = SceneCover.Group(by, cost2, ["A", "B", "C", "D"], 2);
        Check(b2[0].Scene == "S1" && b2[0].Types.SequenceEqual(["A", "B"]) && b2.SelectMany(x => x.Types).OrderBy(x => x).SequenceEqual(["A", "B", "C", "D"]), "set cover: batch cap 2 takes the rarest types first, every type covered once");
        var (b3, un3) = SceneCover.Group(by, cost, ["A", "Z"], 10);
        Check(b3.Count == 1 && b3[0].Scene == "S4" && b3[0].Types.SequenceEqual(["A"]) && un3.SequenceEqual(["Z"]), "set cover: only wanted types, tie -> fewer active entities, unknown type reported uncovered");
        var (b4, _) = SceneCover.Group(by, cost, ["D"], 10);
        Check(b4.Count == 1 && b4[0].Scene == "S3", "set cover: tie between S2 and S3 goes to the scene with fewer active entities");
        Check(SceneCover.Group(by, cost, [], 5).Batches.Count == 0, "set cover: nothing wanted -> no batches");
    }

    private static void Globs() {
        Check(CodeAreas.Glob("SSMP/Game/Client/Entity/**").IsMatch("SSMP/Game/Client/Entity/Action/X.cs") && !CodeAreas.Glob("SSMP/Game/Client/Entity/**").IsMatch("SSMP/Game/Client/Save/X.cs"), "glob: ** crosses directories");
        Check(CodeAreas.Glob("SSMP/Game/Server/ServerEntity*.cs").IsMatch("SSMP/Game/Server/ServerEntityData.cs") && !CodeAreas.Glob("SSMP/Game/Server/*.cs").IsMatch("SSMP/Game/Server/Save/X.cs"), "glob: * stays inside a directory");
    }

    private static CodeAreas Areas() => CodeAreas.Parse((JsonObject) JsonNode.Parse("""
        { "kinds": {
            "entity": { "globs": ["SSMP/Game/Client/Entity/**"], "registry": { "file": "SSMP/Resource/entity-registry.json", "field": "type" } },
            "boss":   { "globs": ["SSMP/Game/Client/Entity/BossRegistry.cs", "SSMP/Resource/save-data.json"] },
            "world":  { "globs": ["SSMP/Game/Client/Save/**"] } } }
        """)!);

    private static void Staleness() {
        var areas = Areas();
        var ch = new Dictionary<string, List<string>?> {
            ["same"] = [], ["core"] = ["SSMP/Game/Client/Entity/Entity.cs", "README.md"], ["reg"] = ["SSMP/Resource/entity-registry.json"],
            ["boss"] = ["SSMP/Game/Client/Entity/BossRegistry.cs"], ["save"] = ["SSMP/Game/Client/Save/WorldMerge.cs"], ["docs"] = ["docs/x.md"], ["unknown"] = null
        };
        var reg1 = """[ {"type":"A","components":["Rotation"]}, {"type":"B","components":["Rotation"]} ]""";
        var reg2 = """[ {"type":"A","components":["Rotation","Extra"]}, {"type":"B","components":["Rotation"]} ]""";
        var src = new FakeSource("h2", ch, new() { [("HEAD", "SSMP/Resource/entity-registry.json")] = reg2, [("reg", "SSMP/Resource/entity-registry.json")] = reg1 });
        Check(!areas.Check("entity:A", "same", src).Stale && !areas.Check("entity:A", "docs", src).Stale, "stale: nothing relevant changed -> not stale");
        Check(areas.Check("entity:A", "core", src).Stale && areas.Check("entity:B", "core", src).Stale, "stale: generic entity core file changed -> every entity unit stale");
        Check(areas.Check("entity:A", "reg", src).Stale && !areas.Check("entity:B", "reg", src).Stale, "stale: registry entry of A changed -> only A stale, B (unchanged entry) is not");
        Check(!areas.Check("world:world:flag", "core", src).Stale && areas.Check("world:world:flag", "save", src).Stale, "stale: entity core does not stale world flags; Save/WorldMerge does");
        Check(areas.Check("boss:moorwing/nonhost", "boss", src).Stale && !areas.Check("boss:moorwing/nonhost", "save", src).Stale, "stale: BossRegistry.cs stales bosses");
        Check(areas.Check("entity:A", "unknown", src).Stale && areas.Check("entity:A", null, src).Stale && areas.Check("entity:A", "same", null).Stale, "stale: unknown commit / none recorded / no repo -> stale (conservative)");
        Check(areas.Check("mystery:x", "same", src).Stale, "stale: a kind without a code-area mapping is stale");
        var unreadable = new FakeSource("h2", ch);
        Check(areas.Check("entity:B", "reg", unreadable).Stale, "stale: registry changed and not comparable -> stale");
    }

    private static void Selection(string tmp) {
        // two stores on one file (= two sessions): concurrent records are merged, nothing is lost, no shared temp file collides
        var lp = Path.Combine(tmp, "ledger-conc.json");
        var s1 = LedgerStore.Open(lp);
        var s2 = LedgerStore.Open(lp);
        var cprov = new Provenance("c1", "h1", "p1", "t");
        UnitOutcome CO(string id) => new() { Id = id, Name = id, Pass = true, DurationMs = 1, Evidence = "ok", Checks = new JsonArray() };
        Task.WaitAll(Enumerable.Range(0, 2).Select(w => Task.Run(() => { for (var i = 0; i < 25; i++) (w == 0 ? s1 : s2).Record(CO($"conc:{w}-{i}"), cprov); })).ToArray());
        Check(LedgerStore.Open(lp).Count == 50 && !Directory.GetFiles(tmp, "ledger-conc.json.*.tmp").Any(), "ledger: two stores writing concurrently keep every unit (lock + merge, unique temp files)");
        var ledger = LedgerStore.Open(Path.Combine(tmp, "ledger.json"));
        var prov = new Provenance("c1", "h1", "p1", "t");
        UnitOutcome O(string id, bool pass, long ms = 5000) => new() { Id = id, Name = id, Pass = pass, DurationMs = ms, Evidence = pass ? "ok" : "bad", Checks = new JsonArray(new JsonObject { ["name"] = "hp", ["pass"] = pass, ["skipped"] = false, ["detail"] = "x" }) };
        ledger.Record(O("entity:Fail", false), prov);
        ledger.Record(O("entity:Pass", true, 4000), prov);
        ledger.Record(O("entity:Stale", true), prov with { Ssmp = "old" });
        for (var i = 0; i < 40; i++) ledger.Record(O($"entity:P{i:00}", true), prov);
        ledger.Record(O("entity:Fail", false), prov);
        ledger.Record(O("entity:Pass", true, 6000), prov);
        var u = ledger.Get("entity:Pass")!;
        Check((int?) u["runs"] == 2 && (int?) u["passes"] == 2 && (double?) u["avgMs"] == 5000 && (string?) u["lastPass"]?["ssmp"] == "c1" && u["checks"]?["hp"]?["pass"]?.GetValue<bool>() == true, "ledger: runs, average duration, last pass with provenance, per-check details");
        ledger.Record(O("entity:Pass", false), prov with { Ssmp = "c2" });
        u = ledger.Get("entity:Pass")!;
        Check((bool?) u["pass"] == false && (string?) u["lastPass"]?["ssmp"] == "c1" && ((JsonArray) u["history"]!).Count == 3, "ledger: a later failure keeps the last pass; history kept");
        var regNow = ledger.Record(O("entity:Pass", false), prov with { Ssmp = "c3", Harness = "h2" });
        Check(regNow != null && (string?) regNow["unit"] == "entity:Pass" && (string?) regNow["ssmp"] == "c1..c3" && (string?) regNow["harness"] == "h1..h2", $"regression: passed before, fails now -> SSMP/harness commit range ({regNow?["ssmp"]}, {regNow?["harness"]})");
        Check(ledger.Record(O("entity:NeverPassed", false), prov) == null && ledger.Record(O("entity:Pass", true), prov) == null, "regression: none for a unit that never passed or that passes");
        var reopened = LedgerStore.Open(Path.Combine(tmp, "ledger.json"));
        Check(reopened.Count == 44 && reopened.Get("entity:Fail")?["pass"]?.GetValue<bool>() == false, "ledger: persisted and reloaded");

        var src = new FakeSource("c1", new() { ["c1"] = [], ["old"] = ["SSMP/Game/Client/Entity/Entity.cs"] });
        var areas = Areas();
        var units = new[] { "entity:New", "entity:Fail", "entity:Stale", "entity:Pass" }.Concat(Enumerable.Range(0, 40).Select(i => $"entity:P{i:00}")).ToList();
        var normal = TierSelector.Select(units, Tier.Normal, ledger, areas, src, 0, new Random(1));
        var run = normal.Where(c => c.Run).Select(c => c.Unit).ToList();
        Check(run.SequenceEqual(["entity:Fail", "entity:New", "entity:Stale"]), $"normal: never run + last failed + stale, no canary at 0% ({string.Join(",", run)})");
        Check(normal.First(c => c.Unit == "entity:New").Reason == "never run" && normal.First(c => c.Unit == "entity:Fail").Reason == "never passed" && normal.First(c => c.Unit == "entity:Stale").Reason.StartsWith("stale"), "normal: the reason says why");
        ledger.Record(O("entity:Flip", true), prov);
        ledger.Record(O("entity:Flip", false), prov);
        Check(TierSelector.Select(["entity:Flip"], Tier.Normal, ledger, areas, src, 0, new Random(1)).Single() is { Run: true, Reason: "last run failed" }, "normal: passed once, failed last -> 'last run failed'");
        ledger.Reset("entity:Flip");
        var canary = TierSelector.Select(units, Tier.Normal, ledger, areas, src, 5, new Random(7));
        var cn = canary.Count(c => c.Run && c.Reason.StartsWith("canary"));
        Check(cn == 2 && canary.Count(c => c.Run) == 5, $"normal: 5% canary of the 41 clean passed units = 2 ({cn})");
        var again = TierSelector.Select(units, Tier.Normal, ledger, areas, src, 5, new Random(7));
        Check(canary.Where(c => c.Run).Select(c => c.Unit).SequenceEqual(again.Where(c => c.Run).Select(c => c.Unit)), "normal: canary pick is deterministic for a seed");
        Check(TierSelector.Select(units, Tier.Normal, ledger, areas, null, 0, new Random(1)).Count(c => c.Run) == units.Count, "normal: without an SSMP repo every passed unit counts as stale");
        var full = TierSelector.Select(units, Tier.Full, ledger, areas, src, 5, new Random(1));
        Check(full.All(c => c.Run) && full.Count == units.Count, "full: everything runs, nothing skipped");
        var quick = TierSelector.Select(units, Tier.Quick, ledger, areas, src, 5, new Random(1), new HashSet<string> { "entity:P01", "entity:New" });
        Check(quick.Where(c => c.Run).Select(c => c.Unit).OrderBy(x => x).SequenceEqual(["entity:New", "entity:P01"]), "quick: only the smoke set, regardless of the ledger");
        Check(Math.Abs(TierSelector.UnitSeconds("entity:Pass", ledger, new TierConfig(null)) - 5.0) < 1.5 && TierSelector.UnitSeconds("boss:x/nonhost", ledger, new TierConfig(null)) == 75, "estimate: ledger average, else the default of the kind");
        Check(ledger.Reset("entity:P0*") == 10 && ledger.Get("entity:P05") == null && ledger.Reset("entity:Fail") == 1 && ledger.Reset("nothing") == 0, "ledger reset: exact id and wildcard");
        var cfg = new TierConfig(JsonNode.Parse("""{ "rejoinEvery": {"full": 1, "normal": 3, "quick": 0}, "canaryPercent": 7 }""") as JsonObject);
        Check(cfg.RejoinEvery(Tier.Full) == 1 && cfg.RejoinEvery(Tier.Normal) == 3 && cfg.RejoinEvery(Tier.Quick) == 0 && cfg.CanaryPercent == 7, "tier config: late-join check cadence per tier, canary percent");
        Check(TierSelector.Parse(null) == Tier.Normal && TierSelector.Parse("FULL") == Tier.Full && ThrowsUsage(() => TierSelector.Parse("fast")), "tier names parse (default normal), unknown refused");
    }

    private static bool ThrowsUsage(Action a) { try { a(); return false; } catch (UsageException) { return true; } }

    private static void Mechanisms() {
        var cost = new Dictionary<string, (int others, long ms, bool reg)> { ["A"] = (5, 100, true), ["B"] = (1, 900, true), ["C"] = (0, 100, true), ["D"] = (2, 100, true), ["E"] = (3, 100, true) };
        var sig = new Dictionary<string, string> { ["A"] = "Control", ["B"] = "Control", ["C"] = "Behaviour", ["D"] = "Control", ["E"] = "Attack" };
        var picked = PlanGen.PickMechanisms(["A", "B", "C", "D", "E"], sig, cost, 2);
        Check(picked.SequenceEqual(["B", "E"]), $"quick entities: one type per mechanism, biggest groups first, cheapest scene wins ({string.Join(",", picked)})");
        Check(PlanGen.PickMechanisms(["A", "B", "C"], new Dictionary<string, string>(), cost, 2).SequenceEqual(["C", "B"]), "quick entities: without registry data the types in the quietest scenes");
    }

    private static string? Git(string dir, params string[] args) {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? o.Trim() : null;
    }

    /// <summary>A real temp git repo stands in for SSMP: gen-plan --tier normal with the ledger skips passed types until a relevant file changes.</summary>
    private static void GitIntegration(string tmp) {
        var repo = Path.Combine(tmp, "ssmp");
        Directory.CreateDirectory(Path.Combine(repo, "SSMP", "Resource"));
        Directory.CreateDirectory(Path.Combine(repo, "SSMP", "Game", "Client", "Entity"));
        try {
            if (Git(repo, "init", "-q") == null) throw new IOException("git init failed");
        } catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) {
            Console.WriteLine("skip git not available (staleness integration)");
            return;
        }

        string Commit(string msg) { Git(repo, "add", "-A"); Git(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", msg); return Git(repo, "rev-parse", "--short=10", "HEAD")!; }
        File.WriteAllText(Path.Combine(repo, "SSMP", "Resource", "entity-registry.json"), """[ {"type":"Bug","components":["Rotation"]}, {"type":"Fly","components":["Rotation"]} ]""");
        File.WriteAllText(Path.Combine(repo, "SSMP", "Game", "Client", "Entity", "Entity.cs"), "// v1");
        File.WriteAllText(Path.Combine(repo, "README.md"), "v1");
        var c1 = Commit("one");
        var gs = GitChangeSource.Locate(repo);
        Check(gs != null && gs.Head == c1, "git change source: locates the repo, HEAD = " + c1);
        if (gs == null) return;

        // census with two types in two scenes
        JsonObject Ent(string n, string type) => new() { ["name"] = n, ["baseName"] = n, ["type"] = type, ["active"] = true, ["isDead"] = false, ["registered"] = true, ["path"] = n };
        JsonObject Scene(string name, long ms, params JsonObject[] e) => new() { ["scene"] = name, ["status"] = "ok", ["gate"] = "left1", ["ms"] = ms, ["entities"] = new JsonArray(e.Select(x => (JsonNode) x).ToArray()), ["items"] = new JsonArray() };
        var cf = Path.Combine(tmp, "census.json");
        File.WriteAllText(cf, new JsonObject { ["scenes"] = new JsonObject { ["A_01"] = Scene("A_01", 1000, Ent("Bug", "Bug"), Ent("Fly", "Fly")), ["A_02"] = Scene("A_02", 900, Ent("Bug", "Bug")) } }.ToJsonString());
        var ledgerPath = Path.Combine(tmp, "gl.json");
        var ledger = LedgerStore.Open(ledgerPath);
        string[] Plan(string tier, params string[] more) {
            var outp = Path.Combine(tmp, $"p-{tier}.json");
            var stdout = Console.Out;
            Console.SetOut(TextWriter.Null);
            try { PlanGen.Command(new Args(["entity-matrix", "--census", cf, "--out", outp, "--no-bringup", "--tier", tier, "--ledger", ledgerPath, "--ssmp-repo", repo, "--canary-pct", "0", ..more])); } finally { Console.SetOut(stdout); }
            var d = JsonNode.Parse(File.ReadAllText(outp))!;
            return (d["steps"] as JsonArray)!.OfType<JsonObject>().Where(s => (string?) s["flow"] == "entity-scene-check").SelectMany(s => ((string) s["vars"]!["types"]!).Split(',')).OrderBy(x => x).ToArray();
        }

        Check(Plan("normal").SequenceEqual(["Bug", "Fly"]), "gen-plan normal, empty ledger: everything never run is planned");
        var prov = new Provenance(c1, "h", "p", "t");
        foreach (var t in new[] { "Bug", "Fly" }) ledger.Record(new UnitOutcome { Id = "entity:" + t, Name = t, Pass = true, DurationMs = 3000 }, prov);
        Check(Plan("normal").Length == 0, "gen-plan normal: all passed at HEAD and nothing changed -> nothing to run");
        Check(Plan("full").SequenceEqual(["Bug", "Fly"]), "gen-plan full: everything regardless of the ledger");
        File.WriteAllText(Path.Combine(repo, "README.md"), "v2");
        Commit("docs only");
        Check(Plan("normal").Length == 0, "gen-plan normal: an unrelated change does not stale anything");
        File.WriteAllText(Path.Combine(repo, "SSMP", "Resource", "entity-registry.json"), """[ {"type":"Bug","components":["Rotation"]}, {"type":"Fly","components":["Rotation","Extra"]} ]""");
        Commit("registry: Fly");
        Check(Plan("normal").SequenceEqual(["Fly"]), "gen-plan normal: registry entry of Fly changed -> only Fly is re-run");
        File.WriteAllText(Path.Combine(repo, "SSMP", "Game", "Client", "Entity", "Entity.cs"), "// v2");
        Commit("entity core");
        Check(Plan("normal").SequenceEqual(["Bug", "Fly"]), "gen-plan normal: generic entity core changed -> every entity type is re-run");
        var head = Git(repo, "rev-parse", "--short=10", "HEAD");
        ledger.Record(new UnitOutcome { Id = "entity:Bug", Name = "Bug", Pass = true, DurationMs = 3000 }, prov with { Ssmp = head });
        ledger.Record(new UnitOutcome { Id = "entity:Fly", Name = "Fly", Pass = false, DurationMs = 3000 }, prov with { Ssmp = head });
        Check(Plan("normal").SequenceEqual(["Fly"]), "gen-plan normal: re-passed at the new HEAD skips Bug, last-failed Fly runs again");
        Check(Plan("quick", "--types", "Bug,Fly").Length >= 1, "gen-plan quick: a smoke set is planned");
    }

    private static IEnumerable<(string path, string key, string value)> Leaves(JsonNode? n, string path = "") {
        switch (n) {
            case JsonObject o:
                foreach (var (k, v) in o) foreach (var l in Leaves(v, path + "/" + k)) yield return l;
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++) foreach (var l in Leaves(arr[i], path + "/" + i)) yield return l;
                break;
            case JsonValue v:
                yield return (path, path[(path.LastIndexOf('/') + 1)..], v.ToString());
                break;
        }
    }

    private static string DataFile(string name) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "data", name));

    /// <summary>
    /// Save safety: a plan for pair B alone (pc-a-3:pc-a-4) must use slots 3/4 and port 26961 in EVERY step (slot 1 is the personal 100% save copy),
    /// never mention pair A's instances, for every plan kind, topology and bring-up mode (whole generated plans are scanned, not only the bring-up steps).
    /// </summary>
    private static void PairBSafety(string tmp) {
        var cf = Path.Combine(tmp, "pb-census.json");
        JsonObject Ent(string n, string type) => new() { ["name"] = n, ["baseName"] = n, ["type"] = type, ["active"] = true, ["isDead"] = false, ["registered"] = true, ["path"] = n };
        JsonObject Scene(string name, long ms, params JsonObject[] e) => new() { ["scene"] = name, ["status"] = "ok", ["gate"] = "left1", ["ms"] = ms, ["entities"] = new JsonArray(e.Select(x => (JsonNode) x).ToArray()), ["items"] = new JsonArray() };
        File.WriteAllText(cf, new JsonObject { ["scenes"] = new JsonObject { ["A_01"] = Scene("A_01", 1000, Ent("Bug", "Bug"), Ent("Fly", "Fly")) } }.ToJsonString());
        var sd = Path.Combine(tmp, "pb-save-data.json");
        var items = string.Join(",", Enumerable.Range(0, 7).Select(i => $"{{\"Key\":{{\"id\":\"It {i}\",\"sceneName\":\"S{i % 3}\"}},\"Value\":{{\"Sync\":true,\"Class\":\"{(i % 2 == 0 ? "world" : "personal")}\"}}}}"));
        File.WriteAllText(sd, "{\"playerData\":{\"A\":{\"Sync\":true,\"VarType\":\"System.Boolean\",\"Class\":\"world\"},\"B\":{\"Sync\":true,\"VarType\":\"System.Int32\",\"Class\":\"personal\"}},\"persistentBoolItems\":[" + items + "],\"persistentIntItems\":[],\"geoRocks\":[]}");
        var ledger = Path.Combine(tmp, "pb-ledger.json");
        var bosses = DataFile("bosses.json");
        var slotKeys = new HashSet<string> { "slot", "hostSlot", "clientSlot", "rejoinSlot", "slots" };
        var stdout = Console.Out;
        foreach (var kind in new[] { "bringup", "entity-matrix", "boss-matrix", "world-matrix" })
        foreach (var topo in new[] { "shared", "per-pair" })
        foreach (var noBring in new[] { false, true })
        foreach (var pairs in new[] { "pc-a-3:pc-a-4", "pc-a:pc-a-2", "pc-a-5:pc-a-6", "pc-a-7:pc-a-8" }) {
            if (kind == "bringup" && noBring) continue;
            var outp = Path.Combine(tmp, $"pb-{kind}-{topo}-{noBring}-{pairs.Replace(':', '_')}.json");
            var args = new List<string> { kind, "--pairs", pairs, "--topology", topo, "--out", outp, "--tier", "full", "--ledger", ledger };
            if (noBring) args.Add("--no-bringup");
            if (kind == "entity-matrix") args.AddRange(["--census", cf]);
            if (kind == "boss-matrix") args.AddRange(["--bosses", bosses, "--bosses-only", "mossmother,lastjudge"]);
            if (kind == "world-matrix") args.AddRange(["--save-data", sd]);
            if (kind == "boss-matrix" && !File.Exists(bosses)) continue;
            Console.SetOut(TextWriter.Null);
            try { PlanGen.Command(new Args(args.ToArray())); } finally { Console.SetOut(stdout); }
            var plan = JsonNode.Parse(File.ReadAllText(outp))!;
            var (slotA, port, others) = pairs switch {
                "pc-a-3:pc-a-4" => (3, "26961", new[] { "pc-a", "pc-a-2" }),
                "pc-a-5:pc-a-6" => (5, "26962", new[] { "pc-a", "pc-a-2", "pc-a-3", "pc-a-4" }),
                "pc-a-7:pc-a-8" => (7, "26963", new[] { "pc-a", "pc-a-2", "pc-a-3", "pc-a-4", "pc-a-5", "pc-a-6" }),
                _ => (1, "26960", new[] { "pc-a-3", "pc-a-4" })
            };
            var want = (slots: new[] { slotA.ToString(), (slotA + 1).ToString() }, port, foreign: others);
            var bad = new List<string>();
            var seenSlots = new HashSet<string>();
            var ports = new HashSet<string>();
            foreach (var (path, key, value) in Leaves(plan)) {
                if (value.StartsWith("${", StringComparison.Ordinal) && (slotKeys.Contains(key) || key == "port")) continue; // pool variable: checked where the pool defines it
                if (slotKeys.Contains(key) && key != "slots") { seenSlots.Add(value); if (!want.slots.Contains(value)) bad.Add($"{path}={value}"); }
                else if (key == "slots") { foreach (var v in value.Split(',')) if (!want.slots.Contains(v)) bad.Add($"{path}={value}"); }
                else if (key == "port") { ports.Add(value); if (value != want.port) bad.Add($"{path}={value}"); }
                else if (key == "admin" && noBring && topo == "shared") continue; // --no-bringup + shared: the admin of an EXISTING session is pc-a by design (AdminOf), not a slot/port
                else if (path.StartsWith("/steps", StringComparison.Ordinal) || path.StartsWith("/rebring", StringComparison.Ordinal) || path.StartsWith("/pools", StringComparison.Ordinal)) {
                    foreach (var tok in value.Split(',', StringSplitOptions.TrimEntries)) if (want.foreign.Contains(tok)) bad.Add($"{path}={value}");
                    if (path.EndsWith("/instance", StringComparison.Ordinal) && want.foreign.Contains(value)) bad.Add($"{path}={value}");
                }
            }

            var rejected = FlowVarsRejected(plan);
            Check(rejected.Count == 0, $"gen-plan {kind} --topology {topo}{(noBring ? " --no-bringup" : "")}: every var a step emits is accepted by its flow" + (rejected.Count > 0 ? " BAD: " + string.Join("; ", rejected.Take(5)) : ""));
            var hasBring = !noBring || kind is "boss-matrix";
            var vacuous = kind != "entity-matrix" && !noBring && !(seenSlots.Contains(want.slots[0]) && seenSlots.Contains(want.slots[1]) && ports.Contains(want.port));
            Check(bad.Count == 0 && !vacuous, $"gen-plan {kind} --pairs {pairs} --topology {topo}{(noBring ? " --no-bringup" : "")}: every slot is {string.Join("/", want.slots)} and every port {want.port} in the whole plan" + (bad.Count > 0 ? " BAD: " + string.Join("; ", bad.Take(5)) : vacuous ? " (nothing to check: no slots/port in the plan)" : ""));
            _ = hasBring;
        }

        foreach (var n in new[] { 5, 6, 7, 8 }) Check(PlanGen.DefaultSlot($"pc-a-{n}", 0) == n.ToString(), $"default slot of pc-a-{n} is {n}");
        var none = new Args(["bringup"]);
        Check(PlanGen.PairPort(none, "pc-a-5", 0) == 26962 && PlanGen.PairPort(none, "pc-a-7", 0) == 26963, "pair C uses port 26962, pair D 26963");
        Check(PlanGen.PairSlot(2, 0) == "5" && PlanGen.PairSlot(2, 1) == "6" && PlanGen.PairSlot(3, 0) == "7" && PlanGen.PairSlot(3, 1) == "8", "pair C slots 5/6, pair D 7/8");
        Check(PlanGen.DefaultSlot("pc-a-3", 0) == "3" && PlanGen.DefaultSlot("pc-a-4", 1) == "4" && PlanGen.DefaultSlot("pc-a", 0) == "1" && PlanGen.DefaultSlot("other", 2) == "3", "default slots follow the instance name (pc-a-3 = 3), else the position");
    }

    /// <summary>"flow: var" for every var a plan step passes that the flow it names does not use (the CLI would refuse the step).</summary>
    private static List<string> FlowVarsRejected(JsonNode? plan) {
        var found = new Dictionary<string, HashSet<string>>();
        void Walk(JsonNode? n) {
            if (n is JsonObject o) {
                if (o["flow"] is JsonValue fv && fv.TryGetValue<string>(out var flow) && o["vars"] is JsonObject vars) {
                    if (!found.TryGetValue(flow, out var set)) found[flow] = set = [];
                    foreach (var (k, _) in vars) set.Add(k);
                }
                foreach (var (_, v) in o) Walk(v);
            } else if (n is JsonArray a) foreach (var v in a) Walk(v);
        }
        Walk(plan);
        return found.SelectMany(kv => Program.UnusedFlowVars(kv.Key, kv.Value).Select(v => $"{kv.Key}: {v}")).ToList();
    }

    private static bool Flows_NoArenaIncluded(string tmp, string bosses, TextWriter stdout) {
        var o = Path.Combine(tmp, "noarena.json");
        try { Console.SetOut(TextWriter.Null); PlanGen.Command(new Args(["boss-matrix", "--out", o, "--bosses", bosses, "--bosses-only", "karmelita", "--no-bringup", "--tier", "full", "--ledger", Path.Combine(tmp, "k-ledger.json"), "--include-no-arena", "--include-slow"])); } finally { Console.SetOut(stdout); }
        return (JsonNode.Parse(File.ReadAllText(o))!["steps"] as JsonArray ?? []).OfType<JsonObject>().Any(x => ((string?) x["id"] ?? "").StartsWith("boss-karmelita-", StringComparison.Ordinal));
    }

    private static void Killers(string tmp) {
        var bosses = DataFile("bosses.json");
        if (!File.Exists(bosses)) return;
        var outp = Path.Combine(tmp, "killers.json");
        var stdout = Console.Out;
        Console.SetOut(TextWriter.Null);
        try { PlanGen.Command(new Args(["boss-matrix", "--out", outp, "--bosses", bosses, "--bosses-only", "mossmother", "--no-bringup", "--tier", "full", "--ledger", Path.Combine(tmp, "k-ledger.json"), "--killers", "host,client,nonhost,scenehost"])); } finally { Console.SetOut(stdout); }
        var defeats = (JsonNode.Parse(File.ReadAllText(outp))!["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] == "boss-defeat-shared").ToList();
        Check(defeats.Select(x => (string?) x["vars"]!["killer"]).OrderBy(x => x).SequenceEqual(["client", "host", "nonhost", "scenehost"]) && defeats.All(x => ((string) x["id"]!).Contains("-" + (string) x["vars"]!["killer"]! + "-")),
            "gen-plan boss-matrix --killers host,client,nonhost,scenehost: each killer is passed as it is (host and client are not turned into nonhost)");
        var s23Out = Path.Combine(tmp, "s23-data.json");
        try { Console.SetOut(TextWriter.Null); PlanGen.Command(new Args(["boss-matrix", "--out", s23Out, "--bosses", bosses, "--bosses-only", "karmelita,karmelita-redmemory,savagebeastfly-marrow,plasmifiedzango,trobbio", "--no-bringup", "--tier", "full", "--ledger", Path.Combine(tmp, "k-ledger.json"), "--include-slow"])); } finally { Console.SetOut(stdout); }
        var s23 = JsonNode.Parse(File.ReadAllText(s23Out))!;
        var unp = (s23["unplanned"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        Check(new[] { "karmelita", "karmelita-redmemory" }.All(i => unp.Any(u => (string?) u["id"] == i && ((string?) u["reason"] ?? "").Contains("karmelita-memory") && ((string?) u["reason"] ?? "").Contains("never counted as passed"))), "boss data: karmelita and karmelita-redmemory (no arena in Ant_Queen) are unplanned with the alias caveat, never planned as a pass");
        var steps = (s23["steps"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        JsonObject? Step(string id, string kind) => steps.FirstOrDefault(x => (string?) x["id"] == $"boss-{id}-nonhost-{kind}");
        Check((string?) Step("savagebeastfly-marrow", "start")?["vars"]?["quests"] == "Beastfly Hunt" && (string?) Step("savagebeastfly-marrow", "restore")?["vars"]?["quests"] == "Beastfly Hunt" && (string?) Step("savagebeastfly-marrow", "start")?["vars"]?["bossName"] == "Bone Flyer Giant", "boss data: the marrow arena start snapshots and the restore puts back the 'Beastfly Hunt' quest entry (entity Bone Flyer Giant)");
        Check((string?) Step("plasmifiedzango", "start")?["vars"]?["world"] == "blackthread", "boss data: plasmifiedzango starts in the black-thread world");
        Check((string?) Step("trobbio", "start")?["vars"]?["reqFalse1"] == "defeatedTrobbio" && (string?) Step("trobbio", "start")?["vars"]?["reqFalse2"] == "defeatedTormentedTrobbio", "boss data: trobbio resets both defeated flags before the load (required flags)");
        Check(Flows_NoArenaIncluded(tmp, bosses, stdout), "boss data: --include-no-arena plans the no-arena entries anyway");
        var allOut = Path.Combine(tmp, "killers-all.json");
        try { Console.SetOut(TextWriter.Null); PlanGen.Command(new Args(["boss-matrix", "--out", allOut, "--bosses", bosses, "--no-bringup", "--tier", "full", "--ledger", Path.Combine(tmp, "k-ledger.json"), "--killers", "host,client,nonhost,scenehost"])); } finally { Console.SetOut(stdout); }
        var rej = FlowVarsRejected(JsonNode.Parse(File.ReadAllText(allOut)));
        Check(rej.Count == 0, "gen-plan boss-matrix (all bosses, all killers): every var of every step is accepted by its flow" + (rej.Count > 0 ? " BAD: " + string.Join("; ", rej.Take(5)) : ""));
        var refused = false;
        try { Console.SetOut(TextWriter.Null); PlanGen.Command(new Args(["boss-matrix", "--out", outp, "--bosses", bosses, "--no-bringup", "--killers", "hots"])); } catch (UsageException) { refused = true; } finally { Console.SetOut(stdout); }
        Check(refused, "gen-plan boss-matrix: an unknown killer name is refused");
    }

    /// <summary>The ledger records the SSMP build the instances run (never the repo HEAD); fix-provenance corrects stored entries.</summary>
    private static void SsmpBuildProvenance(string tmp) {
        Check(SsmpBuild.CommitOf("0.3.2.0+b0a4f80") == "b0a4f80" && SsmpBuild.CommitOf("0.3.2.0+b0a4f80-dirty") == "b0a4f80-dirty" && SsmpBuild.CommitOf("0.3.2.0") == null && SsmpBuild.CommitOf(null) == null && SsmpBuild.CommitOf("0.3.2.0+") == null, "ssmp build: commit parsed from AssemblyInformationalVersion (dirty kept, none -> null)");
        Check(SsmpBuild.CommitOfKit("ssmp-test-kit-4809358-abc1234") == "4809358" && SsmpBuild.CommitOfKit("ssmp-test-kit-4809358-abc1234.zip") == "4809358" && SsmpBuild.CommitOfKit("ssmp-test-kit-latest.zip") == null && SsmpBuild.CommitOfKit(null) == null, "ssmp build: fallback commit from the deployed kit name");
        var (v1, w1) = SsmpBuild.Combine(new Dictionary<string, string?> { ["a"] = "4809358", ["b"] = "4809358" });
        var (v2, w2) = SsmpBuild.Combine(new Dictionary<string, string?> { ["a"] = null, ["b"] = null });
        var (v3, w3) = SsmpBuild.Combine(new Dictionary<string, string?> { ["a"] = "4809358", ["b"] = "f26ccd4" });
        var (v4, w4) = SsmpBuild.Combine(new Dictionary<string, string?> { ["a"] = "4809358", ["b"] = null });
        Check(v1 == "4809358" && w1 == null && v2 == "unknown" && w2 != null && v3 == "mixed:4809358,f26ccd4" && w3 != null && v4.StartsWith("mixed:") && w4 != null, "ssmp build: same commit on all instances / unknown / different builds (mixed + warning)");
        var areas = CodeAreas.Parse(new JsonObject { ["kinds"] = new JsonObject { ["entity"] = new JsonObject { ["globs"] = new JsonArray("SSMP/Game/**") } } });
        var src = new FakeSource("h", new Dictionary<string, List<string>?> { ["unknown"] = [], ["mixed:a,b"] = [], ["abc1234-dirty"] = [], ["abc1234"] = [] });
        Check(areas.Check("entity:X", "unknown", src).Stale && areas.Check("entity:X", "mixed:a,b", src).Stale && areas.Check("entity:X", "abc1234-dirty", src).Stale && !areas.Check("entity:X", "abc1234", src).Stale, "ssmp build: unknown / mixed / dirty passes are stale, a clean commit without relevant changes is not");

        var lp = Path.Combine(tmp, "fix.json");
        var store = LedgerStore.Open(lp);
        var t0 = new DateTime(2026, 12, 21, 1, 0, 0, DateTimeKind.Utc);
        UnitOutcome O(string id) => new() { Id = id, Name = id, Pass = true, DurationMs = 1, Evidence = "ok", Checks = new JsonArray() };
        store.Record(O("entity:Old"), new Provenance("f26ccd4d23", "h", "p", "s21"), t0.AddHours(-10));
        store.Record(O("entity:In"), new Provenance("f26ccd4d23", "h", "p", "s22"), t0.AddHours(1));
        store.Record(O("entity:In2"), new Provenance("aaaaaaa", "h", "p", "s22"), t0.AddHours(1));
        store.Record(O("entity:Late"), new Provenance("f26ccd4d23", "h", "p", "s23"), t0.AddHours(30));
        var before = File.ReadAllText(lp);
        var dry = store.FixProvenance(t0, t0.AddHours(5), "f26ccd4", "4809358", true);
        Check(dry.Entries == 1 && File.ReadAllText(lp) == before && !Directory.GetFiles(tmp, "fix.json.bak-*").Any(), "ledger fix-provenance --dry-run: counts, changes nothing");
        var real = store.FixProvenance(t0, t0.AddHours(5), "f26ccd4", "4809358", false);
        var after = LedgerStore.Open(lp);
        Check(real.Entries == 1 && real.Backup != null && File.ReadAllText(real.Backup) == before
            && (string?) after.Get("entity:In")!["ssmp"] == "4809358" && (string?) after.Get("entity:In")!["lastPass"]!["ssmp"] == "4809358" && (string?) after.Get("entity:In")!["history"]![0]!["ssmp"] == "4809358"
            && (string?) after.Get("entity:Old")!["ssmp"] == "f26ccd4d23" && (string?) after.Get("entity:Late")!["ssmp"] == "f26ccd4d23" && (string?) after.Get("entity:In2")!["ssmp"] == "aaaaaaa"
            && !Directory.GetFiles(tmp, "fix.json.*.tmp").Any(), "ledger fix-provenance: only entries in the window with the old commit change (unit, lastPass, history); backup holds the original; no temp file left");
    }

    private sealed class DyingBackend : HarnessCli.Client.IHarnessBackend {
        public readonly List<double> Hits = new();
        public Func<double, (string state, bool dying, bool inv, bool dead)> Boss = _ => ("Idle", true, false, false);
        private readonly DateTime _t0 = DateTime.UtcNow;
        public string Description => "dying";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var t = (DateTime.UtcNow - _t0).TotalMilliseconds;
            if (command == "entities/damage") { lock (Hits) Hits.Add(t); return Task.FromResult(new JsonObject { ["ok"] = true }); }
            var b = Boss(t);
            var ents = new JsonArray();
            if (!b.dead) ents.Add(new JsonObject { ["isDead"] = false, ["active"] = true, ["initHp"] = 100, ["controlState"] = b.state, ["dying"] = b.dying, ["invincible"] = b.inv });
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = new JsonObject { ["entities"] = ents } });
        }
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => throw new NotSupportedException();
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Dying phase: no hits during the wait, spaced single hits, none while invincible or while the Control state changes; boss data (widow, voltvyrm, groal, lostlace, forebrothers).</summary>
    private static void DyingPhaseAndBossData(string tmp) {
        var L = (bool dying, bool inv) => new DyingPhase.Look(false, dying, inv, "S");
        Check(DyingPhase.Decide(L(true, false), "S", false, 5000, null, 0, 3, 20000, 10000) == "wait", "dying phase: no hit during the wait without hitting");
        Check(DyingPhase.Decide(L(true, false), "S", false, 21000, null, 0, 3, 20000, 10000) == "hit", "dying phase: after the wait a single hit");
        Check(DyingPhase.Decide(L(true, false), "S", false, 25000, 4000, 1, 3, 20000, 10000) == "wait" && DyingPhase.Decide(L(true, false), "S", false, 31000, 10500, 1, 3, 20000, 10000) == "hit", "dying phase: hits at least gapMs apart");
        Check(DyingPhase.Decide(L(true, true), "S", false, 21000, null, 0, 3, 20000, 10000) == "skip-invincible", "dying phase: never while invincible");
        Check(DyingPhase.Decide(new DyingPhase.Look(false, true, false, "B"), "A", false, 21000, null, 0, 3, 20000, 10000) == "skip-changed", "dying phase: not when the Control state changed since the last look");
        Check(DyingPhase.Decide(new DyingPhase.Look(true, false, false, null), "A", false, 100, null, 0, 3, 20000, 10000) == "done" && DyingPhase.Decide(L(true, false), "S", false, 20000 + 4 * 10000, 5000, 3, 3, 20000, 10000) == "end", "dying phase: stops when dead/defeat state, ends after the last gap");
        var ends = new HashSet<string>(StringComparer.Ordinal);
        // run: boss dying in 'Death Hit' the whole time, invincible between 0.55 and 0.9 s of the hit window
        var be = new DyingBackend { Boss = t => ("Death Hit", true, t is > 650 and < 1000, false) };
        var lines = new List<string>();
        var r = DyingPhase.Run(be, "a", "a", "Boss", 5, 400, 500, 2, ends, lines.Add, CancellationToken.None).GetAwaiter().GetResult();
        var hs = be.Hits.ToList();
        Check(hs.Count >= 1 && hs.Count <= 2 && hs.All(h => h >= 380) && hs.Zip(hs.Skip(1), (x, y) => y - x).All(g => g >= 480) && hs.All(h => !(h > 650 && h < 1000)) && lines.Any(l => l.StartsWith("control state: Death Hit")) && (string?) r["outcome"] == "end",
            $"dying phase run: waits without hitting, spaced hits outside invincibility, control sequence logged ({string.Join(",", hs.Select(h => (int) h))} ms)");
        var be2 = new DyingBackend { Boss = t => t < 300 ? ("Death Hit", true, false, false) : ("Done", true, false, true) };
        var r2 = DyingPhase.Run(be2, "a", "a", "Boss", 5, 2000, 500, 2, ends, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check(be2.Hits.Count == 0 && (string?) r2["outcome"] == "done", "dying phase run: a boss that dies during the wait is never hit again");

        var bosses = DataFile("bosses.json");
        if (!File.Exists(bosses)) return;
        var outp = Path.Combine(tmp, "bossdata.json");
        var stdout = Console.Out;
        Console.SetOut(TextWriter.Null);
        try { PlanGen.Command(new Args(["boss-matrix", "--out", outp, "--bosses", bosses, "--bosses-only", "widow,voltvyrm,groal,lostlace,forebrothers,grandmothersilk", "--include-guesses", "--include-slow", "--no-bringup", "--tier", "full", "--ledger", Path.Combine(tmp, "bd-ledger.json")])); } finally { Console.SetOut(stdout); }
        var defeats = (JsonNode.Parse(File.ReadAllText(outp))!["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] == "boss-defeat-shared").ToDictionary(x => ((string) x["id"]!).Split((char) 45)[1]);
        JsonObject? V(string id) => defeats.GetValueOrDefault(id)?["vars"] as JsonObject;
        Check(V("widow")?["hpZeroOnOther"]?.ToString() == "true", "boss data: widow counts hp<=0 on the other player (hpZeroOnOther)");
        Check(V("voltvyrm")?["deathEvents"]?.ToString() == "false" && V("voltvyrm")?["defeatState"]?.ToString() == "Open Arena" && V("groal")?["deathEvents"]?.ToString() == "true" && V("groal")?["defeatState"]?.ToString() == "End Battle", "boss data: voltvyrm skips only the boss_death_follow events and keeps its end state; groal keeps the event checks and ends in 'End Battle'");
        Check(new[] { "groal", "lostlace", "forebrothers" }.All(id => V(id)?["damagePct"]?.ToString() == "5") && V("forebrothers")?["partnerName"]?.ToString() == "Dock Guard Thrower" && V("forebrothers")?["bossName"]?.ToString() == "Dock Guard Slasher" && V("groal")?["partnerName"] == null, "boss data: groal, lostlace, forebrothers hit for 5% of max hp; forebrothers kills the Slasher first, then its partner the Thrower (s29)");
    }
}
