using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness selftest`: checks of the Unity-free logic shared with the plugin (no game needed).</summary>
public static class SelfTest {
    private static int _failures;

    private static void PlanSchedulingTests() {
        var steps = new List<System.Text.Json.Nodes.JsonObject> {
            (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse("{\"exclusive\":[\"scene:A\",\"boss:x\"],\"units\":[\"pc-a-3\"]}")! };
        var keys = HarnessCli.Flows.Session.ExclusiveKeys(steps);
        Check(keys.Overlaps(new HashSet<string>(["SCENE:A"], StringComparer.OrdinalIgnoreCase)) && !keys.Overlaps(["scene:B"]), "scheduling: exclusive keys overlap per scene, case-insensitive");
        Check(HarnessCli.Flows.Session.UnitAllowed(steps, "B", "pc-a-3") && !HarnessCli.Flows.Session.UnitAllowed(steps, "A", "pc-a"), "scheduling: units restriction matches pair name or host instance");
        Check(HarnessCli.Flows.PlanGen.AdminOf(new Args(["--no-bringup", "--pairs", "pc-a-3:pc-a-4"]), ["pc-a-3", "pc-a-4"]) == "pc-a", "gen-plan: shared topology admin = the server host, not the first pair's host");
        Check(HarnessCli.Flows.PlanGen.AdminOf(new Args(["--topology", "per-pair"]), ["pc-a", "pc-a-2"]) == "${hostInstance}", "gen-plan: per-pair topology admin = each pair's own host");
    }

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        // The tests never read or write the real reports (save alert, baselines)
        var reports = Path.Combine(Path.GetTempPath(), "harness-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", reports);
        // SELFTEST_ONLY=companion runs just the companion tests (fast iteration)
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "companion") return CompanionSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "worlds") return WorldsSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "visual") return VisualSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "sound") return SoundSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "roomdiff") return RoomDiffSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "flagmap") return FlagMapSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "fight") return FightSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "baseline") return BaselineSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "memory") return MemoryLoopSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "sweep") return WorldSweepSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "slots") return SlotLockSelfTest.Run();
        if (Environment.GetEnvironmentVariable("SELFTEST_ONLY") == "playtest") return PlayTestSelfTest.Run();
        RowLabels();
        Simplify();
        Grid();
        Goto();
        AssertionOps();
        Climb();
        Limiter();
        CalcExpr();
        EventTail();
        Ruler();
        SaveCompare();
        ReflectDenylist();
        SaveGuardPolicyTests();
        EngageTests();
        KillJudgeTests();
        LateJoinTests();
        LiveCopyTests();
        NotTestableTests();
        TimeStallTests();
        EventTallyTests();
        FailOnEventTests();
        NotSyncedTests();
        TypeBucketTests();
        OverrideDirs();
        OverlayLabels();
        PlanSchedulingTests();
        _failures += ValidationSelfTest.Run();
        _failures += SessionRestoreSelfTest.Run();
        _failures += TierSelfTest.Run();
        _failures += LauncherSelfTest.Run();
        _failures += PlayTestSelfTest.Run();
        _failures += PluginLogicSelfTest.Run();
        _failures += SaveSnapshotSelfTest.Run();
        _failures += OriginalsSelfTest.Run();
        _failures += EngageSelfTest.Run();
        _failures += ArenaSelfTest.Run();
        _failures += ArenaSyncSelfTest.Run();
        _failures += DefeatSelfTest.Run();
        _failures += CompanionSelfTest.Run();
        _failures += ManualSessionSelfTest.Run();
        _failures += WatchSelfTest.Run();
        _failures += VisualSelfTest.Run();
        _failures += SoundSelfTest.Run();
        _failures += RoomDiffSelfTest.Run();
        _failures += FlagMapSelfTest.Run();
        _failures += FightSelfTest.Run();
        _failures += BaselineSelfTest.Run();
        _failures += MemoryLoopSelfTest.Run();
        _failures += WorldSweepSelfTest.Run();
        _failures += SingleInstanceSelfTest.Run();
        _failures += SaveStopSelfTest.Run();
        _failures += SlotLockSelfTest.Run();
        _failures += WorldsSelfTest.Run();
        _failures += ClipSelfTest.Run();
        Console.WriteLine(_failures == 0 ? "all selftests passed" : $"{_failures} selftest(s) failed");
        return _failures == 0 ? 0 : 1;
    }

    private sealed class FakeBackend : HarnessCli.Client.IHarnessBackend {
        public readonly List<(string inst, string cmd, string args)> Calls = new();
        public string Description => "fake";
        public Task<System.Text.Json.Nodes.JsonArray> Instances() => Task.FromResult(new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["instance"] = "a" }, new System.Text.Json.Nodes.JsonObject { ["instance"] = "b" }));
        public Task<System.Text.Json.Nodes.JsonObject> Call(string instance, string command, System.Text.Json.Nodes.JsonObject? args, int timeoutMs) {
            lock (Calls) Calls.Add((instance, command, args?.ToJsonString() ?? ""));
            return Task.FromResult(new System.Text.Json.Nodes.JsonObject { ["ok"] = true });
        }
        public Task<System.Text.Json.Nodes.JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => throw new NotSupportedException();
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<System.Text.Json.Nodes.JsonObject> SsmpServer(string action, System.Text.Json.Nodes.JsonObject? args) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void OverlayLabels() {
        var fb = new FakeBackend();
        HarnessCli.Flows.OverlayLabel.Set(fb, ["a"], new System.Text.Json.Nodes.JsonObject { ["phase"] = "one" });
        HarnessCli.Flows.OverlayLabel.Set(fb, ["a"], new System.Text.Json.Nodes.JsonObject { ["phase"] = "two" });
        HarnessCli.Flows.OverlayLabel.Set(fb, null, new System.Text.Json.Nodes.JsonObject { ["title"] = "T" });
        HarnessCli.Flows.OverlayLabel.Flush(2000).GetAwaiter().GetResult();
        Thread.Sleep(200);
        HarnessCli.Flows.OverlayLabel.Flush(2000).GetAwaiter().GetResult();
        List<(string inst, string cmd, string args)> calls;
        lock (fb.Calls) calls = fb.Calls.ToList();
        var a = calls.Where(c => c.inst == "a").Select(c => c.args).ToList();
        Check(calls.All(c => c.cmd == "ui/label"), "overlay: only ui/label calls");
        Check(a.Count >= 2 && a[0].Contains("one") && a[1].Contains("two"), "overlay: updates per instance arrive in order");
        Check(calls.Any(c => c.inst == "b" && c.args.Contains("\"T\"")), "overlay: null instances = all connected");
        Check(HarnessCli.Flows.OverlayLabel.Eta(125.4) == "125" && HarnessCli.Flows.OverlayLabel.Eta(-3) == "0", "overlay: eta seconds formatting");
    }

    private static void NotSyncedTests() {
        Check(HarnessCli.Flows.NotSynced.Reason("?Black_Thread_Core") != null && HarnessCli.Flows.NotSynced.Reason("?Black_Thread_Core_Citadel") != null
              && HarnessCli.Flows.NotSynced.Reason("?MossBone Cocoon") != null && HarnessCli.Flows.NotSynced.Reason("?Music Box Bell 3") != null, "entity matrix: types SSMP deliberately does not sync are excluded with a reason");
        Check(HarnessCli.Flows.NotSynced.Reason("Mossgrub") == null && HarnessCli.Flows.NotSynced.Reason("?Weird") == null, "entity matrix: other types stay in");
    }

    private static void TypeBucketTests() {
        System.Text.Json.Nodes.JsonObject J(string json) => (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var census = J("""
        {"types":[{"type":"Aknid"},{"type":"Wisp"},{"type":"Craggler"},{"type":"?Bay Hulk"},{"type":"?Music Box Bell"},{"type":"?Prop"},{"type":"Ghost"},{"type":"Moorwing"}],
         "scenes":{
          "S1":{"status":"ok","ms":100,"gate":"left1","entities":[
            {"name":"Aknid","baseName":"Aknid","path":"Aknid","type":"Aknid","registered":true,"active":true,"isDead":false,"hp":10},
            {"name":"Wisp","baseName":"Wisp","path":"Wisp Farmers/Wisp","type":"Wisp","registered":true,"active":false,"isDead":false,"hp":90,"fsms":["Control"]},
            {"name":"Roof Crab(Clone)","baseName":"Roof Crab","path":"Roof Crab(Clone)","type":"Craggler","registered":true,"active":false,"isDead":false,"hp":200},
            {"name":"Bay Hulk","baseName":"Bay Hulk","path":"Battle Scene/Wave 3/Bay Hulk","type":"?Bay Hulk","registered":false,"active":false,"isDead":false,"hp":170,"components":["EnemyHitEffectsRegular"]},
            {"name":"Music Box Bell","baseName":"Music Box Bell","path":"Bells/Music Box Bell","type":"?Music Box Bell","registered":false,"active":false,"isDead":false,"hp":0},
            {"name":"Prop","baseName":"Prop","path":"Prop","type":"?Prop","registered":false,"active":false,"isDead":false,"hp":0},
            {"name":"Moorwing","baseName":"Moorwing","path":"Boss/Moorwing","type":"Moorwing","registered":true,"active":false,"isDead":false,"hp":300}]}}}
        """);
        var bosses = J("""{"bosses":[{"id":"moorwing","name":"Moorwing","entityType":"Moorwing"}]}""");
        var ns = J("""{"types":{"?Music Box Bell*":"puzzle"}}""");
        var cs = HarnessCli.Flows.TypeBuckets.Classify(census, bosses, ns).ToDictionary(c => c.Type);
        Check(cs.Count == 8 && cs.Values.All(c => c.BucketName.Length > 0 && c.Reason.Length > 0), "buckets: every census type gets exactly one bucket with a reason");
        Check(cs["Aknid"].BucketName == "planned", "buckets: active type is planned");
        Check(cs["Wisp"].BucketName == "activation-needed" && cs["Wisp"].Activation != null && ((System.Text.Json.Nodes.JsonArray) cs["Wisp"].Activation!["steps"]!).Count >= 3, "buckets: inactive registered type gets an activation recipe (ancestors set active)");
        Check(cs["Craggler"].BucketName == "unknown" && cs["Craggler"].Reason.Contains("pooled"), "buckets: pooled-only type is unknown with evidence");
        Check(cs["?Bay Hulk"].BucketName == "unknown" && cs["?Bay Hulk"].SsmpNotRegistered, "buckets: unregistered real enemy = SSMP: not registered");
        Check(cs["?Music Box Bell"].BucketName == "not-synced" && cs["?Prop"].BucketName == "unknown" && !cs["?Prop"].SsmpNotRegistered, "buckets: not-synced pattern; unregistered prop-like object stays unknown but is not listed as an enemy");
        Check(cs["Moorwing"].BucketName == "boss-matrix" && cs["Moorwing"].Bosses.SequenceEqual(["moorwing"]), "buckets: boss type maps to its boss id");
        Check(cs["Ghost"].BucketName == "unknown", "buckets: a census type without entity detail is unknown, not dropped");
        var cover = HarnessCli.Flows.CoverageReport.Combine([J("""{"pass":true,"ssmp":"a","at":"2026-01-01","checks":{"x":{"pass":true,"skipped":false}}}"""), J("""{"pass":false,"ssmp":"b","at":"2026-01-02"}""")]);
        Check(cover.Status == "fail" && cover.Ssmp == "b", "coverage: any failing unit fails the group, newest version shown");
        Check(HarnessCli.Flows.CoverageReport.OfUnit(J("""{"pass":true,"checks":{"registered":{"pass":true,"skipped":true}}}""")).Status == "skip" && HarnessCli.Flows.CoverageReport.OfUnit(null).Status == "never-run", "coverage: all-skipped = skip, no unit = never-run");
    }

    private static void LateJoinTests() {
        var c = HarnessCli.Flows.SaveClasses.Load(null, null);
        Check(HarnessCli.Flows.WorldFlagBatch.LateExpectation("items", "S|x", true, false, c).expected == false, "late join: item bool live value = host world (OR merge applies on save only)");
        Check(HarnessCli.Flows.WorldFlagBatch.SavedMergeExpectation("or", true, false) == true, "saved merge: or = saved || server");
        Check(!HarnessCli.Flows.WorldFlagBatch.KeepsOwn("personal", "skullKingWillInvade") && !HarnessCli.Flows.WorldFlagBatch.KeepsOwn("personal", "enemyGroupAnt04") &&
              HarnessCli.Flows.WorldFlagBatch.KeepsOwn("personal", "BelltownHouseState"), "host rolls: clients are expected to hold the host's value, other personal keys their own");
        Check(HarnessCli.Flows.WorldFlagBatch.NextMember(0d, new[] { 0d, 2d, 5d }) as double? == 2 && HarnessCli.Flows.WorldFlagBatch.NextMember(5d, new[] { 0d, 2d, 5d }) as double? == 0 &&
              HarnessCli.Flows.WorldFlagBatch.NextMember(0d, new[] { 0d }) == null, "enum keys: changed to another member, never to a number that is none");
        Check(HarnessCli.Flows.WorldFlagBatch.NoSaveVerdict("world", "gotPastDockSpearThrower") != null && HarnessCli.Flows.WorldFlagBatch.NoSaveVerdict("personal", "skullKingWillInvade") != null &&
              HarnessCli.Flows.WorldFlagBatch.NoSaveVerdict("world", "defeatedMossMother") == null && HarnessCli.Flows.WorldFlagBatch.NoSaveVerdict("items", "gotPastDockSpearThrower") == null,
            "save merge: no verdict for what TimePasses changes at the quit");
        {
            object? E(string mode, string? m, bool adopt, object? own, object? srv, object? live) => HarnessCli.Flows.WorldFlagBatch.SavedExpectation(mode, m, adopt, own, srv, live);
            Check(Equals(E("world", "or", false, true, false, null), true) && Equals(E("world", "or", false, false, true, null), true) && Equals(E("world", "or", false, false, false, null), false), "save merge: or = own || server");
            Check(Equals(E("world", "or", false, null, true, null), true), "save merge: missing own counts as false");
            Check(Equals(E("world", "max", false, 3.0, 5.0, null), 5.0) && Equals(E("world", "max", false, 7.0, 5.0, null), 7.0), "save merge: max");
            Check(Equals(E("world", "session", false, true, false, null), false), "save merge: session = session value");
            Check(Equals(E("world", "bundle", false, true, false, null), true) && Equals(E("world", "bundle", false, false, true, null), false) && Equals(E("world", "bundle", true, false, true, null), true), "save merge: bundle = own unless adopted (then own || server)");
            Check(Equals(E("personal", null, false, true, false, false), false) && Equals(E("pitems", null, false, true, false, true), true), "save merge: personal = live");
            Check(Equals(E("items", null, false, false, true, null), true) && Equals(E("items", null, false, 2.0, 1.0, null), 2.0), "save merge: scene items bool or / int max");
            Check(E("world", "setonce", false, true, false, null) == null && E("world", null, false, true, false, null) == null, "save merge: unknown rule = no expectation");
        }
        Check(HarnessCli.Flows.WorldFlagBatch.LateExpectation("personal", "k", true, false, c).expected == true, "late join: personal keeps its own value");
        Check(HarnessCli.Flows.WorldFlagBatch.LateExpectation("world", "unknownFlag", true, false, null).expected == false, "late join: unknown merge = host value");
        if (c.Loaded) {
            var orKey = c.PlayerData.Values.First(f => f.Merge == "or" && f.Type == "bool").Name;
            Check(HarnessCli.Flows.WorldFlagBatch.LateExpectation("world", orKey, true, false, c).expected == false && HarnessCli.Flows.WorldFlagBatch.LateExpectation("world", orKey, false, true, c).expected == true, "late join: OR flag live value = host world (merge on save only)");
            var sKey = c.PlayerData.Values.First(f => f.Merge == "session" && f.Type == "bool").Name;
            Check(HarnessCli.Flows.WorldFlagBatch.LateExpectation("world", sKey, true, false, c).expected == false, "late join: session flag expects the server value");
        }
    }

    /// <summary>Data of the s23 flow-boss-hp-sync report (Last Judge, 052258-826): on the client the deactivated original (hp 1260, isDead) is listed BEFORE the live clone (hp 1259), both ssmpId 53108.</summary>
    private const string LastJudgeClient = """
        {"result":{"entities":[
          {"instanceId":1424784,"name":"Last Judge","path":"Boss Scene/Last Judge","active":false,"hp":1260,"initHp":1260,"isDead":true,"ssmpId":53108,"ssmpRole":"host","ssmpRoot":true},
          {"instanceId":-648898,"name":"Last Judge(Clone)","path":"Last Judge(Clone)","active":true,"hp":1259,"initHp":1260,"isDead":false,"ssmpId":53108,"ssmpRole":"client","ssmpRoot":true}],"isSceneHost":false}}
        """;

    private sealed class EventsBackend(params string[] events) : HarnessCli.Client.IHarnessBackend {
        public string Description => "events";
        public Task<System.Text.Json.Nodes.JsonArray> Instances() => Task.FromResult(new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["instance"] = "pc-a-4" }));
        public Task<System.Text.Json.Nodes.JsonObject> Call(string instance, string command, System.Text.Json.Nodes.JsonObject? args, int timeoutMs) => Task.FromResult(new System.Text.Json.Nodes.JsonObject { ["ok"] = true });
        public Task<System.Text.Json.Nodes.JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) {
            var arr = new System.Text.Json.Nodes.JsonArray();
            long seq = 0;
            foreach (var e in events) { var o = (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse(e)!; o["seq"] = ++seq; if (seq > since) arr.Add(o); }
            return Task.FromResult(new System.Text.Json.Nodes.JsonObject { ["events"] = arr, ["lastSeq"] = seq });
        }
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<System.Text.Json.Nodes.JsonObject> SsmpServer(string action, System.Text.Json.Nodes.JsonObject? args) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The corpse-mode verdict: the client logs boss_death_client_result (isDead, didFire, corpse null) instead of boss_death_follow_applied; the wait ends at once with its own verdict.</summary>
    private static void FailOnEventTests() {
        const string noCorpse = """{"kind":"ssmp-test","name":"boss_death_client_result","data":{"object":"Last Judge(Clone)","follow":"corpse","isDead":true,"didFire":true,"corpse":null}}""";
        const string applied = """{"kind":"ssmp-test","name":"boss_death_follow_applied","data":{"mode":"corpse","corpse":"Corpse Last Judge(Clone)"}}""";
        const string other = """{"kind":"ssmp-test","name":"boss_death_client_result","data":{"object":"Zap Core Enemy(Clone)","follow":"corpse","isDead":true,"didFire":true,"corpse":null}}""";
        (string status, string message, string? verdict, long ms) Run(params string[] events) {
            var scenario = (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse("""
                {"name":"t","instances":{"c":"pc-a-4"},"steps":[{"do":"waitEvent","on":"c","name":"applied","match":{"kind":"ssmp-test","name":"boss_death_follow_applied"},"timeoutMs":6000,
                  "failOn":{"match":{"kind":"ssmp-test","name":"boss_death_client_result"},"where":[{"path":"data.follow","op":"eq","value":"corpse"},{"path":"data.isDead","op":"eq","value":true},{"path":"data.didFire","op":"eq","value":true},{"path":"data.corpse","op":"notExists"},{"path":"data.object","op":"contains","value":"Last Judge"}],
                  "reason":"died, no corpse on the client","verdict":"died-no-corpse-on-client"}}]}
                """)!;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rep = new HarnessCli.Scenario.ScenarioRunner(new EventsBackend(events), scenario, "t.json", new HarnessCli.Scenario.RunOptions { Quiet = true, NoScreenshots = true }, TextWriter.Null).Run().GetAwaiter().GetResult();
            var st = (System.Text.Json.Nodes.JsonObject) rep["steps"]!.AsArray()[0]!;
            return ((string?) st["status"] ?? "", (string?) st["message"] ?? "", (string?) st["detail"]?["verdict"], sw.ElapsedMilliseconds);
        }

        var r1 = Run(noCorpse);
        Check(r1.status == "failed" && r1.message.StartsWith("died, no corpse on the client") && r1.verdict == "died-no-corpse-on-client" && r1.ms < 3000, $"corpse mode: client result with isDead, didFire and no corpse ends the wait early as 'died, no corpse on the client' ({r1.ms} ms, {r1.status})");
        var r2 = Run(applied);
        Check(r2.status == "passed", "corpse mode: boss_death_follow_applied still passes");
        var r3 = Run(noCorpse, applied);
        Check(r3.status == "failed" && r3.verdict == "died-no-corpse-on-client", "corpse mode: a no-corpse result before the applied event is still the failure (never a silent pass)");
        var r4 = Run(other);
        Check(r4.status == "failed" && r4.verdict == null && r4.ms >= 5000, "corpse mode: another object's client result does not end the wait");
    }

    /// <summary>An entity that is inactive on the scene host at arrival (encounter beaten) is "not testable in this world state": its own verdict, never a pass, never a failure or regression, with the gating flag where bosses.json knows it.</summary>
    /// <summary>Session 23 (Dock_09 -> Shellwood_18 stuck in EXITING_LEVEL, waitForFade true, timeScale 3.125e-7): a stalled clock is recognised, pause / cheat menu / normal speed are not.</summary>
    /// <summary>The event tally survives ring eviction, groups errors by normalised text, stays bounded and diffs per session.</summary>
    private static void EventTallyTests() {
        var store = new HarnessCli.Daemon.EventStore(1000);
        System.Text.Json.Nodes.JsonObject Ev(string name, string? level = null, string? msg = null) {
            var o = new System.Text.Json.Nodes.JsonObject { ["kind"] = name == "log" ? "log" : "ssmp-test", ["name"] = name == "log" ? null : name };
            if (level != null) o["level"] = level;
            if (msg != null) o["message"] = msg;
            return o;
        }

        for (var i = 0; i < 5; i++) store.Add("pc-a", Ev("net_stats"));
        var before = store.Tally.Snapshot();
        for (var i = 0; i < 3000; i++) store.Add("pc-a", Ev("net_stats"));
        store.Add("pc-a", Ev("boss_defeat_shared"));
        store.Add("pc-a", Ev("log", "Error", "NullReferenceException at Foo id 4711 after 12.5 s\n  at Bar"));
        store.Add("pc-a", Ev("log", "Error", "NullReferenceException at Foo id 9 after 3 s"));
        store.Add("pc-a", Ev("log", "Info", "an Exception word in an info log"));
        store.Add("pc-a-2", Ev("net_stats"));
        var after = store.Tally.Snapshot();
        Check(store.Query(-1, 5000).Count == 1000 && store.LastSeq == 3010, "event tally: the ring buffer dropped old lines (1000 kept of 3010)");
        var d = HarnessCli.Daemon.EventTally.Diff(before, after);
        Check((long?) d["pc-a"]?["byName"]?["net_stats"] == 3000 && (long?) d["pc-a"]?["byName"]?["boss_defeat_shared"] == 1, "event tally: per-session counts by event name include the lines the ring already dropped");
        var errs = d["pc-a"]?["errors"] as System.Text.Json.Nodes.JsonObject;
        Check(errs?.Count == 2 && errs.All(kv => (long?) kv.Value == 1 || (long?) kv.Value == 2) && errs.Sum(kv => (long?) kv.Value ?? 0) == 3, "event tally: error texts are grouped with numbers normalised (2 same + 1 Exception word in a log)");
        Check((long?) d["pc-a-2"]?["total"] == 1 && d["nobody"] == null, "event tally: per source counts, sources without new events are dropped");
        var t2 = new HarnessCli.Daemon.EventTally();
        for (var i = 0; i < 1000; i++) { t2.Note("s", Ev("evt" + i)); t2.Note("s", Ev("log", "Error", "err kind " + (char) ('a' + i % 26) + new string('x', i % 50) + (char) ('A' + i % 7) + i % 97)); }
        var snap = t2.Snapshot()["sources"]!["s"]!;
        Check(((System.Text.Json.Nodes.JsonObject) snap["byName"]!).Count <= HarnessCli.Daemon.EventTally.MaxNames + 1 && ((System.Text.Json.Nodes.JsonObject) snap["errors"]!).Count <= HarnessCli.Daemon.EventTally.MaxErrors + 1 && (long?) snap["total"] == 2000 && ((System.Text.Json.Nodes.JsonObject) snap["byName"]!).Sum(kv => (long?) kv.Value ?? 0) == 2000, "event tally: bounded number of distinct keys, overflow counted under (other), nothing lost from the total");
        var restart = HarnessCli.Daemon.EventTally.Diff(after, before);
        Check((long?) restart["pc-a"]?["total"] == 5, "event tally: a daemon restart between the snapshots (counts went down) counts the new values");
        Check(HarnessCli.Daemon.EventTally.Markdown(d).Any(l => l.Contains("net_stats 3000")) && HarnessCli.Daemon.EventTally.Markdown(d).Any(l => l.Contains("error x")), "event tally: the markdown lists names and error texts");
    }

    private static void TimeStallTests() {
        Check(SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(3.125e-7f, false, false), "time stall: the s23 timeScale 3.125e-7 is a stalled clock");
        Check(!SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(3.125e-7f, true, false) && !SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(0f, false, true), "time stall: a paused game or an open cheat menu is not a stall");
        Check(!SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(1f, false, false) && !SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(0.05f, false, false) && SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(0f, false, false), "time stall: normal speed and a 0.05 slow-mo are fine, an exact 0 outside a pause is stalled");
    }

    private static void NotTestableTests() {
        var ev = (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse("""{"name":"Cloverstag White Boss","activeSelf":false,"activeInHierarchy":false,"inactiveAncestor":"Boss Scene","parents":[{"name":"Boss Scene","activeSelf":false}]}""")!;
        var doc = (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse("""{"bosses":[{"id":"palestag","entityType":"Palestag","bossEntityName":"Cloverstag White Boss","defeatedFlags":["defeatedCloverstag"]},{"id":"x","entityType":"Other","bossEntityName":"Other","defeatedFlags":["nope"]}]}""")!;
        Check(HarnessCli.Flows.EntityStep.GateIn(doc, "Palestag", null) == "defeatedCloverstag" && HarnessCli.Flows.EntityStep.GateIn(doc, "?Unknown", "Cloverstag White Boss(Clone)") == "defeatedCloverstag" && HarnessCli.Flows.EntityStep.GateIn(doc, "Bug", "Bug") == null, "not testable: the gate flag comes from bosses.json by entity type or boss name (and is unknown otherwise)");
        ev["gate"] = "defeatedCloverstag";
        var c = HarnessCli.Flows.EntityStep.NotActiveCheck("present", ev, "Palestag");
        Check(c.Status == "not-testable" && !c.Pass && c.Detail.Contains("not testable in this world state") && c.Detail.Contains("gated by defeatedCloverstag") && c.Detail.Contains("never counted as a pass"), "not testable: the check says so, names the gating flag and is not a pass");
        var real = new HarnessCli.Flows.EntityTypeCheck.Check("hp", false, "hp differs");
        Check(HarnessCli.Flows.EntityStep.OnlyNotTestable([c]) && !HarnessCli.Flows.EntityStep.OnlyNotTestable([c, real]) && !HarnessCli.Flows.EntityStep.OnlyNotTestable([]), "not testable: only when every failure is not-testable (a real failure next to it still fails)");
        var tmp = Path.Combine(Path.GetTempPath(), "harness-nt-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try {
            var prov = new HarnessCli.Flows.Provenance("abc1234", "h1", "p1", "s");
            var ledger = HarnessCli.Flows.LedgerStore.Open(tmp);
            ledger.Record(new HarnessCli.Flows.UnitOutcome { Id = "entity:Palestag", Name = "Palestag", Pass = true, Evidence = "ok" }, prov);
            var reg = ledger.Record(new HarnessCli.Flows.UnitOutcome { Id = "entity:Palestag", Name = "Palestag", Pass = false, Verdict = "not-testable", Evidence = "inactive on host" }, prov);
            var u = ledger.Get("entity:Palestag")!;
            Check(reg == null && (string?) u["verdict"] == "not-testable" && (bool?) u["pass"] == false && u["lastPass"] != null, "not testable: no regression is raised, the ledger keeps the earlier pass and records the verdict (the unit runs again next time)");
            Check(HarnessCli.Flows.CoverageReport.OfUnit(u).Status == "not-testable" && HarnessCli.Flows.CoverageReport.Combine([u, (System.Text.Json.Nodes.JsonObject) u.DeepClone()]).Status == "not-testable", "not testable: the coverage report shows it as its own status, not pass and not fail");
            ledger.Record(new HarnessCli.Flows.UnitOutcome { Id = "entity:Palestag", Name = "Palestag", Pass = false, Evidence = "hp differs" }, prov);
            Check((string?) ledger.Get("entity:Palestag")!["verdict"] == null && HarnessCli.Flows.CoverageReport.OfUnit(ledger.Get("entity:Palestag")).Status == "fail", "not testable: a later real failure is a failure again");
        } finally { File.Delete(tmp); }
    }

    private static void LiveCopyTests() {
        var client = System.Text.Json.Nodes.JsonNode.Parse(LastJudgeClient)!;
        var ents = client["result"]!["entities"]!;
        Check(HarnessCli.Scenario.JsonPath.Select(client, "result.entities[?ssmpId=53108].hp")?.ToString() == "1259", "live copy: a first-match ssmpId lookup on a client reads the live clone (1259), not the stale original (1260), even from an older plugin without the live field");
        var withLive = System.Text.Json.Nodes.JsonNode.Parse(LastJudgeClient)!;
        var arr = (System.Text.Json.Nodes.JsonArray) withLive["result"]!["entities"]!;
        arr[0]!["live"] = false; arr[1]!["live"] = true;
        Check(HarnessCli.Scenario.JsonPath.Select(withLive, "result.entities[?ssmpId=53108].hp")?.ToString() == "1259", "live copy: the plugin's live flag decides");
        arr[0]!["live"] = true; arr[1]!["live"] = false; // flag beats the active heuristic
        Check(HarnessCli.Scenario.JsonPath.Select(withLive, "result.entities[?ssmpId=53108].hp")?.ToString() == "1260", "live copy: live=true entry is taken whatever its position or state");
        Check((string?) HarnessCli.Flows.EntityPick.BySsmpId(ents, "53108")?["name"] == "Last Judge(Clone)" && (string?) HarnessCli.Flows.EntityPick.ByName(ents, "Last Judge")?["name"] == "Last Judge(Clone)", "live copy: EntityPick finds the clone by ssmpId and by the name without (Clone)");
        var bothActive = System.Text.Json.Nodes.JsonNode.Parse(LastJudgeClient)!["result"]!["entities"]!;
        bothActive[0]!["active"] = true;
        Check((string?) HarnessCli.Flows.EntityPick.BySsmpId(bothActive, "53108", false)?["name"] == "Last Judge(Clone)" && (string?) HarnessCli.Flows.EntityPick.BySsmpId(bothActive, "53108", true)?["name"] == "Last Judge" && (string?) HarnessCli.Flows.EntityPick.BySsmpId(ents, "53108", true)?["name"] == "Last Judge(Clone)", "live copy: with both active the scene host takes the original and a client the clone; a deactivated original never wins");
        Check(HarnessCli.Flows.EntityPick.BySsmpId(ents, "1") == null && HarnessCli.Flows.EntityPick.Live([]) == null, "live copy: nothing listed = null");
        Check(SSMPTestHarness.Shared.EntityLive.StripClone("Skull King(Clone)") == "Skull King" && SSMPTestHarness.Shared.EntityLive.StripClone("Skull King(Clone)(Clone)") == "Skull King" && SSMPTestHarness.Shared.EntityLive.StripClone(" Skull King (Clone)") == "Skull King", "entity names: (Clone) suffixes are stripped");
        Check(SSMPTestHarness.Shared.EntityLive.SameName("Skull King(Clone)", "skull king") && !SSMPTestHarness.Shared.EntityLive.SameName("Skull King Behaviour", "Skull King"), "entity names: Skull King(Clone) is Skull King, a longer name is not");
        Check(SSMPTestHarness.Shared.EntityLive.RemoveCloneMarkers("Boss Scene/Spawn(Clone)/Part") == "Boss Scene/Spawn/Part", "entity names: clone markers inside paths are removed for twin lookups");
        Check(SSMPTestHarness.Shared.EntityLive.Rank(true, "client", "client") < SSMPTestHarness.Shared.EntityLive.Rank(true, "host", "client") && SSMPTestHarness.Shared.EntityLive.Rank(true, "host", "client") < SSMPTestHarness.Shared.EntityLive.Rank(false, "client", "client") && SSMPTestHarness.Shared.EntityLive.LiveRole(true) == "host" && SSMPTestHarness.Shared.EntityLive.LiveRole(false) == "client", "entity rank: live role active < other role active < inactive; scene host = original, client = clone");
    }

    private static void KillJudgeTests() {
        System.Text.Json.Nodes.JsonObject E(string json) => (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var ents = new[] { E("{\"name\":\"Centipede Trap\",\"path\":\"a/Trap\",\"ssmpType\":\"Garpid\",\"hp\":1500000,\"initHp\":1500000,\"active\":true,\"isDead\":false}"),
                           E("{\"name\":\"Garpid\",\"path\":\"a/Garpid\",\"ssmpType\":\"Garpid\",\"hp\":40,\"initHp\":40,\"active\":true,\"isDead\":false,\"ssmpRoot\":true}") };
        Check((string?) HarnessCli.Flows.TargetPicker.Pick(ents, "Garpid", "a/Trap")?["name"] == "Garpid", "target picker: entity root, not the huge-hp trap part");
        var dyingBoth = new HarnessCli.Flows.KillJudge.Outcome { Hp0 = 60, HpAfter = -1000, Host = HarnessCli.Flows.KillJudge.Fate.Dying, Client = HarnessCli.Flows.KillJudge.Fate.Dying };
        Check(HarnessCli.Flows.KillJudge.KillCheck(dyingBoth, "c") is { Pass: true, Skipped: true }, "kill judge: hp<=0 on both (special death) is skipped, not failed");
        var mismatch = new HarnessCli.Flows.KillJudge.Outcome { Hp0 = 60, HpAfter = -1000, Host = HarnessCli.Flows.KillJudge.Fate.Alive, Client = HarnessCli.Flows.KillJudge.Fate.Dead };
        Check(HarnessCli.Flows.KillJudge.KillCheck(mismatch, "c") is { Pass: false }, "kill judge: host and client disagree fails");
        var inv = new HarnessCli.Flows.KillJudge.Outcome { Hp0 = 60, HpAfter = 60, Host = HarnessCli.Flows.KillJudge.Fate.Alive, Client = HarnessCli.Flows.KillJudge.Fate.Alive };
        Check(HarnessCli.Flows.KillJudge.KillCheck(inv, "c") is { Pass: true, Skipped: true }, "kill judge: invulnerable on both is skipped with a reason");
        var rev = new HarnessCli.Flows.KillJudge.Outcome { Hp0 = 60, HpAfter = -5, Host = HarnessCli.Flows.KillJudge.Fate.Alive, Client = HarnessCli.Flows.KillJudge.Fate.Alive };
        Check(HarnessCli.Flows.KillJudge.KillCheck(rev, "c") is { Pass: true, Skipped: true }, "kill judge: revived on both is skipped with a reason");
    }

    private static void EngageTests() {
        System.Text.Json.Nodes.JsonObject E(string json) => (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse(json)!;
        Check(!HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"fightActive\":true,\"invincible\":true}"), true), "engage: fightActive while still invincible is NOT engaged");
        Check(HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"fightActive\":true,\"invincible\":false}"), true), "engage: fightActive and vulnerable is engaged");
        Check(HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"invincible\":false}"), true), "engage: was invincible, no longer: engaged");
        Check(!HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"invincible\":false}"), false), "engage: never invincible and no fightActive: not engaged (walk on)");
        Check(HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"fightActive\":true}"), null), "engage: no invincible info falls back to fightActive");
        Check(!HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":false,\"fightActive\":true,\"invincible\":false}"), true), "engage: inactive twin never counts");
        var skBase = E("{\"active\":true,\"invincible\":true,\"fightActive\":false,\"hp\":450,\"fsmStates\":{\"Behaviour\":\"In Roof\"}}");
        Check(HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"invincible\":true,\"fightActive\":true,\"hp\":450,\"fsmStates\":{\"Behaviour\":\"Charge\"}}"), true, skBase), "engage: Behaviour FSM left its idle state while temporarily invincible: engaged");
        Check(!HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"invincible\":true,\"fightActive\":true,\"hp\":450,\"fsmStates\":{\"Behaviour\":\"In Roof\"}}"), true, skBase), "engage: invincible and no FSM state change: not engaged");
        Check(HarnessCli.Flows.Engage.IsEngaged(E("{\"active\":true,\"invincible\":false,\"hp\":400}"), false, E("{\"hp\":450}")), "engage: boss hp changed: engaged");
    }

    private static void SaveGuardPolicyTests() {
        const string mp = "/saves/ssmp", def = "/saves";
        Check(SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp, mp, true), "saveguard: stable multiplayer allowed");
        Check(SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp + "/", mp, null), "saveguard: unknown want, matching dirs allowed");
        Check(!SaveGuardPolicy.IsStableMultiplayer("default", true, def, mp, false), "saveguard: default folder refused");
        Check(!SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp, mp, false), "saveguard: swap-back pending (want=false) refused");
        Check(!SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, def, mp, true), "saveguard: flag says multiplayer but active dir is the default dir: refused");
        Check(!SaveGuardPolicy.IsStableMultiplayer("multiplayer", false, mp, mp, true), "saveguard: separateSaves off refused");
        Check(!SaveGuardPolicy.IsStableMultiplayer(null, null, null, null, null), "saveguard: unknown state refused");
        foreach (var c in new[] { "save/load", "/save/load", "save.load", "ssmp/host", "ssmp/connect", "playerdata/set", "playerdata/restore", "playerdata/undo", "scenedata/set", "scenedata/restore", "tools/equip", "tools/unlock", "crest/equip", "quest/set", "quest/restore" }) {
            Check(SaveGuardPolicy.IsSaveTouching(c), $"saveguard: {c} is save-touching (guarded for every via/args)");
        }
        Check(!SaveGuardPolicy.IsSaveTouching("status") && !SaveGuardPolicy.IsSaveTouching("playerdata/get"), "saveguard: reads are not guarded");
        Check(SaveGuardPolicy.IsMenuSlotRisk("ui/click", "SLOT 3", null, false) && SaveGuardPolicy.IsMenuSlotRisk("ui/click", "Continue", null, false) &&
              SaveGuardPolicy.IsMenuSlotRisk("ui/click", null, null, true) && SaveGuardPolicy.IsMenuSlotRisk("input", null, null, false), "saveguard: menu slot clicks/index clicks/input guarded");
        Check(!SaveGuardPolicy.IsMenuSlotRisk("ui/click", "CONNECT", null, false) && !SaveGuardPolicy.IsMenuSlotRisk("ui/click", "Start Multiplayer", null, false), "saveguard: multiplayer menu clicks not guarded");
        Check(SaveGuardPolicy.EnvOverride("1") && !SaveGuardPolicy.EnvOverride(null) && !SaveGuardPolicy.EnvOverride("0"), "saveguard: override only via env");
    }

    private static void ReflectDenylist() {
        foreach (var t in new[] { "System.IO.File", "System.IO.Directory", "System.IO.Path", "System.Diagnostics.Process", "System.Reflection.Assembly", "System.Reflection.MethodInfo",
                     "System.Environment", "System.Type", "System.Activator", "UnityEngine.Application", "UnityEngine.PlayerPrefs", "BepInEx.Bootstrap.Chainloader", "HarmonyLib.Harmony",
                     "System.Net.Http.HttpClient", "SSMPTestHarness.Core.SaveGuard", "Platform", "ISaveGameProvider", "StandaloneSaveSlotStorage" }) {
            Check(ReflectGuard.CheckType(t) != null, $"reflect denylist: type {t} refused");
        }

        foreach (var t in new[] { "GameManager", "PlayerData", "HeroController", "UnityEngine.Transform", "UnityEngine.GameObject", "PlayMakerFSM", "System.String", "System.Collections.Generic.List`1", "System.Netflix" }) {
            Check(ReflectGuard.CheckType(t) == null, $"reflect denylist: type {t} allowed");
        }

        foreach (var m in new[] { "SaveGame", "SaveGameData", "get_SaveSlot", "WriteAllText", "DeleteSaveFile", "ClearSaveSlot", "Quit", "Exit", "Kill", "LoadAssembly", "SerializeToFile", "StartProcess", "savegame" }) {
            Check(ReflectGuard.CheckMember("GameManager", m) != null, $"reflect denylist: member {m} refused");
        }

        foreach (var m in new[] { "SetState", "SendEvent", "SetBool", "GetBool", "health", "instance", "get_position", "set_enabled", "TakeDamage", "SetActive", "BeginScene" }) {
            Check(ReflectGuard.CheckMember("GameManager", m) == null, $"reflect denylist: member {m} allowed");
        }

        Check(ReflectGuard.CheckMember("System.IO.File", "Exists") != null, "reflect denylist: any member of a denied type refused");
        Check(ReflectGuard.LooksReadOnly("GetComponent") && ReflectGuard.LooksReadOnly("get_health") && ReflectGuard.LooksReadOnly("IsActive"), "reflect: getter-like names are read-only");
        Check(ReflectGuard.CheckCrestCall("ToolItemManager", "SetEquippedCrest", false) is { } cr && cr.Contains("crest/equip") && cr.Contains("allowRawCrestSet"), "reflect/call SetEquippedCrest is refused with a pointer to crest/equip and the override");
        Check(ReflectGuard.CheckCrestCall("ToolItemManager", "SetEquippedCrest", true) == null && ReflectGuard.CheckCrestCall("ToolItemManager", "GetCrestByName", false) == null && ReflectGuard.CheckCrestCall("ToolItemManager", "SendEquippedChangedEvent", false) == null, "reflect/call crest guard: override allows it, other methods untouched");
        Check(!SaveGuardPolicy.IsSaveTouching("crest/list") && SaveGuardPolicy.IsSaveTouching("crest/equip") && !SaveGuardPolicy.IsSaveTouching("quest/get") && !SaveGuardPolicy.IsSaveTouching("quest/snapshot"), "saveguard: crest/equip guarded, crest/list and quest reads are not");
        Check(!ReflectGuard.LooksReadOnly("SetState") && !ReflectGuard.LooksReadOnly("SendEvent") && !ReflectGuard.LooksReadOnly("Destroy"), "reflect: other methods count as mutations");
    }

    private static void OverrideDirs() {
        var root = Path.Combine(Path.GetTempPath(), "harness-override-test-" + Guid.NewGuid().ToString("N"));
        var old = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        var oldScenes = Environment.GetEnvironmentVariable("HARNESS_SCENES_DIR");
        try {
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", root);
            Environment.SetEnvironmentVariable("HARNESS_SCENES_DIR", null);
            Directory.CreateDirectory(Path.Combine(root, "flows"));
            Directory.CreateDirectory(Path.Combine(root, "recipes"));
            Directory.CreateDirectory(Path.Combine(root, "data"));
            Check(Overrides.Root() == Path.GetFullPath(root), "override: HARNESS_OVERRIDE_DIR is the root");
            Check(Overrides.Dir("scenes") == Path.Combine(Path.GetFullPath(root), "scenes"), "override: scenes dir under the root");
            // A new flow is usable at once; an override of a shipped flow wins; a shipped flow stays reachable.
            File.WriteAllText(Path.Combine(root, "flows", "my-new-flow.json"), "{\"name\":\"x\",\"params\":{},\"steps\":[{\"do\":\"log\",\"message\":\"hi\"}]}");
            Check(Program.FlowPath("my-new-flow").StartsWith(Path.GetFullPath(root)), "override: new flow found without rebuild");
            var shipped = Program.FindFlowFile("load-scene");
            Check(shipped != null && !shipped.StartsWith(Path.GetFullPath(root)), "override: shipped flow found when not overridden");
            File.WriteAllText(Path.Combine(root, "flows", "load-scene.json"), "{\"steps\":[]}");
            Check(Program.FindFlowFile("load-scene")!.StartsWith(Path.GetFullPath(root)), "override: override dir wins over shipped flow");
            File.Delete(Path.Combine(root, "flows", "load-scene.json"));
            Check(!Program.FindFlowFile("load-scene")!.StartsWith(Path.GetFullPath(root)), "override: removing the override falls back to shipped (re-read every time)");
            File.WriteAllText(Path.Combine(root, "data", "bosses.json"), "{\"bosses\":[{\"id\":\"testboss\",\"scene\":\"Test_Scene\"}]}");
            Check(Overrides.Find("data", "bosses.json", [Path.Combine(AppContext.BaseDirectory, "data")])!.StartsWith(Path.GetFullPath(root)), "override: data/bosses.json override wins");
            // Recipes: by scene file name, by boss id via bosses.json, disabled recipes skipped, edits re-read.
            File.WriteAllText(Path.Combine(root, "recipes", "Test_Scene.json"), "{\"steps\":[{\"command\":\"fsm/state\",\"args\":{}}]}");
            File.WriteAllText(Path.Combine(root, "recipes", "testboss.json"), "// comment\n{\"steps\":[{\"sleepMs\":1}]}");
            File.WriteAllText(Path.Combine(root, "recipes", "off.json"), "{\"scene\":\"Test_Scene\",\"disabled\":true,\"steps\":[]}");
            var m = HarnessCli.Flows.Recipes.Matching("Test_Scene", null).Select(r => r.Name).OrderBy(x => x).ToList();
            Check(m.SequenceEqual(["Test_Scene", "testboss"]), "recipes: scene recipe + boss recipe (boss placed in the scene) match, disabled skipped: " + string.Join(",", m));
            Check(HarnessCli.Flows.Recipes.Matching("Other_Scene", null).Count == 0, "recipes: no match for other scene");
            Check(HarnessCli.Flows.Recipes.Matching("Other_Scene", "testboss").Count == 1, "recipes: explicit boss matches");
            Check(HarnessCli.Flows.Recipes.Validate(Path.Combine(root, "recipes", "Test_Scene.json")).Count == 0, "recipes: valid recipe validates");
            File.WriteAllText(Path.Combine(root, "recipes", "bad.json"), "{\"steps\":[{\"args\":{}}]}");
            Check(HarnessCli.Flows.Recipes.Validate(Path.Combine(root, "recipes", "bad.json")).Count == 1, "recipes: step without command is invalid");
            // The plan generator and scene-file lookup honour the override dir too.
            Directory.CreateDirectory(Path.Combine(root, "scenes"));
            File.WriteAllText(Path.Combine(root, "scenes", "zz-test-scenes.txt"), "A\n");
            Check(HarnessCli.Flows.CoverageSweep.ResolveSceneFile("zz-test-scenes.txt").StartsWith(Path.GetFullPath(root)), "override: scene list found in the override scenes dir");
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", old);
            Environment.SetEnvironmentVariable("HARNESS_SCENES_DIR", oldScenes);
            try { Directory.Delete(root, true); } catch (IOException) { /* best effort */ }
        }
    }

    private static void RowLabels() {
        // Difficulty panel row: "Damage dealt" (left, wide rect but short text), "<" button, "100%", ">" button.
        // Units like a 1920-wide canvas; buttons 30x30 at y=500.
        RowText[] row = [
            new("Damage dealt", 600, 760, 500),
            new("100%", 860, 940, 501),
            // The next row, 40 px lower, must not leak in.
            new("Max hit", 600, 700, 460),
            new("No cap", 860, 940, 460)
        ];
        var left = RowLabel.Pick(800, 830, 500, 15, row);
        Check(left.Label == "Damage dealt" && left.Value == "100%", $"'<' -> label '{left.Label}', value '{left.Value}'");
        var right = RowLabel.Pick(970, 1000, 500, 15, row);
        Check(right.Label == "Damage dealt" && right.Value == "100%", $"'>' -> label '{right.Label}', value '{right.Value}'");
        Check(left.Row == "Damage dealt | 100%", $"row text '{left.Row}'");
        var preset = RowLabel.Pick(800, 830, 420, 15, [new("Preset", 600, 680, 420), new("Normal", 850, 950, 421)]);
        Check(preset.Label == "Preset" && preset.Value == "Normal", $"preset row -> '{preset.Label}' / '{preset.Value}'");
        var lone = RowLabel.Pick(800, 830, 300, 15, [new("Hazard protection", 600, 760, 300)]);
        Check(lone.Label == "Hazard protection" && lone.Value == null, "single text row -> label only");
        var none = RowLabel.Pick(800, 830, 100, 15, row);
        Check(none.Label == null && none.Row == null, "no text in row -> no label");
    }

    private static void Simplify() {
        var line = new List<(float, float)>();
        for (var i = 0; i <= 100; i++) line.Add((i * 0.1f, (i % 2) * 0.05f)); // jitter below tolerance
        var s = Geometry.Simplify(line, 0.25f);
        Check(s.Count == 2, $"straight jittery line -> {s.Count} points");
        var step = new List<(float, float)> { (0, 0), (1, 0), (2, 0), (2, 1), (2, 2), (3, 2), (4, 2) };
        var st = Geometry.Simplify(step, 0.25f);
        Check(st.Count == 4, $"step -> {st.Count} points (corners kept)");
        Check(Geometry.IsAxisAlignedBox([(0, 0), (4, 0), (4, 2), (0, 2)], 0.01f, out var box) && box.W == 4 && box.H == 2,
            "rectangle ring recognised as box");
        Check(!Geometry.IsAxisAlignedBox([(0, 0), (4, 0), (5, 2), (0, 2)], 0.01f, out _), "skewed ring is not a box");
    }

    /// <summary>Replays hero/goto progress traces at 30 fps; returns (decision time or -1, jumps).</summary>
    private static (float stuckAt, int jumps) Replay(Func<float, (float dist, bool onGround)> trace, float seconds) {
        var p = new GotoProgress();
        for (var t = 0f; t <= seconds; t += 1f / 30f) {
            var (dist, ground) = trace(t);
            if (p.Update(t, dist, ground, allowJump: true) == GotoProgress.Decision.Stuck) return (t, p.Jumps);
        }

        return (-1, p.Jumps);
    }

    private static void Goto() {
        // The in-game case: dx=+20, progress for 8 s, then stuck 1.6 units short (dropped a level, against a wall,
        // not on the ground) until the 44 s timeout. Must end as stuck within a few seconds instead.
        var stuckInAir = Replay(t => (t < 8 ? 20 - t * 2.3f : 1.6f, false), 44);
        Check(stuckInAir.stuckAt > 8 && stuckInAir.stuckAt < 14, $"stuck in the air 1.6 short -> stuck at {stuckInAir.stuckAt:0.0}s (not timeout)");
        // On the ground against a high wall: two jumps, then stuck after ~3 s.
        var wall = Replay(t => (t < 4 ? 10 - t * 2f : 2f, true), 44);
        Check(wall.stuckAt > 4 && wall.stuckAt < 8 && wall.jumps == 2, $"on ground at a wall -> {wall.jumps} jumps, stuck at {wall.stuckAt:0.0}s");
        // Slow but steady progress never counts as stuck.
        var slow = Replay(t => (30 - t * 0.5f, true), 40);
        Check(slow.stuckAt < 0, "steady slow progress -> not stuck");
        var hint = GotoProgress.StuckHint(5.1f, 21f, null, false, 22.6f, 18.9f, false, true);
        Check(hint.Contains("x≈21") && hint.Contains("lower level") && hint.Contains("hanging on a wall"), $"hint: {hint}");
        // Jump physics: 1/50 s fixed step, JUMP_SPEED 16, JUMP_STEPS 9, gravity 9.81*2.5:
        // rise 0.2 s * 16 = 3.2 + 16^2/(2*24.525) = 5.22 -> 8.42 units; hold until the apex (0.2 + 0.652 s).
        var jp = new JumpPhysics(16f, 9, 0.02f, 9.81f * 2.5f);
        Check(Math.Abs(jp.MaxHeight - 8.42f) < 0.02f && Math.Abs(jp.ApexSeconds - 0.852f) < 0.01f,
            $"jump physics: {jp}");
        Check(!new JumpPhysics(0, 9, 0.02f, 1).Valid && new JumpPhysics(30, 30, 0.02f, 5).HoldSeconds <= 1.2f,
            "jump physics: invalid input / hold clamp");
        var h3 = GotoProgress.StuckHint(7f, 21f, 3f, false, 22.6f, 18.9f, false, true, 4.6f, false);
        Check(h3.Contains("max jump ≈ 4.6") && h3.Contains("should be jumpable") && h3.Contains("no wall jump"), $"hint with jump: {h3}");
        var h4 = GotoProgress.StuckHint(7f, 21f, null, false, 22.6f, 22.6f, true, false, 4.6f, true, 2);
        Check(h4.Contains("more than 10 units") && h4.Contains("too high") && h4.Contains("2 wall jump"), $"hint high wall: {h4}");
    }

    private static void Grid() {
        // 10x4 cells of 1 unit, left=0, top=4: floor at y in [0,1], spike at x 3..4, hero at (1.5, 1.5).
        var g = new AsciiGrid(10, 4, 0, 4, 1);
        g.FillRect(0, 0, 10, 1, '#');
        g.FillRect(3, 1, 4, 1.5f, '^');
        g.MarkPoint(1.5f, 1.5f, 'H');
        g.FillRect(0, 0, 1, 1, '.'); // lower priority than '#': ignored
        var rows = g.Rows();
        Check(rows[3] == "##########", $"floor row '{rows[3]}'");
        Check(rows[2] == ".H.^......", $"hero/spike row '{rows[2]}'");
        Check(g.CellCenter(0, 0) == (0.5f, 3.5f), "cell centre of top-left cell");
        Check(AsciiGrid.Rle("....######..H.") == ".{4}#{6}..H.", $"rle '{AsciiGrid.Rle("....######..H.")}'");
        Check(AsciiGrid.Rle("") == "" && AsciiGrid.Rle("##.") == "##.", "rle short runs untouched");
    }

    private static void AssertionOps() {
        var subject = System.Text.Json.Nodes.JsonNode.Parse("""
            { "h": { "result": { "entities": [ { "ssmpId": 7, "hp": 30 }, { "ssmpId": 9, "hp": 12 }, { "name": "local", "hp": 3 } ] } },
              "c": { "result": { "entities": [ { "ssmpId": 9, "hp": 12 }, { "ssmpId": 7, "hp": 30 } ] } },
              "d": { "result": { "entities": [ { "ssmpId": 7, "hp": 29 }, { "ssmpId": 8, "hp": 5 } ] } },
              "st": { "acceptingInput": false, "atBench": true } }
            """);
        System.Text.Json.Nodes.JsonObject A(string json) => (System.Text.Json.Nodes.JsonObject) System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var same = HarnessCli.Scenario.Assertions.Evaluate(subject, A("""{"path":"h.result.entities","op":"sameItems","valuePath":"c.result.entities","key":"ssmpId","fields":["hp"]}"""));
        Check(same.Pass, $"sameItems equal sets (order, unkeyed items ignored): {same.Description}");
        var diff = HarnessCli.Scenario.Assertions.Evaluate(subject, A("""{"path":"h.result.entities","op":"sameItems","valuePath":"d.result.entities","key":"ssmpId","fields":["hp"]}"""));
        var text = diff.Actual?.ToJsonString() ?? "";
        Check(!diff.Pass && text.Contains("ssmpId=9 only on the left") && text.Contains("ssmpId=8 only on the right") && text.Contains("hp 30 vs 29"),
            $"sameItems differences: {text}");
        var any = HarnessCli.Scenario.Assertions.Evaluate(subject, A("""{"any":[{"path":"st.acceptingInput","value":true},{"path":"st.atBench","value":true}]}"""));
        var all = HarnessCli.Scenario.Assertions.Evaluate(subject, A("""{"all":[{"path":"st.acceptingInput","value":true},{"path":"st.atBench","value":true}]}"""));
        Check(any.Pass && !all.Pass, $"any/all combinators: {any.Description}");
    }

    /// <summary>
    /// Crude 2D hero (game numbers from session 3: JUMP_SPEED 18.6, JUMP_STEPS 8, g 60, 50 Hz) against a wall from
    /// <paramref name="wallX"/> upward to <paramref name="h"/>: touching it in the air means clinging, and Jump on the
    /// wall is a wall jump away from it (as in the game). Returns the planner after at most 12 s.
    /// </summary>
    private static ClimbPlanner SimulateClimb(float startX, float startY, bool startOnWall, float h, bool dj = true,
        bool wj = true) {
        const float dt = 0.02f, v = 18.6f, g = 60f, run = 9f, half = 0.3f, kick = 12f, wallX = 0f;
        var jp = new JumpPhysics(v, 8, dt, g);
        var planner = new ClimbPlanner(jp, run, 1, wallX, h, dj, wj, jp.DoubleJumpGain(5, 2));
        float x = startX, y = startY, vx = 0, vy = 0, lockUntil = -1, holdUntil = -1;
        bool onGround = startY <= 0 && !startOnWall, onWall = startOnWall, djUsed = false;
        int jumpSteps = -1, djSteps = -1;
        for (var t = 0f; t < 12f && planner.Active; t += dt) {
            var act = planner.Step(new ClimbPlanner.Obs {
                T = t, FrontX = x + half, FeetY = y, Vy = vy, OnGround = onGround, OnWall = onWall
            });
            if (act.Press) {
                holdUntil = t + act.Hold;
                if (onWall && wj) {
                    vx = -kick; lockUntil = t + 0.12f; onWall = false; jumpSteps = 0; djUsed = false;
                } else if (onGround) {
                    jumpSteps = 0; onGround = false;
                } else if (dj && !djUsed) {
                    djUsed = true; djSteps = 0; jumpSteps = -1;
                }
            }

            var held = t < holdUntil;
            if (t >= lockUntil) vx = act.Move * run;
            if (djSteps is >= 0 and < 5) {
                vy = v * 1.1f; djSteps++;
            } else if (jumpSteps >= 0 && held && jumpSteps <= 8) {
                vy = v; jumpSteps++;
            } else {
                if (jumpSteps >= 0 && !held && vy > 0) vy *= 0.5f;
                jumpSteps = -1; djSteps = -1;
                vy -= g * dt;
            }

            if (onWall) {
                vy = Math.Max(vy, -3f);
                if (act.Move != 1 && t >= lockUntil) onWall = false; // let go of the wall
            }

            y += vy * dt;
            x += vx * dt;
            if (x + half > wallX && y < h && x < wallX + half) {
                x = wallX - half;
                if (!onGround) onWall = true;
                vx = 0;
            }

            if (onWall && y >= h) onWall = false;
            var groundY = x >= wallX ? h : 0f;
            if (y <= groundY && vy <= 0) {
                y = groundY; vy = 0; onGround = true; onWall = false; djUsed = false; jumpSteps = -1;
            } else if (y > groundY) {
                onGround = false;
            }
        }

        return planner;
    }

    private static void Climb() {
        var jp = new JumpPhysics(18.6f, 8, 0.02f, 60f);
        Check(Math.Abs(jp.MaxHeight - 6.2f) < 0.1f && Math.Abs(jp.TimeToHeight(3f) - 3f / 18.6f) < 0.001f,
            $"session-3 physics: max {jp.MaxHeight:0.00} (in-game report 6.2), t(3) {jp.TimeToHeight(3f):0.000}s, t(4.5) {jp.TimeToHeight(4.5f):0.000}s");
        var a = SimulateClimb(-6f, 0f, false, 3f);
        Check(a.State == ClimbPlanner.Phase.Done && a.Succeeded == "run-up jump", $"3-unit ledge from a run: {a.State} via {a.Succeeded} ({string.Join("; ", a.Log)})");
        var b = SimulateClimb(-6f, 0f, false, 4.5f);
        Check(b.State == ClimbPlanner.Phase.Done, $"4.5-unit ledge from a run: {b.State} via {b.Succeeded} ({string.Join("; ", b.Log)})");
        var c = SimulateClimb(-0.3f, 0f, false, 4.5f);
        Check(c.State == ClimbPlanner.Phase.Done && c.Attempts >= 1, $"standing against the wall (backs off first): {c.State} via {c.Succeeded}");
        var d = SimulateClimb(-0.3f, 1.0f, true, 4.5f);
        Check(d.State == ClimbPlanner.Phase.Done && d.WallJumps >= 1, $"clinging to the wall (cling case): {d.State} via {d.Succeeded}, wall jumps {d.WallJumps}");
        var e = SimulateClimb(-0.3f, 1.0f, true, 4.5f, dj: false, wj: false);
        Check(e.State == ClimbPlanner.Phase.Done, $"clinging, no wall jump/double jump (falls, runs up): {e.State} via {e.Succeeded} ({string.Join("; ", e.Log)})");
        var f = SimulateClimb(-6f, 0f, false, 12f);
        Check(f.State == ClimbPlanner.Phase.GaveUp && f.GiveUpReason!.Contains("reach"), $"12-unit wall: {f.GiveUpReason}");
    }

    private static void Limiter() {
        var l = new RepeatLimiter { WindowSeconds = 2f, Allowed = 3 };
        var passed = 0;
        for (var i = 0; i < 10; i++) {
            if (l.Allow("log", "Warning", $"NullReference at frame {i * 17}", 0.1f * i)) passed++;
        }

        Check(passed == 3 && l.SuppressedTotal == 7, $"10 repeats (digits differ) in 1 s, 3 allowed -> passed {passed}, suppressed {l.SuppressedTotal}");
        Check(l.Allow("log", "Warning", "something else", 1f), "a different message passes");
        var early = l.Flush(1.5f);
        Check(early.Count == 0, "no summary while the window is open");
        var sums = l.Flush(3f);
        Check(sums.Count == 1 && sums[0].suppressed == 7 && sums[0].total == 10, $"summary after the window: {string.Join(";", sums)}");
        Check(l.Allow("log", "Warning", "NullReference at frame 1", 3.1f), "new window passes again");
    }

    private static void CalcExpr() {
        Check(Math.Abs(HarnessCli.Scenario.Calc.Evaluate("1 + 25 / 100") - 1.25) < 1e-9, "1 + 25 / 100 = 1.25");
        Check(HarnessCli.Scenario.Calc.Evaluate("round(7 / 1.5 * 1.25)") == 6, $"round(7/1.5*1.25) = {HarnessCli.Scenario.Calc.Evaluate("round(7 / 1.5 * 1.25)")}");
        Check(HarnessCli.Scenario.Calc.Evaluate("round(2.5)") == 3 && HarnessCli.Scenario.Calc.Evaluate("-(2 + 3) * 2") == -10, "round half away from zero, unary minus");
        Check(HarnessCli.Scenario.Calc.Evaluate("if(0, 1, 2) + if(3, 10, 20)") == 12, "if(c, a, b)");
        // Param/var references in property names (boss-start serverReset: "values": {"${param.defeatedFlag}": false}).
        try {
            var bossPath = Program.FlowPath("boss-start");
            var expanded = Program.ExpandScenario(new System.Text.Json.Nodes.JsonObject {
                ["name"] = "t", ["instances"] = new System.Text.Json.Nodes.JsonObject { ["game"] = "pc-a" },
                ["steps"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["include"] = Path.GetFullPath(bossPath) })
            }, Path.GetFullPath(bossPath));
            var ctx = new System.Text.Json.Nodes.JsonObject { ["defeatedFlag"] = "defeatedMossMother", ["resetId"] = "Battle Scene", ["scene"] = "Tut_03" };
            // saveAs variables of the flow (prefix + "ds" etc.) are filled in at run time: give every ${..._ds} reference a value here.
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(expanded.ToJsonString(), @"\$\{([A-Za-z0-9_]+_ds)\}")) ctx[m.Groups[1].Value] = "Tut_03";
            Check(HarnessCli.Scenario.Interpolator.CoerceNumeric("timeoutMs", "60000")!.GetValueKind() == System.Text.Json.JsonValueKind.Number
                  && HarnessCli.Scenario.Interpolator.CoerceNumeric("name", "60000")!.GetValueKind() == System.Text.Json.JsonValueKind.String, "numeric strings in numeric keys become numbers (timeoutMs), names stay strings");
            {
                // Vars from --var / plans: a double-backed node (JsonValue.Create(60000.0)) used to break `(int?) vstep["timeoutMs"]`.
                var dbl = System.Text.Json.Nodes.JsonValue.Create(60000.0);
                var castThrew = false;
                try { _ = (int?) dbl; } catch (InvalidOperationException) { castThrew = true; }
                Check(castThrew, "var typing: a double-backed JsonValue really breaks the (int?) cast (premise)");
                var vstep = (System.Text.Json.Nodes.JsonObject) HarnessCli.Scenario.Interpolator.Apply(
                    System.Text.Json.Nodes.JsonNode.Parse("{\"timeoutMs\":\"${t}\",\"intervalMs\":\"${i}\",\"x\":\"${t}\"}"),
                    new System.Text.Json.Nodes.JsonObject { ["t"] = dbl, ["i"] = HarnessCli.Scenario.Interpolator.NumberNode(500) })!;
                Check((int?) vstep["timeoutMs"] == 60000 && (int?) vstep["intervalMs"] == 500 && (int?) vstep["x"] == 60000, "var typing: double/CLI-sourced numeric vars cast to int in numeric keys");
                Check((int?) HarnessCli.Scenario.Interpolator.NumberNode(60000) == 60000 && HarnessCli.Scenario.Interpolator.NumberNode(1.5).GetValue<double>() == 1.5, "var typing: NumberNode gives int for integral values");
            }
            var setStep = ((System.Text.Json.Nodes.JsonArray) expanded["steps"]!).OfType<System.Text.Json.Nodes.JsonObject>()
                .First(st => (string?) st["command"] == "playerdata/set" && st.ToJsonString().Contains("defeatedFlag"));
            var applied = HarnessCli.Scenario.Interpolator.Apply(setStep["args"], ctx)!.ToJsonString();
            Check(applied.Contains("\"defeatedMossMother\":false") && !applied.Contains("${"), $"boss-start defeatedFlag in a property name: {applied}");
            var sdStep = ((System.Text.Json.Nodes.JsonArray) expanded["steps"]!).OfType<System.Text.Json.Nodes.JsonObject>()
                .First(st => (string?) st["command"] == "scenedata/set");
            var sdApplied = HarnessCli.Scenario.Interpolator.Apply(sdStep["args"], ctx)!.ToJsonString();
            Check(sdApplied.Contains("\"Battle Scene\":false"), $"boss-start resetId in a property name: {sdApplied}");
        } catch (Exception e) {
            Check(false, $"boss-start property-name params: {e.Message}");
        }

        {
            var fsms = System.Text.Json.Nodes.JsonNode.Parse("""[{"path":"Boss Scene Control/Boss Scene/Bay Pirate Boss","fsmName":"Control","activeState":"Final Idle","active":true,"transitions":["BATTLE START -> Start","DIE -> Dead","FINISHED -> X"],"globalEvents":["QUIT -> Q","WAKE -> W"]},{"path":"Other","fsmName":"Mover","activeState":"S","active":true,"transitions":["MOVE -> M"]}]""")!.AsArray();
            var cands = Flows.Engage.Candidates(fsms, "Bay Pirate Boss");
            Check(cands.Count == 2 && cands[0].Event == "BATTLE START" && cands[1].Event == "WAKE", $"engage: start-like events only, best first, END/DIE/QUIT/other FSMs skipped ({string.Join(",", cands.Select(c => c.Event))})");
            Check(SSMPTestHarness.Shared.MatchPattern.Make("*irate*").IsMatch("Bay Pirate Boss") && SSMPTestHarness.Shared.MatchPattern.Make("^defeated|x").IsMatch("defeatedA") && !SSMPTestHarness.Shared.MatchPattern.Make("defeated?").IsMatch("zzz"), "match: glob accepted when the pattern is not a valid regex, regex unchanged");
        }

        Check(HarnessCli.Scenario.Calc.Evaluate("max(1, min(4, 9), abs(-3)) % 3") == 1 && HarnessCli.Scenario.Calc.Evaluate("floor(2.7) + ceil(0.2)") == 3, "min/max/abs/floor/ceil/%");
        var threw = false;
        try {
            HarnessCli.Scenario.Calc.Evaluate("2 +");
        } catch (HarnessCli.Scenario.ScenarioException) {
            threw = true;
        }

        Check(threw, "bad expression throws");
    }

    private static void EventTail() {
        var store = new HarnessCli.Daemon.EventStore(100);
        for (var i = 0; i < 250; i++) store.Add("pc-a", new System.Text.Json.Nodes.JsonObject { ["kind"] = "log", ["message"] = $"m{i}" });
        var tail = store.Query(-1, 5);
        var seqs = tail.Select(e => (long?) e["seq"]).ToList();
        Check(seqs.Count == 5 && seqs[0] < seqs[4] && seqs[4] == store.LastSeq, $"tail: newest 5 ascending ({string.Join(",", seqs)}, last {store.LastSeq})");
        var oldest = store.Query(0, 3).Select(e => (long?) e["seq"]).ToList();
        Check(oldest.Count == 3 && oldest[0] == store.LastSeq - 99, $"since 0 = oldest kept ({string.Join(",", oldest)})");
    }

    private static void Ruler() {
        var g = new AsciiGrid(30, 3, 0f, 12f, 1f);
        var text = g.WithRuler(g.Rows());
        var lines = text.Split('\n');
        Check(lines[0].Contains("|0") && lines[0].Contains("|10") && lines[0].Contains("|20"), $"x ruler '{lines[0].Trim()}'");
        Check(lines[0].IndexOf("|10", StringComparison.Ordinal) - 6 == 10, "x label at its column");
        Check(lines[3].TrimStart().StartsWith("10 -"), $"y label on the row containing y=10: '{lines[3]}'");
    }

    private static void SaveCompare() {
        System.Text.Json.Nodes.JsonNode F(params (string n, string sha)[] files) => new System.Text.Json.Nodes.JsonObject {
            ["files"] = new System.Text.Json.Nodes.JsonArray(files.Select(f => (System.Text.Json.Nodes.JsonNode) new System.Text.Json.Nodes.JsonObject {
                ["name"] = f.n, ["sha256"] = f.sha, ["size"] = 1, ["mtime"] = "t"
            }).ToArray())
        };
        var same = HarnessCli.Flows.SaveIntegrity.Compare(F(("user1.dat", "a")), F(("USER1.dat", "a")));
        Check(same.Count == 0, "same files (name case ignored) -> no changes");
        var diff = HarnessCli.Flows.SaveIntegrity.Compare(F(("user1.dat", "a"), ("user2.dat", "b")), F(("user1.dat", "x"), ("user3.dat", "c")));
        Check(diff.Count == 3 && diff.Any(l => l.StartsWith("changed user1.dat")) && diff.Any(l => l.StartsWith("added user3.dat")) &&
              diff.Any(l => l.StartsWith("removed user2.dat")), $"changed/added/removed: {string.Join("; ", diff)}");
        var sh = HarnessCli.Flows.SaveIntegrity.Compare(F(("shared.dat", "a"), ("user1.dat", "a"), ("restore_points1.dat", "r")), F(("shared.dat", "b"), ("user1.dat", "a"), ("restore_points1.dat", "q")));
        Check(sh.Count == 2 && sh.Count(HarnessCli.Flows.SaveIntegrity.IsSharedDatChange) == 1 && !HarnessCli.Flows.SaveIntegrity.IsSharedDatChange(sh.First(l => l.Contains("restore_points"))) &&
              !HarnessCli.Flows.SaveIntegrity.IsSharedDatChange("changed user1.dat (size 1 -> 2)") && !HarnessCli.Flows.SaveIntegrity.IsSharedDatChange("removed shared.dat"), "shared.dat change is a warning-only line; slot files, restore points and a removal still fail");
    }
}
