using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftests of the comprehensive-validation tooling against a simulated game (no game, no daemon needed).</summary>
internal static class ValidationSelfTest {
    private static string SpawnMech(string a) => a.Contains("GlobalPool") ? "pool" : "create";
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    /// <summary>Simulated instances: shared per-scene entity tables, scene host = first to enter, kill/damage visible everywhere.</summary>
    private sealed class FakeGame : IHarnessBackend {
        public sealed class Ent { public string Name = "", Path = "", Type = ""; public int? Id; public int Hp = 5; public bool Dead; public double X, Y; }
        public readonly Dictionary<string, string> Scene = new();
        public readonly Dictionary<string, List<Ent>> Table = new();
        public readonly Dictionary<string, string> SceneHost = new();
        public readonly HashSet<string> Disconnected = new();
        public readonly HashSet<string> Stuck = new();   // status shows a stuck transition forever (unrecoverable)
        public readonly Dictionary<string, int> Loads = new();
        public bool Unregistered;
        public string Description => "fake";
        // One SSMP server (= one scene host per scene) PER PAIR, like the real setup: instances are paired in constructor order (0+1, 2+3). A single host per scene name for all
        // instances made two pairs that work in the same scene at the same time (the pooled entity steps) race for it: the later pair had no host and failed after 15 s (flaky on main, too).
        private readonly Dictionary<string, int> _pair = new();
        private string HostKey(string instance, string scene) => $"{_pair[instance]}|{scene}";
        public FakeGame(params string[] instances) { var n = 0; foreach (var i in instances) { Scene[i] = "Bay_01"; _pair[i] = n++ / 2; } }

        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray(Scene.Keys.Where(k => !Disconnected.Contains(k)).Select(k => (JsonNode) new JsonObject { ["instance"] = k }).ToArray()));
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject { ["events"] = new JsonArray(), ["lastSeq"] = 0 });
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private List<Ent> Ents(string scene) {
            if (Table.TryGetValue(scene, out var l)) return l;
            int n = 0;
            return Table[scene] = scene.StartsWith("Empty") ? [] : [
                new Ent { Name = "Mossgrub (1)", Path = $"{scene}/Mossgrub (1)", Type = "Mossgrub", Id = Unregistered ? null : ++n + 100, X = 10 + n, Y = 3 },
                new Ent { Name = "Weird Thing", Path = $"{scene}/Weird Thing", Type = "", Id = null, Hp = 3, X = 20, Y = 4 }
            ];
        }

        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) { lock (this) return CallCore(instance, command, args); }

        private Task<JsonObject> CallCore(string instance, string command, JsonObject? args) {
            if (Disconnected.Contains(instance)) throw new HttpRequestException("no such instance");
            JsonObject Ok(JsonNode? r = null) => new() { ["ok"] = true, ["result"] = r ?? new JsonObject() };
            JsonObject Err(string c, string m) => new() { ["ok"] = false, ["error"] = new JsonObject { ["code"] = c, ["message"] = m } };
            var scene = Scene[instance];
            switch (command) {
                case "status":
                    return Task.FromResult(Ok(new JsonObject {
                        ["game"] = new JsonObject { ["scene"] = scene, ["gameState"] = "PLAYING", ["isInSceneTransition"] = Stuck.Contains(instance) },
                        ["hero"] = new JsonObject { ["health"] = 5 }, ["ssmp"] = new JsonObject { ["present"] = true, ["connected"] = true, ["isSceneHost"] = SceneHost.GetValueOrDefault(HostKey(instance, scene)) == instance }
                    }));
                case "scene/load": {
                    var s = (string) args!["scene"]!;
                    if (s.StartsWith("Bad")) return Task.FromResult(Err("scene_not_found", "no such scene " + s));
                    if (SceneHost.GetValueOrDefault(HostKey(instance, Scene[instance])) == instance) SceneHost.Remove(HostKey(instance, Scene[instance]));
                    Scene[instance] = s;
                    Loads[instance] = Loads.GetValueOrDefault(instance) + 1;
                    if (!SceneHost.ContainsKey(HostKey(instance, s))) SceneHost[HostKey(instance, s)] = instance;
                    Ents(s);
                    return Task.FromResult(Ok());
                }
                case "ssmp/status": return Task.FromResult(Ok(new JsonObject { ["connected"] = true, ["isSceneHost"] = SceneHost.GetValueOrDefault(HostKey(instance, scene)) == instance, ["username"] = instance }));
                case "entities": {
                    var name = (string?) args?["name"];
                    var list = new JsonArray();
                    var destroyed = new JsonArray();
                    foreach (var e in Ents(scene).Where(e => name == null || e.Name.Contains(name))) {
                        var o = new JsonObject {
                            ["name"] = e.Name, ["baseName"] = e.Name.Split(' ')[0], ["path"] = e.Path, ["hp"] = e.Hp, ["initHp"] = 5, ["active"] = !e.Dead, ["isDead"] = e.Dead,
                            ["position"] = new JsonObject { ["x"] = e.X, ["y"] = e.Y }, ["enemyType"] = "Enemy", ["isBossGuess"] = false, ["components"] = new JsonArray(), ["fsms"] = new JsonArray("Control"), ["anim"] = "idle"
                        };
                        if (e.Id != null) { o["ssmpId"] = e.Id; o["ssmpType"] = e.Type; }
                        list.Add(o);
                    }

                    return Task.FromResult(Ok(new JsonObject { ["entities"] = list, ["destroyed"] = destroyed }));
                }
                case "entities/damage": {
                    var id = (int?) Hx.Long(args?["ssmpId"]);
                    var e = Ents(scene).FirstOrDefault(x => x.Id == id);
                    if (e == null) return Task.FromResult(Err("not_found", "no entity"));
                    e.Hp = Math.Max(0, e.Hp - (int) Hx.Long(args!["amount"])!.Value);
                    e.Dead = e.Hp == 0;
                    return Task.FromResult(Ok(new JsonObject { ["hpAfter"] = e.Hp, ["isDead"] = e.Dead }));
                }
                case "scenedata/list-candidates":
                    return Task.FromResult(Ok(new JsonObject { ["items"] = new JsonArray(
                        new JsonObject { ["id"] = "Battle Scene", ["scene"] = scene, ["type"] = "bool", ["current"] = false },
                        new JsonObject { ["id"] = "Collectable Item Pickup", ["scene"] = scene, ["type"] = "bool", ["current"] = false }) }));
                case "fsm/list": return Task.FromResult(Ok(new JsonObject { ["fsms"] = new JsonArray(new JsonObject { ["fsmName"] = "Control", ["activeState"] = "Idle" }) }));
                case "perf": return Task.FromResult(Ok(new JsonObject { ["fpsAvg"] = 58.4 }));
                case "saves/hash": return Task.FromResult(Ok(new JsonObject { ["files"] = new JsonArray(new JsonObject { ["name"] = "user1.dat", ["size"] = 10, ["sha256"] = "aa", ["mtime"] = "t" }) }));
                case "ssmp/command":
                    if ((string?) args?["text"] == "/unstick") Stuck.Remove(instance);
                    return Task.FromResult(Ok());
                default: return Task.FromResult(Ok());
            }
        }
    }

    public static int Run() {
        _failures = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "harness-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", Path.Combine(tmp, "reports"));
        try {
            RunAsync(tmp).GetAwaiter().GetResult();
        } catch (Exception e) {
            Check(false, "validation selftest threw " + e);
        } finally {
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }

        return _failures;
    }

    private static Dictionary<string, string> V(params (string, string)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    private static async Task RunAsync(string tmp) {
        var sink = new StringWriter();
        // 1. Classifier + scene list
        var classes = SaveClasses.Load(null, null);
        if (classes.Loaded) {
            Check(classes.ClassifyItem("Bone_04", "Collectable Item Pickup", "bool").cls == "personal", "classifier: pickup item is personal");
            Check(classes.ClassifyItem("Tut_03", "Battle Scene", "bool").cls == "world", "classifier: Battle Scene is world");
        } else Console.WriteLine("skip SSMP design tables not present (classifier checks)");
        var sceneFile = Path.Combine(tmp, "scenes.txt");
        File.WriteAllText(sceneFile, "Bay_01\nBone_04 right1\n!Memory_X # excl\n?Maybe_01\nBad_01\nEmpty_01\nCog_07\n");
        var fake = new FakeGame("pc-a", "pc-a-2", "pc-a-3", "pc-a-4");
        var list = await SceneList.Load(fake, V(("sceneFile", sceneFile)), "pc-a", sink);
        Check(list.Count == 5 && list[1].gate == "right1" && list.All(s => s.scene != "Memory_X" && s.scene != "Maybe_01"), $"scene list: excluded/unverified dropped, gate parsed ({list.Count} scenes)");

        // 2. Census with 2 concurrent instances; one scene fails to load
        var census = Path.Combine(tmp, "census");
        var cv = V(("instances", "pc-a,pc-a-2"), ("sceneFile", sceneFile), ("out", census), ("settleMs", "10"), ("safeScene", "none"), ("god", "false"));
        var code = await Program.RunNewBuiltin("census", cv, null, fake, sink);
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(census, "census.json")))!;
        Check(doc["totals"]!["scenes"]!.GetValue<int>() == 5 && doc["totals"]!["failed"]!.GetValue<int>() == 1 && code == 1, "census: 5 scenes, 1 failed (Bad_01), exit 1");
        Check(fake.Loads.GetValueOrDefault("pc-a") > 0 && fake.Loads.GetValueOrDefault("pc-a-2") > 0, $"census: both instances worked (pc-a {fake.Loads["pc-a"]}, pc-a-2 {fake.Loads["pc-a-2"]})");
        var types = (doc["types"] as JsonArray)!.OfType<JsonObject>().ToList();
        var mg = types.FirstOrDefault(t => (string?) t["type"] == "Mossgrub");
        Check(mg != null && mg["registered"]!.GetValue<string>() == "yes" && mg["count"]!.GetValue<int>() == 3, "census: type Mossgrub x3 registered yes");
        Check(types.Any(t => (string?) t["type"] == "?Weird") && (doc["unregisteredTypes"] as JsonArray)!.Count == 1, "census: unregistered type ranked (?Weird)");
        Check(File.ReadAllText(Path.Combine(census, "census.md")).Contains("Unregistered types"), "census.md written");
        var before = fake.Loads["pc-a"] + fake.Loads["pc-a-2"];
        await Program.RunNewBuiltin("census", cv, null, fake, sink);
        Check(fake.Loads["pc-a"] + fake.Loads["pc-a-2"] == before, "census resume: finished scenes are not visited again");

        // 3. entity-type-check
        var ev = V(("hostInstance", "pc-a"), ("clientInstance", "pc-a-2"), ("type", "Mossgrub"), ("census", Path.Combine(census, "census.json")), ("observeMs", "1500"), ("sampleMs", "500"), ("settleMs", "10"), ("god", "false"));
        FlowContext.Current = new FlowResult();
        var ec = await Program.RunNewBuiltin("entity-type-check", ev, null, fake, sink);
        Check(ec == 0, "entity-type-check passes on the simulated synced entity: " + FlowContext.Result.Evidence);
        FlowContext.Current = new FlowResult();
        var ev2 = V(("hostInstance", "pc-a"), ("clientInstance", "pc-a-2"), ("type", "?Weird"), ("census", Path.Combine(census, "census.json")), ("observeMs", "1000"), ("sampleMs", "500"), ("settleMs", "10"), ("god", "false"));
        var ec2 = await Program.RunNewBuiltin("entity-type-check", ev2, null, fake, sink);
        Check(ec2 == 0 && FlowContext.Result.Units.Any(u => u.Checks!.OfType<JsonObject>().Any(c => ((string?) c["detail"])?.Contains("not-registered") == true && (bool?) c["skipped"] == true)), "entity-type-check classifies an unregistered type as not-registered (skip), not a failure");

        // 4. gen-plan entity-matrix with two pairs, then a session on 4 instances
        var plan = Path.Combine(tmp, "plan.json");
        var rc = PlanGen.Command(new Args(["entity-matrix", "--census", Path.Combine(census, "census.json"), "--pairs", "pc-a:pc-a-2,pc-a-3:pc-a-4", "--out", plan, "--no-bringup", "--observe-ms", "3000", "--no-batch", "--tier", "full", "--ledger", Path.Combine(tmp, "l4.json")]));
        var planDoc = JsonNode.Parse(File.ReadAllText(plan))!;
        Check(rc == 0 && (planDoc["steps"] as JsonArray)!.Count(s => s!["pool"] != null) == 2 && (planDoc["pools"]!["pairs"] as JsonArray)!.Count == 2, "gen-plan entity-matrix: one pooled step per type, 2 pairs");
        // patch the plan so the fake runs quickly
        var text = File.ReadAllText(plan).Replace("\"settleMs\"", "\"settleMs\"");
        var fake2 = new FakeGame("pc-a", "pc-a-2", "pc-a-3", "pc-a-4");
        var sargs = new Args([plan, "--state", Path.Combine(tmp, "state.json")]);
        var sout = new StringWriter();
        var sc = await new Session().Run(fake2, sargs, sout);
        var report = JsonNode.Parse(File.ReadAllText(Path.Combine(tmp, "plan-report-dummy.json".Replace("plan-report-dummy", "entity-matrix.report"))))!;
        var units = (report["steps"] as JsonArray)!.Select(s => (string?) s!["unit"]).Distinct().Where(u => u != null).ToList();
        Check((report["steps"] as JsonArray)!.Count(x => ((string) x!["id"]!).StartsWith("ent-")) == 2 && sc == 0, $"session ran 2 entity steps (unregistered ?Weird is a not-registered skip), exit {sc}; {report["summary"]}");
        if (sc != 0) { Console.WriteLine("   session output of the failed run:"); Console.WriteLine(sout.ToString()); Console.WriteLine(report["steps"]!.ToJsonString()); }
        Check(units.Count == 2, $"pool: both pairs took work ({string.Join(",", units)}), fps recorded: {report["fpsPerUnit"]!.ToJsonString().Length > 4}");
        Console.WriteLine("   console: " + string.Join(" / ", sout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(4)));
        var resumed = new StringWriter();
        await new Session().Run(fake2, new Args([plan, "--state", Path.Combine(tmp, "state.json"), "--resume"]), resumed);
        Check(System.Text.RegularExpressions.Regex.IsMatch(resumed.ToString(), @"[34] step\(s\) already finished"), "session --resume skips finished steps");

        // 4b. batched plan through a session: one batch step, per-type rows in the report, results in the ledger, `session --tier` regenerates the plan
        {
            var lp = Path.Combine(tmp, "l4b.json");
            var planB = Path.Combine(tmp, "planb.json");
            var cfB = Path.Combine(census, "census.json");
            var stdout0 = Console.Out;
            Console.SetOut(TextWriter.Null);
            try { PlanGen.Command(new Args(["entity-matrix", "--census", cfB, "--pairs", "pc-a:pc-a-2,pc-a-3:pc-a-4", "--out", planB, "--no-bringup", "--tier", "full", "--ledger", lp, "--ssmp-repo", Path.Combine(tmp, "nope"), "--observe-ms", "1500", "--settle-ms", "10", "--post-kill-ms", "50", "--repeat-wait-ms", "50"])); } finally { Console.SetOut(stdout0); }
            var fakeS = new FakeGame("pc-a", "pc-a-2", "pc-a-3", "pc-a-4");
            var outB = new StringWriter();
            var codeS = await new Session().Run(fakeS, new Args([planB, "--state", Path.Combine(tmp, "stateb.json"), "--ledger", lp]), outB);
            var repB = JsonNode.Parse(File.ReadAllText(Path.Combine(tmp, "entity-matrix.report.json")))!;
            var batchSteps = (repB["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => ((string) x["id"]!).StartsWith("entb-")).ToList();
            var rowsB = batchSteps.SelectMany(x => (x["rows"] as JsonArray ?? []).OfType<JsonObject>()).ToList();
            Check(batchSteps.Count >= 1 && rowsB.Count == 2 && rowsB.Any(r => (string?) r["id"] == "ent-002-Mossgrub" && (string?) r["status"] == "pass") && rowsB.All(r => (string?) r["status"] == "pass") && codeS == 0,
                $"session: scene-batch step expands to per-type rows ({rowsB.Count} rows, exit {codeS})");
            Check(outB.ToString().Contains("tier full:") && ((string?) repB["unitsSummary"])?.StartsWith("units: 3 run, 3 passed, 0 failed") == true, $"session: tier line at the start, units summary in the report ({repB["unitsSummary"]})");
            var lg = LedgerStore.Open(lp);
            Check(lg.Get("entity:Mossgrub")?["pass"]?.GetValue<bool>() == true && lg.Get("entity:?Weird")?["pass"]?.GetValue<bool>() == true && (string?) lg.Get("entity:Mossgrub")?["harness"] != null,
                "ledger: the session appended both types with pass/fail and provenance");
            var dry = new StringWriter();
            await new Session().Run(fakeS, new Args([planB, "--tier", "quick", "--dry-run", "--ledger", lp]), dry);
            Check(dry.ToString().Contains("types=Mossgrub") && !dry.ToString().Contains("?Weird"), "session --tier quick regenerates the plan (smoke set only)");
        }

        // 5. dead pair: pair B's host is stuck forever -> to-main-menu cannot run in the fake? it can; so disconnect it instead
        var fake3 = new FakeGame("pc-a", "pc-a-2", "pc-a-3", "pc-a-4");
        fake3.Disconnected.Add("pc-a-4");
        var s3 = Path.Combine(tmp, "state3.json");
        var out3 = new StringWriter();
        await new Session().Run(fake3, new Args([plan, "--state", s3]), out3);
        var st3 = JsonNode.Parse(File.ReadAllText(s3))!;
        var passes = ((JsonObject) st3["steps"]!).Count(kv => (string?) kv.Value!["status"] == "pass");
        Check(passes >= 3 && (st3["dead"] as JsonArray)!.Any(d => (string?) d == "pc-a-4"), $"dead pair: pc-a-4 marked dead, its work done by pair A ({passes} pass)");

        // 6. call step with expectations + checkpoint + timeout
        var plan2 = Path.Combine(tmp, "plan2.json");
        File.WriteAllText(plan2, """
        { "name": "mini", "defaults": {"timeoutMs": 3000, "recover": false},
          "vars": {"who": "pc-a"},
          "steps": [
            {"id":"baseline","checkpoint":"save-integrity","mode":"baseline","instance":"pc-a"},
            {"id":"st","call":{"instance":"${who}","command":"status"},"expect":[{"path":"result.game.scene","value":"Bay_01"}]},
            {"id":"bad","call":{"instance":"${who}","command":"status"},"expect":[{"path":"result.game.scene","value":"Nope"}]},
            {"id":"verify","checkpoint":"save-integrity","mode":"verify","instance":"pc-a"}
          ] }
        """);
        var out4 = new StringWriter();
        var fake4 = new FakeGame("pc-a");
        var c4 = await new Session().Run(fake4, new Args([plan2, "--state", Path.Combine(tmp, "s4.json")]), out4);
        var r4 = JsonNode.Parse(File.ReadAllText(Path.Combine(tmp, "mini.report.json")))!;
        Check(c4 == 1 && r4["summary"]!.GetValue<string>().Contains("1 fail") && r4["summary"]!.GetValue<string>().Contains("3 pass"), "session: call assertions + save-integrity checkpoints (" + r4["summary"] + ")");
        var lines = out4.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l.StartsWith('['));
        Check(lines == 4, $"console: one line per step ({lines})");

        // 6b. --only on one step of a group still runs the group's "always" cleanup step (boss-restore: god mode, flags)
        var plan2b = Path.Combine(tmp, "plan2b.json");
        File.WriteAllText(plan2b, """
        { "name": "onlytest", "defaults": {"timeoutMs": 3000, "recover": false},
          "pools": {"pairs": [ {"name":"p1","vars":{"hostInstance":"pc-a","clientInstance":"pc-a-2"},"instances":["pc-a","pc-a-2"]} ]},
          "steps": [
            {"id":"g-start","pool":"pairs","group":"g","call":{"instance":"pc-a","command":"status"}},
            {"id":"g-def","pool":"pairs","group":"g","call":{"instance":"pc-a","command":"status"}},
            {"id":"g-restore","pool":"pairs","group":"g","always":true,"call":{"instance":"pc-a","command":"status"}},
            {"id":"other","pool":"pairs","call":{"instance":"pc-a","command":"status"}}
          ] }
        """);
        var s2b = Path.Combine(tmp, "s2b.json");
        await new Session().Run(new FakeGame("pc-a", "pc-a-2"), new Args([plan2b, "--state", s2b, "--only", "g-def"]), new StringWriter());
        var st2b = (JsonObject) JsonNode.Parse(File.ReadAllText(s2b))!["steps"]!;
        string Stat(string id) => (string?) st2b[id]?["status"] ?? "-";
        Check(Stat("g-def") == "pass" && Stat("g-restore") == "pass" && Stat("g-start") == "-" && Stat("other") == "-", $"--only g-def: the group's restore step still runs (def {Stat("g-def")}, restore {Stat("g-restore")}, start {Stat("g-start")}, other {Stat("other")})");

        // 7. world / boss plan generators (no game)
        var wp = Path.Combine(tmp, "world.json");
        if (classes.Loaded) {
            PlanGen.Command(new Args(["world-matrix", "--out", wp, "--kinds", "world,personal", "--pairs", "pc-a:pc-a-2,pc-a-3:pc-a-4", "--batch", "25"]));
            var wd = JsonNode.Parse(File.ReadAllText(wp))!;
            var wsteps = (wd["steps"] as JsonArray)!.OfType<JsonObject>().Where(s => (string?) s["flow"] == "world-flag-batch").ToList();
            var wall = (wd["steps"] as JsonArray)!.OfType<JsonObject>().ToList();
            Check(wall.FindIndex(s => (string?) s["id"] == "wf-shard-snapshot") is var si and >= 0 && si < wall.FindIndex(s => (string?) s["flow"] == "world-flag-batch")
                && (string?) wall[^1]["id"] == "wf-shard-verify" && (string?) wall[^1]["vars"]!["name"] == (string?) wall[si]["vars"]!["name"], "world-matrix: shard snapshot step first, shard verification step last (same snapshot name)");
            Check(wsteps.Count > 5 && wsteps.All(s => s["pool"] == null) && wsteps.All(s => ((string) s["vars"]!["clients"]!).Split(',').Length == 3), $"world-matrix: {wsteps.Count} serialized batches, clients = all other instances");
        }

        // 7b. world matrix: every synced key of a synthetic save-data.json is planned exactly once; exclusions carry reasons; shards are disjoint
        {
            var sd = Path.Combine(tmp, "save-data.json");
            var items = string.Join(",", Enumerable.Range(0, 7).Select(i => $"{{\"Key\":{{\"id\":\"It {i}\",\"sceneName\":\"S{i % 3}\"}},\"Value\":{{\"Sync\":true,\"Class\":\"{(i % 2 == 0 ? "world" : "personal")}\"}}}}"));
            File.WriteAllText(sd, "\uFEFF{\"playerData\":{\"A\":{\"Sync\":true,\"VarType\":\"System.Boolean\",\"Class\":\"world\"},\"B\":{\"Sync\":true,\"VarType\":\"System.Int32\",\"Class\":\"personal\"}," +
                "\"C\":{\"Sync\":false,\"VarType\":\"System.Boolean\",\"Class\":\"personal\"},\"D\":{\"Sync\":true,\"VarType\":\"System.String\",\"Class\":\"personal\"}}," +
                "\"persistentBoolItems\":[" + items + "],\"persistentIntItems\":[{\"Key\":{\"id\":\"It 0\",\"sceneName\":\"S0\"},\"Value\":{\"Sync\":true,\"Class\":\"world\"}}],\"geoRocks\":[{}]}");
            var wm = WorldModel.Load(sd, null, false);
            var ch = wm.Chunks(WorldModel.Modes, 50, 200, 3);
            var planned = ch.SelectMany(c => c.Keys.Select(k => k.Unit)).ToList();
            Check(wm.Keys.Count == 10 && planned.Count == 10 && planned.Distinct().Count() == 10 && wm.Keys.Any(k => k.Key == "S0|It 0|int" && k.VType == "int"), $"world model: every synced key (bool/int PlayerData, bool/int items, bool+int twins as Scene|id|int) planned exactly once ({planned.Count})");
            Check(wm.Excluded.All(e => e.Reason.Length > 0) && wm.Excluded.Any(e => e.Key == "C" && e.Reason.Contains("Sync=false")) && wm.Excluded.Any(e => e.Key == "D") && wm.Excluded.Any(e => e.Section == "geoRocks"),
                "world model: Sync=false, non-scalar and geo rocks are listed with a reason");
            Check(WorldFlagBatch.ItemParts("S0|It 0|int") == ("S0", "It 0") && WorldFlagBatch.ItemParts("S0|It 0") == ("S0", "It 0") && WorldFlagBatch.ItemParts("Under_18|Lava Box|int") == ("Under_18", "Lava Box"), "world batch: item keys split into (scene, id), twin suffix stripped");
            Check(ch.Where(c => c.Mode == "items").All(c => c.Keys.Select(k => k.Scene).Distinct().Count() <= 2 && c.Keys.Count <= 3) && ch.Where(c => c.Mode == "items").SelectMany(c => c.Keys).GroupBy(k => k.Scene).All(g => true), "world model: item batches are grouped by scene within the batch cap");
            var sh = Enumerable.Range(1, 3).Select(i => ch.Where(c => c.Index % 3 == i - 1 && c.Mode == "items").SelectMany(c => c.Keys.Select(k => k.Unit)).ToList()).ToList();
            Check(sh.SelectMany(x => x).Distinct().Count() == sh.Sum(x => x.Count) && sh.Sum(x => x.Count) == wm.Keys.Count(k => k.Mode == "items"), "world plan: shards I/N are disjoint and together cover every item batch");
            Check(WorldFlagBatch.Eq(WorldFlagBatch.Next(true, "bool"), false) && WorldFlagBatch.Eq(WorldFlagBatch.Next(5.0, "int"), 6.0) && WorldFlagBatch.Eq(WorldFlagBatch.Next(254.0, "int"), 253.0) && !WorldFlagBatch.Eq(WorldFlagBatch.Next(1.5, "float"), 1.5), "world batch: changed target values differ from the before-value for bool/int/float");
            var sdt = Path.Combine(tmp, "save-data-timer.json");
            File.WriteAllText(sdt, "{\"playerData\":{\"CrawbellTimer\":{\"Sync\":true,\"VarType\":\"System.Single\",\"Class\":\"personal\"},\"E\":{\"Sync\":true,\"VarType\":\"System.Boolean\",\"Class\":\"personal\"}}}");
            var wmt = WorldModel.Load(sdt, null, false);
            Check(wmt.Keys.Count == 1 && wmt.Keys[0].Key == "E" && wmt.Excluded.Any(e => e.Key == "CrawbellTimer" && e.Reason.Contains("timer")), "world model: timer-like keys (CrawbellTimer) are excluded with a reason, not compared");
            var bpp = Path.Combine(tmp, "bring-b.json");
            PlanGen.Command(new Args(["bringup", "--out", bpp, "--pairs", "pc-a-3:pc-a-4", "--topology", "per-pair", "--ledger", Path.Combine(tmp, "no-ledger.json")]));
            var bsteps = (JsonNode.Parse(File.ReadAllText(bpp))!["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] is "host" or "join").ToList();
            Check(bsteps.Count == 2 && bsteps.All(x => (string?) x["vars"]!["port"] == "26961") && PlanGen.PairPort(new Args([]), "pc-a", 1) == 26960 && PlanGen.PairPort(new Args([]), "pc-a-5", 0) == 26962, "bringup --topology per-pair: pair B (pc-a-3) hosts/joins on 26961");
            Check(bsteps.Select(x => (string?) x["vars"]!["slot"]).SequenceEqual(["3", "4"]) && PlanGen.RejoinSlot(new Args([]), ["pc-a-3", "pc-a-4"], 1, true) == "4" && PlanGen.RejoinSlot(new Args([]), ["pc-a", "pc-a-2"], 0, true) == "2", "bringup --topology per-pair: pair B gets slots 3/4 (pair A 1/2), rejoin slot follows the pair");
            var wsp = Path.Combine(tmp, "world2.json");
            PlanGen.Command(new Args(["world-matrix", "--out", wsp, "--tier", "full", "--save-data", sd, "--item-batch", "3", "--shard", "1/2", "--no-bringup", "--ledger", Path.Combine(tmp, "no-ledger.json")]));
            var w2 = JsonNode.Parse(File.ReadAllText(wsp))!;
            Check((w2["estimate"]?["perMode"]?["items"]?["synced"]?.GetValue<int>() ?? 0) == 5 && (w2["unplanned"] as JsonArray)!.OfType<JsonObject>().Any(u => u["excluded"] != null && ((string?) u["reason"])?.Length > 0), "world-matrix --save-data: full tier plans every synced key, unplanned lists exclusions with reasons");
        }

        var bp = Path.Combine(tmp, "boss.json");
        var bossesFile = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "data", "bosses.json"));
        if (File.Exists(bossesFile)) {
            PlanGen.Command(new Args(["boss-matrix", "--out", bp, "--bosses", bossesFile, "--pairs", "pc-a:pc-a-2", "--no-bringup"]));
            var bd = JsonNode.Parse(File.ReadAllText(bp))!;
            var bs = (bd["steps"] as JsonArray)!.OfType<JsonObject>().ToList();
            var gs = bs.Where(s => s["group"] != null).ToList();
            Check(gs.Count > 0 && gs.Count % 4 == 0 && (bd["unplanned"] as JsonArray)!.Count > 0, $"boss-matrix: {gs.Count / 4} bosses x4 steps (start, hp, defeat, restore) in groups, unknown ones listed as unplanned");
            Check((string?) bd["slots"] == "1,2" && gs.Where(s => (string?) s["flow"] == "boss-start").All(s => s["vars"]!["dataScene"] != null && s["vars"]!["controllableTimeoutMs"] != null),
                $"boss-matrix: default slots 1,2 (multiplayer folder); every start has dataScene + controllableTimeoutMs");
            var areas = gs.Where(s => (string?) s["flow"] == "boss-start").Select(s => (string?) s["area"]).ToList();
            Check(areas.Select((x, i) => i > 0 && areas.Take(i).Contains(x) && areas[i - 1] != x).All(b => !b), "boss-matrix: bosses grouped by area (no area revisited)");
            Check((bd["unplanned"] as JsonArray)!.OfType<JsonObject>().All(u => ((string?) u["reason"])?.Length > 0), "boss-matrix: every unplanned boss has a reason");
            var refused = false;
            try { PlanGen.BossSlots(new Args(["boss-matrix", "--slots", "1,9"]), ["pc-a", "pc-a-2"]); } catch (CliError) { refused = true; }
            Check(refused, "boss-matrix: slot 9 is refused");
            Check(PlanGen.BossSlots(new Args(["boss-matrix"]), ["pc-a", "pc-a-2", "pc-a-3", "pc-a-4"]).csv == "1,2,3,4", "boss-matrix: default slots 1,2,3,4 for two pairs");
            Check(PlanGen.BossSlots(new Args(["boss-matrix"]), ["pc-a", "pc-a-2", "pc-a-3", "pc-a-4", "pc-a-5", "pc-a-6", "pc-a-7", "pc-a-8"]).csv == "1,2,3,4,5,6,7,8", "boss-matrix: pc-a-5..8 default to the hidden slots 5..8");
            PlanGen.Command(new Args(["boss-matrix", "--out", bp, "--bosses", bossesFile, "--pairs", "pc-a:pc-a-2,pc-a-3:pc-a-4", "--no-bringup", "--bosses-only", "mossmother,lastjudge,trobbio", "--killers", "nonhost,scenehost"]));
            var b2 = JsonNode.Parse(File.ReadAllText(bp))!;
            Check((b2["steps"] as JsonArray)!.OfType<JsonObject>().Count(s => s["group"] != null) == 24 && (string?) b2["slots"] == "1,2,3,4" && b2["warnings"] == null
                && (b2["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] == "boss-restore").All(x => (string?) x["vars"]!["restoreFromSnapshot"] == "true" && x["vars"]!["defeatedValue"] == null)
                && (b2["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] == "boss-hp-sync").All(x => x["vars"]!["scene"] == null),
                "boss-matrix: 2 pairs, 2 killers: 3 bosses x 2 x 4 steps, slots 1,2,3,4; restore from snapshot (no hardcoded values); hp-sync without scene");
            // s27 item 8: boolean flags must not swallow the next argument; item 3: a boss dropped for preferSceneHost is reported (warning + unplanned), not silent.
            var fa = new Args(["boss-matrix", "--ignore-prefer-scene-host", "--pairs", "pc-a:pc-a-2", "--out", bp, "--start-only", "--no-restore", "--no-shard-check"]);
            Check(fa.Option("pairs") == "pc-a:pc-a-2" && fa.Option("out") == bp && fa.Flag("ignore-prefer-scene-host") && fa.Flag("start-only") && fa.Flag("no-restore") && fa.Flag("no-shard-check"),
                "Args: --ignore-prefer-scene-host / --start-only / --no-restore / --no-shard-check are flags (do not swallow --pairs / --out)");
            PlanGen.Command(new Args(["boss-matrix", "--out", bp, "--bosses", bossesFile, "--pairs", "pc-a:pc-a-2", "--no-bringup", "--bosses-only", "trobbio"]));
            var b3 = JsonNode.Parse(File.ReadAllText(bp))!;
            Check((b3["warnings"] as JsonArray)?.Any(w => w?.ToString().StartsWith("trobbio: preferSceneHost") == true) == true
                && (b3["unplanned"] as JsonArray)!.OfType<JsonObject>().Any(u => (string?) u["id"] == "trobbio" && ((string?) u["reason"])!.StartsWith("preferSceneHost")),
                "boss-matrix: trobbio on a pair without slot 3/4 host is dropped WITH a warning and an unplanned entry");
            PlanGen.Command(new Args(["boss-matrix", "--ignore-prefer-scene-host", "--out", bp, "--bosses", bossesFile, "--pairs", "pc-a:pc-a-2", "--no-bringup", "--bosses-only", "trobbio"]));
            var b4 = JsonNode.Parse(File.ReadAllText(bp))!;
            Check((b4["steps"] as JsonArray)!.OfType<JsonObject>().Any(s => (string?) s["group"] != null) && (b4["steps"] as JsonArray)!.OfType<JsonObject>().All(s => s["units"] == null || ((JsonArray) s["units"]!).All(u => u?.ToString() == "pc-a")),
                "boss-matrix: --ignore-prefer-scene-host before --pairs plans trobbio on the given pair only, to the given --out");
        } else Console.WriteLine("skip bosses.json not next to the binary");
        // 8. census: active vs inactive/pooled split; entity-matrix = active types only, representative scene with fewest other enemies
        {
            JsonObject Ent(string n, string type, bool active) => new() { ["name"] = n, ["baseName"] = n, ["type"] = type, ["active"] = active, ["isDead"] = false, ["registered"] = true, ["path"] = n };
            JsonObject Scene(string name, long ms, params JsonObject[] e) => new() { ["scene"] = name, ["status"] = "ok", ["gate"] = "left1", ["ms"] = ms, ["ssmpConnected"] = true, ["entities"] = new JsonArray(e.Select(x => (JsonNode) x).ToArray()), ["items"] = new JsonArray() };
            var scenes = new JsonObject {
                ["A_01"] = Scene("A_01", 3000, Ent("Bug", "Bug", true), Ent("Fly", "Fly", true), Ent("Fly (1)", "Fly", true)),
                ["A_02"] = Scene("A_02", 2000, Ent("Bug", "Bug", true)),
                ["A_03"] = Scene("A_03", 1000, Ent("Spawn(Clone)", "Spawn", false), Ent("Hidden", "Hidden", false), Ent("Bug", "Bug", false)),
                ["A_04_boss"] = new JsonObject { ["scene"] = "A_04_boss", ["status"] = "unloadable", ["error"] = "hang" }
            };
            var agg = Census.Aggregate(scenes, ["pc-a"], DateTime.UtcNow, true);
            var tt = (JsonArray) agg["types"]!;
            JsonObject T(string n) => tt.OfType<JsonObject>().First(x => (string?) x["type"] == n);
            var tot = (JsonObject) agg["totals"]!;
            Check((int) T("Bug")["activeCount"]! == 2 && (int) T("Bug")["inactiveCount"]! == 1 && (int) T("Spawn")["pooledCount"]! == 1 && (int) T("Spawn")["activeCount"]! == 0 && (int) tot["activeTypes"]! == 2 && (int) tot["inactiveOnlyTypes"]! == 2 && (int) tot["unloadable"]! == 1 && (int) tot["failed"]! == 0,
                "census aggregate: active vs inactive/pooled split, unloadable not a failure");
            Check(Census.Markdown(agg).Contains("## Active entity types") && Census.Markdown(agg).Contains("## Inactive / pooled-only entity types"), "census.md has the active / inactive sections");
            var cf = Path.Combine(tmp, "census-mini.json");
            File.WriteAllText(cf, new JsonObject { ["scenes"] = scenes }.ToJsonString());
            var mp = Path.Combine(tmp, "em.json");
            PlanGen.Command(new Args(["entity-matrix", "--census", cf, "--out", mp, "--no-bringup", "--no-batch", "--tier", "full", "--ledger", Path.Combine(tmp, "l8.json")]));
            var md = JsonNode.Parse(File.ReadAllText(mp))!;
            var ms2 = (md["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] == "entity-type-check").ToList();
            var bugScene = (string?) ms2.FirstOrDefault(x => (string?) x["vars"]!["type"] == "Bug")?["vars"]?["preferScene"];
            Check(ms2.Select(x => (string?) x["vars"]!["type"]).SequenceEqual(["Bug", "Fly"]) && bugScene == "A_02", $"entity-matrix: active types only ({string.Join(",", ms2.Select(x => (string?) x["vars"]!["type"]))}), Bug in A_02 (fewest other enemies)");
            Check((md["unplanned"] as JsonArray)!.Count == 1 && (string?) md["unplanned"]![0]!["type"] == "Spawn" && (string?) md["unplanned"]![0]!["bucket"] == "unknown", "entity-matrix: pooled-only type listed as unplanned (unknown); the inactive one gets an activation batch");
            var mpb = Path.Combine(tmp, "emb.json");
            PlanGen.Command(new Args(["entity-matrix", "--census", cf, "--out", mpb, "--no-bringup", "--tier", "full", "--ledger", Path.Combine(tmp, "l8.json")]));
            var mb = (JsonNode.Parse(File.ReadAllText(mpb))!["steps"] as JsonArray)!.OfType<JsonObject>().Where(x => (string?) x["flow"] == "entity-scene-check" && x["vars"]!["activate"] == null).ToList();
            Check(mb.Count == 1 && (string?) mb[0]["vars"]!["types"] == "Bug,Fly" && (string?) mb[0]["vars"]!["scene"] == "A_01" && (string?) mb[0]["vars"]!["rowIds"] == "ent-001-Bug,ent-002-Fly",
                $"entity-matrix (batched): both types in ONE scene step ({mb.Count} step, scene {(string?) mb.FirstOrDefault()?["vars"]?["scene"]}), per-type row ids kept");

            // entity-scene-check against the simulated game: one scene load per instance for several types; per-type results in the usual shape
            var fakeB = new FakeGame("pc-a", "pc-a-2");
            var evB = V(("hostInstance", "pc-a"), ("clientInstance", "pc-a-2"), ("scene", "Bay_01"), ("types", "Mossgrub,?Weird"), ("rowIds", "ent-001-Mossgrub,ent-002-Weird"), ("census", Path.Combine(census, "census.json")),
                ("observeMs", "1500"), ("sampleMs", "500"), ("settleMs", "10"), ("postKillMs", "50"), ("repeatWaitMs", "50"), ("god", "false"));
            FlowContext.Current = new FlowResult();
            var codeB = await Program.RunNewBuiltin("entity-scene-check", evB, null, fakeB, sink);
            var ur = FlowContext.Result.Units;
            Check(fakeB.Loads["pc-a"] == 1 && fakeB.Loads["pc-a-2"] == 1, $"entity-scene-check: ONE scene load per instance for 2 types (pc-a {fakeB.Loads.GetValueOrDefault("pc-a")}, pc-a-2 {fakeB.Loads.GetValueOrDefault("pc-a-2")})");
            var mg1 = ur.FirstOrDefault(x => x.Id == "entity:Mossgrub");
            var wd1 = ur.FirstOrDefault(x => x.Id == "entity:?Weird");
            Check(codeB == 0 && mg1 is { Pass: true, RowId: "ent-001-Mossgrub" } && wd1 is { Pass: true } && wd1.Checks!.OfType<JsonObject>().Any(c => (string?) c["name"] == "registered" && (bool?) c["skipped"] == true), $"entity-scene-check: Mossgrub passes, unregistered ?Weird is a not-registered skip ({mg1?.Evidence})");
            var names = mg1?.Checks?.OfType<JsonObject>().Select(c => (string?) c["name"]).ToList() ?? [];
            Check(names.SequenceEqual(["session", "registered", "samples", "hp", "drift", "z", "anim", "fsm", "damage", "kill", "corpses", "no-repeat-death", "spawn-parity"]), "entity-scene-check: same check rows as entity-type-check (" + string.Join(",", names) + ")");
        }

        // 9. loadable scene list / census todo, default usernames, summoner aggregation + CSV
        {
            var g = ScenesGen.Build([("A_01", false), ("Menu_Title", true), ("A_02_boss", false), ("B_01", false)], new Dictionary<string, string> { ["B_01"] = "right1" },
                new Dictionary<string, string> { ["A_01"] = "ok", ["Bay_01_Main"] = "ok" });
            Check(g.all.Contains("!Menu_Title") && g.all.Contains("B_01 right1") && !g.all.Contains("A_02_boss") && g.unloadable.Contains("A_02_boss"), "scenes-gen: exclusions kept, loader hangers separated, gates kept");
            Check(g.todo.Contains("B_01 right1") && !g.todo.Contains("\nA_01") && g.todo.Contains("stale: Bay_01_Main") && g.todoCount == 1 && g.stale == 1, "scenes-gen: census todo = loadable and not in census; stale census scenes listed");
            Check(Usernames.Default("pc-a-4", 3) == "Player4" && Usernames.Default("pc-a", 0) == "Player1" && Usernames.Default("box", 2) == "Player3", "usernames: Player<n> defaults");
            JsonObject Ent2(string n, string type, params (string prefab, string action)[] sp) => new() { ["name"] = n, ["baseName"] = n, ["type"] = type, ["active"] = true, ["isDead"] = false, ["registered"] = true, ["path"] = n,
                ["spawns"] = sp.Length == 0 ? null : new JsonArray(sp.Select(x => (JsonNode) new JsonObject { ["fsm"] = "Control", ["state"] = "Spawn", ["action"] = x.action, ["prefab"] = x.prefab, ["mechanism"] = SpawnMech(x.action), ["from"] = "self" }).ToArray()) };
            var scS = new JsonObject { ["S_01"] = new JsonObject { ["scene"] = "S_01", ["status"] = "ok", ["entities"] = new JsonArray(Ent2("Queen", "Queen", ("Minion", "SpawnObjectFromGlobalPool"), ("Minion", "SpawnObjectFromGlobalPool")), Ent2("Minion", "MinionT")), ["items"] = new JsonArray() } };
            var ag = Census.Aggregate(scS, ["pc-a"], DateTime.UtcNow, true);
            var sm = ((JsonArray) ag["summoners"]!).OfType<JsonObject>().ToList();
            Check(sm.Count == 1 && (string?) sm[0]["type"] == "Queen" && (int) sm[0]["spawns"]![0]!["entities"]! == 2 && (string?) sm[0]["spawns"]![0]!["spawnedType"] == "MinionT", "census summoners: type -> prefab (spawned type resolved), count");
            var csv = SummonerTable.Render(ag, "csv");
            Check(csv.StartsWith("type,prefab,spawnedType,mechanism") && csv.Contains("Queen,Minion,MinionT,pool,SpawnObjectFromGlobalPool,Control,Spawn,self,2,S_01"), "summoner-table: CSV row");
        }

        // 7c. broad diff filters: timers/noise never count as unplanned changes, world flags do
        Check(WorldDiff.NoisePd.IsMatch("currentArea") && WorldDiff.NoisePd.IsMatch("FisherWalkerTimer") && WorldDiff.NoisePd.IsMatch("belltownCrowd") && !WorldDiff.NoisePd.IsMatch("fixerBridgeBreaking") && !WorldDiff.NoisePd.IsMatch("defeatedMossMother"),
            "world diff: game noise filtered, world flags (fixerBridgeBreaking) are not");

        // validate the shipped flows
        foreach (var f in new[] { "census", "entity-type-check", "world-flag-batch", "world-snapshot", "ensure-usernames", "four-player-up" }) {
            Check(File.Exists(Path.Combine(AppContext.BaseDirectory, "flows", f + ".json")), $"flow {f}.json shipped");
        }
    }
}
