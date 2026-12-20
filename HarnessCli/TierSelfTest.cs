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
        try {
            SetCover();
            Globs();
            Staleness();
            Selection(tmp);
            Mechanisms();
            GitIntegration(tmp);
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
}
