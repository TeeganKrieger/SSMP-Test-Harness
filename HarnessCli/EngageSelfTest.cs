using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;
using HarnessCli.Scenario;

namespace HarnessCli;

/// <summary>Selftest of the engage step's grace period: a boss that engages by itself (recipe took effect / temporary invincibility) is not walked to and no recipe is regenerated; an idle boss still is.</summary>
internal static class EngageSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    private sealed class Game : IHarnessBackend {
        public int EntityReads;
        public int EngagesAfterReads = int.MaxValue; // the boss leaves its state from this read on
        public bool EngagesOnHeroSet;
        public bool Placed;
        public readonly List<string> Commands = [];
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            Commands.Add(command);
            var res = new JsonObject();
            if (command == "entities") {
                EntityReads++;
                var engaged = EntityReads > EngagesAfterReads || Placed;
                // Lace 1 like: invincible (Counter Stance) with fightActive=true; later the state moved on and it is vulnerable
                var state = engaged ? "ComboSlash 3" : "Counter Stance";
                res["entities"] = new JsonArray(new JsonObject {
                    ["name"] = "Lace Boss1", ["active"] = true, ["isDead"] = false, ["hp"] = 438, ["invincible"] = !engaged, ["fightActive"] = true, ["controlState"] = state,
                    ["fsmStates"] = new JsonObject { ["Control"] = state }, ["position"] = new JsonObject { ["x"] = 95.0, ["y"] = 7.5 }
                });
            } else if (command == "hero/set") {
                if (EngagesOnHeroSet) Placed = true;
            } else if (command == "go/find") res["matches"] = new JsonArray();
            else if (command == "fsm/list") res["fsms"] = new JsonArray();
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    /// <summary>Boss that goes through an invincible death sequence, then fights on vulnerable (Trobbio like); a damage hit while vulnerable kills it.</summary>
    private sealed class MultiStage : IHarnessBackend {
        public int Reads;
        public bool Dead;
        public readonly List<string> Hits = [];
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            if (command == "entities") {
                var i = Reads++;
                var seq = new (string State, bool Inv)[] { ("Death Air", true), ("Death Spin", true), ("Faked Death", true), ("Throw", false), ("Throw", false), ("Leap", false) };
                var (st, inv) = seq[Math.Min(i, seq.Length - 1)];
                res["entities"] = Dead ? new JsonArray() : new JsonArray(new JsonObject { ["name"] = "Trobbio", ["active"] = true, ["isDead"] = false, ["dying"] = true, ["hp"] = -176, ["initHp"] = 1225, ["invincible"] = inv, ["controlState"] = st });
            } else if (command == "entities/damage") { Hits.Add(command); Dead = true; }
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    /// <summary>go/find 'Corpse*': the corpse of the kill at the position given per look (call index) for each instance; null = none.</summary>
    private sealed class CorpseGame(Func<string, int, (double X, double Y)?> pos) : IHarnessBackend {
        private readonly Dictionary<string, int> _calls = new();
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var n = _calls.GetValueOrDefault(instance);
            _calls[instance] = n + 1;
            var matches = new JsonArray();
            if (n > 0 && pos(instance, n - 1) is { } p) matches.Add(new JsonObject { ["instanceId"] = instance == "h" ? 11 : 22, ["path"] = "Corpse Bone Flyer(Clone)", ["active"] = true, ["position"] = new JsonObject { ["x"] = p.X, ["y"] = p.Y } });
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = new JsonObject { ["matches"] = matches } });
        }
    }

    private static List<(string Name, bool Pass, string Detail, bool Informational)> CorpseRun(Func<string, int, (double X, double Y)?> pos) {
        var g = new CorpseGame(pos);
        var before = Corpses.Snapshot(g, "h").GetAwaiter().GetResult(); // call 0: empty
        Corpses.Snapshot(g, "c").GetAwaiter().GetResult();
        var obs = Corpses.Observe(g, "h", "c", before, [], 10, 5, lateLookS: 0.1).GetAwaiter().GetResult();
        return Corpses.Judge(obs, "h", "c");
    }

    /// <summary>Boss whose entities[].invincible is always true. flagOnly: hits that do not ignore invulnerability still apply (Skull King); else they apply 0 (a real immunity).</summary>
    private sealed class FlagBoss(bool flagOnly) : IHarnessBackend {
        public int Hp = 788;
        public readonly List<(bool IgnoreInv, double Applied)> Hits = [];
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            if (command == "entities") res["entities"] = new JsonArray(new JsonObject { ["name"] = "Skull King", ["isDead"] = Hp <= -999, ["dying"] = Hp <= 0, ["hp"] = Hp, ["initHp"] = 788, ["invincible"] = true, ["controlState"] = "Stomp Antic" });
            else if (command == "entities/damage") {
                var ign = args?["ignoreInvulnerable"]?.GetValue<bool>() == true;
                double applied = flagOnly || ign ? 200 : 0;
                Hits.Add((ign, applied));
                res["hpBefore"] = Hp; Hp -= (int) applied; res["hpAfter"] = Hp; res["appliedDamage"] = applied;
            }
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    private static (string Status, string Message, FlagBoss Game) ProbeRun(bool flagOnly, int timeoutMs) {
        var g = new FlagBoss(flagOnly);
        var scenario = JsonNode.Parse("""
            { "name": "probe", "instances": { "game": "pc-a" }, "steps": [
              { "do": "waitFor", "on": "game", "command": "entities", "name": "hit until dying", "args": { "name": "Skull King" }, "intervalMs": 100,
                "until": [ { "path": "result.entities[?dying=true]", "op": "exists" } ],
                "meanwhile": [
                  { "when": [ { "path": "result.entities[?dying=true]", "op": "notExists" }, { "path": "result.entities[?invincible=true]", "op": "notExists" } ], "command": "entities/damage", "args": { "name": "Skull King", "amount": 200, "ignoreInvulnerable": true, "ignoreBlock": true } },
                  { "probe": true, "every": 400, "when": [ { "path": "result.entities[?dying=true]", "op": "notExists" } ], "command": "entities/damage", "args": { "name": "Skull King", "amount": 200, "ignoreInvulnerable": false, "ignoreBlock": false } } ],
                "timeoutMs": %TO% } ] }
            """.Replace("%TO%", timeoutMs.ToString()))!.AsObject();
        var runner = new HarnessCli.Scenario.ScenarioRunner(g, scenario, "probe.json", new HarnessCli.Scenario.RunOptions { Quiet = true, NoScreenshots = true }, TextWriter.Null);
        var report = runner.Run().GetAwaiter().GetResult();
        var step = ((JsonArray) report["steps"]!).OfType<JsonObject>().First(x => (string?) x["do"] == "waitFor");
        return ((string?) step["status"] ?? "?", (string?) step["message"] ?? "", g);
    }

    private static void ProbeChecks() {
        var (st, msg, g) = ProbeRun(true, 6000);
        Check(st == "passed" && g.Hits.Count > 0 && g.Hits.All(h => !h.IgnoreInv) && msg.Contains("probe hit(s)") && msg.Contains("the invincible flag did not block"),
            $"probe: a boss that only LOOKS invincible is killed by probe hits (no ignoreInvulnerable), every one applied, reported apart: {st} {msg}");
        var (st2, msg2, g2) = ProbeRun(false, 2500);
        Check(st2 == "failed" && g2.Hits.Count is >= 2 and <= 8 && g2.Hits.All(h => !h.IgnoreInv && h.Applied == 0) && g2.Hp == 788 && msg2.Contains("0 applied damage"),
            $"probe: a really immune boss gets only throttled probes (every 400 ms, never an ignoreInvulnerable hit), hp unchanged, the step still fails: {st2} {g2.Hits.Count} probes; {msg2}");
        Check(HarnessCli.Scenario.ScenarioRunner.ProbeApplied(JsonNode.Parse("{\"hpBefore\":10,\"hpAfter\":4}")) == 6 && HarnessCli.Scenario.ScenarioRunner.ProbeApplied(JsonNode.Parse("{}")) == null, "probe: applied damage from appliedDamage or hpBefore-hpAfter");
        var flow = Program.LoadScenario(Path.Combine(AppContext.BaseDirectory, "flows", "boss-defeat-shared.json"));
        var loops = FindMeanwhile(flow).ToList();
        Check(loops.Count >= 4 && loops.All(m => m.Count == 2 && (bool?) m[1]!["probe"] == true && (m[1]!["args"]!["ignoreInvulnerable"]!.ToString() == "False" || m[1]!["args"]!["ignoreInvulnerable"]!.ToString() == "false") && !m[1]!.ToJsonString().Contains("invincible=true")),
            $"flow boss-defeat-shared: every hit loop (boss + 3 parts) has a throttled probe entry without ignoreInvulnerable and without the invincible gate ({loops.Count} loops)");
    }

    private static IEnumerable<JsonArray> FindMeanwhile(JsonNode? n) {
        if (n is JsonObject o) { foreach (var (k, v) in o) { if (k == "meanwhile" && v is JsonArray a) yield return a; foreach (var x in FindMeanwhile(v)) yield return x; } }
        else if (n is JsonArray arr) foreach (var v in arr) foreach (var x in FindMeanwhile(v)) yield return x;
    }

    /// <summary>Belleater like: Head Control cycles; at hp&lt;=0 a hit only counts while Control is in the window (Idle/Slash/Spit); then Death Control = 'Death Hit V2' and Control = 'Stay Away'.</summary>
    private sealed class Centipede : IHarnessBackend {
        public int Reads, Hits, HitsInWindow, FsmListCalls;
        public bool Killed;
        private static readonly string[] Cycle = ["Away", "Appear Antic", "Appear 1", "Idle", "Slash", "Recover", "Disappear 2", "Away", "Appear Antic", "Idle", "Spit"];
        private static readonly HashSet<string> Window = ["Idle", "Slash", "Spit", "Recover", "Disappear 2"];
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private string State => Killed ? "Stay Away" : Cycle[Math.Min(Reads / 2, Cycle.Length - 1) % Cycle.Length];
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            if (command == "entities") {
                Reads++;
                // like the real plugin: only the brain FSM ('Control') is reported, NOT the helper FSM 'Death Control' (s27)
                res["entities"] = new JsonArray(new JsonObject { ["name"] = "Giant Centipede Head", ["path"] = "Boss Scene/Giant Centipede Head", ["isDead"] = false, ["dying"] = true, ["hp"] = -20, ["initHp"] = 700, ["invincible"] = false, ["controlState"] = State,
                    ["fsmStates"] = new JsonObject { ["Control"] = State } });
            } else if (command == "fsm/list") {
                FsmListCalls++;
                res["fsms"] = new JsonArray(
                    new JsonObject { ["path"] = "Boss Scene/Giant Centipede Head", ["fsmName"] = "Control", ["activeState"] = State },
                    new JsonObject { ["path"] = "Boss Scene/Giant Centipede Head", ["fsmName"] = "Death Control", ["activeState"] = Killed ? "Death Hit V2" : "Can Die" });
            } else if (command == "entities/damage") { Hits++; if (Window.Contains(State)) { HitsInWindow++; Killed = true; } }
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    private static void FinisherChecks() {
        var now = new DyingPhase.Look(false, true, false, "Appear 1", -20);
        Check(DyingPhase.Decide(now, "Away", false, 100, null, 0, 40, 0, 500, null, 0, true) == "hit" && DyingPhase.Decide(now, "Away", false, 100, 200, 0, 40, 0, 500, null, 0, true) == "wait"
              && DyingPhase.Decide(now with { Invincible = true }, "Away", false, 100, null, 0, 40, 0, 500, null, 0, true) == "skip-invincible" && DyingPhase.Decide(now with { Dying = false }, "Away", false, 100, null, 0, 40, 0, 500, null, 0, true) == "wait",
            "finisher: a hit every gap from hp<=0 whatever the state (no wait window, no 'state changed' hold-back), never while invincible, gap respected");
        Check(DyingPhase.Decide(now, "Away", false, 100, null, 0, 3, 20000, 10000, null, 0, false) == "wait", "finisher: without the flag the old no-hit window still applies");
        Check(DyingPhase.FsmEnd(JsonNode.Parse("{\"fsmStates\":{\"Death Control\":\"Death Hit V2\"}}")!.AsObject(), ["Death Control=Death Hit V2"]) && !DyingPhase.FsmEnd(JsonNode.Parse("{\"fsmStates\":{\"Death Control\":\"Can Die\"}}")!.AsObject(), ["Death Control=Death Hit V2", "__none__=__none__"]),
            "finisher: end signal 'Fsm=State' read from fsmStates");
        var g = new Centipede();
        var r = DyingPhase.Run(g, "pc-a", "pc-a", "Giant Centipede Head", JsonValue.Create(1), 0, 150, 40, new HashSet<string>(), _ => { }, CancellationToken.None, true, ["Death Control=Death Hit V2"]).GetAwaiter().GetResult();
        Check((string?) r["outcome"] == "done" && g.Killed && g.HitsInWindow == 1 && g.Hits >= 2 && g.Hits <= 12, $"finisher run: hits at hp<=0 until one lands in the kill window, then the end signal ends the phase ({g.Hits} hits, {g.HitsInWindow} in the window): {r["summary"]}");
        Check(g.FsmListCalls > 0, "finisher run: 'Death Control' is read with fsm/list (the entities command does not report helper FSMs)");
        var flowTxt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "flows", "boss-defeat-shared.json"));
        Check(flowTxt.Contains("reaches ${param.defeatFsmState} (the object itself never dies)") && flowTxt.Contains("\"result.fsms[?activeState=${param.defeatFsmState}]\""),
            "flow boss-defeat-shared: a defeatFsm boss waits for its end FSM with fsm/list (not for entities isDead)");
        var gNone = new Centipede();
        DyingPhase.WithEndFsms(gNone, "pc-a", new JsonArray(new JsonObject { ["path"] = "x", ["fsmStates"] = new JsonObject() }), ["__none__=__none__"]).GetAwaiter().GetResult();
        Check(gNone.FsmListCalls == 0, "end FSM: bosses without an end FSM cause no fsm/list traffic");
        Check(HarnessCli.Scenario.JsonPath.TrySelect(JsonNode.Parse("{\"result\":{\"entities\":[{\"fsmStates\":{\"Death Control\":\"Death Hit V2\"}}]}}"), "result.entities[?fsmStates.Death Control=Death Hit V2]", out var hit) && hit != null
              && !HarnessCli.Scenario.JsonPath.TrySelect(JsonNode.Parse("{\"result\":{\"entities\":[{\"fsmStates\":{\"Death Control\":\"Can Die\"}}]}}"), "result.entities[?fsmStates.Death Control=Death Hit V2]", out _),
            "finisher: flow path filter on another FSM of the entity ('fsmStates.Death Control') works");
        var bosses = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "bosses.json")))!["bosses"]!.AsArray();
        var bel = bosses.First(b => (string?) b!["id"] == "belleater")!;
        var dc = bel["defeatCriteria"]!;
        Check((bool?) dc["finisher"] == true && (string?) dc["defeatFsm"] == "Death Control=Death Hit V2" && (string?) dc["endFsmState"] == "Bell Best Appear" && (bool?) dc["hpZeroOnOther"] == true && (string?) bel["partners"]?[0] == "Giant Centipede Butt" && (bool?) dc["partnerDyingIsDead"] == true,
            "belleater data: finisher, end signal Death Hit V2 / Centipede Control 'Bell Best Appear', client judged by hp<=0, the Butt is a partner whose hp<=0 + dying counts as dead (s29)");
    }

    private static void TrobbioChecks() {
        var bosses = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "bosses.json")))!["bosses"]!.AsArray();
        var dc = bosses.First(b => (string?) b!["id"] == "trobbio")!["defeatCriteria"];
        Check((string?) dc?["controlState"] == "Fanning" && (bool?) dc?["noDeathEvent"] == true && (bool?) dc?["hpZeroOnOther"] == true,
            "trobbio data: end state 'Fanning' (object never isDead, no death event, clone judged by hp<=0; the defeated flag stays required on both players)");
        Check(Unstick.Done(new JsonArray(new JsonObject { ["isDead"] = false, ["controlState"] = "Fanning" }), new HashSet<string> { "Fanning" }, out _),
            "trobbio: a boss in its end state 'Fanning' needs no unstick events (ZERO HP / STUN / ENTER replayed its whole death)");
    }

    /// <summary>Phantom like: Control cycles; 'Parry Ready' lasts 1.5 s and only a QuickCast press inside it ends the fight; Death Control 'Ready' needs blocked hits to advance the phases.</summary>
    private sealed class Phantom : IHarnessBackend {
        public int Reads, Presses, Nudges;
        public bool Ended;
        private readonly DateTime _t0 = DateTime.UtcNow;
        private double Sec => (DateTime.UtcNow - _t0).TotalSeconds;
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        // after 3 blocked hits the Control FSM reaches 'Parry Ready' for 0.5 s (scaled-down window) and ends only when a press landed inside it
        private double? _readyAt;
        private string Ctl() {
            if (Ended) return "Cross Slash";
            if (Nudges >= 3 && _readyAt == null) _readyAt = Sec;
            if (_readyAt != null && Sec - _readyAt < 0.5) return "Parry Ready";
            return _readyAt != null ? "Parry Swipe" : "Clash Cutscene";
        }
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            if (command == "entities") {
                Reads++;
                if (Ended) { res["entities"] = new JsonArray(); return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res }); } // the fight is over: the boss is gone
                res["entities"] = new JsonArray(new JsonObject { ["name"] = "Phantom", ["path"] = "Boss Scene/Phantom", ["isDead"] = false, ["active"] = true, ["dying"] = true, ["hp"] = -16, ["invincible"] = true, ["controlState"] = Ctl() });
            } else if (command == "fsm/list") {
                res["fsms"] = new JsonArray(new JsonObject { ["path"] = "Boss Scene/Phantom", ["fsmName"] = "Control", ["activeState"] = Ctl() },
                    new JsonObject { ["path"] = "Boss Scene/Phantom", ["fsmName"] = "Death Control", ["activeState"] = "Ready" });
            } else if (command == "input") { Presses++; if (Ctl() == "Parry Ready") Ended = true; }
            else if (command == "entities/damage") { Nudges++; if ((bool?) args?["ignoreInvulnerable"] != false) throw new Exception("nudge must be a normal (blocked) hit"); }
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    private static void ParryChecks() {
        var spec = new Parry.Spec("Parry Ready", NudgeGapMs: 50);
        var look = new Parry.Look(false, true, true, "Clash Cutscene", "Ready");
        Check(Parry.Decide(look, spec, 0, 0, null, null) == "nudge" && Parry.Decide(look, spec, 0, 6, null, null) == "wait" && Parry.Decide(look, spec, 0, 0, null, 10) == "wait"
              && Parry.Decide(look with { Control = "Parry Ready" }, spec, 0, 0, null, null) == "press" && Parry.Decide(look with { Control = "Parry Ready" }, spec, 1, 0, 200, null) == "wait"
              && Parry.Decide(look with { Control = "Parry Ready" }, spec, 1, 0, 1200, null) == "press" && Parry.Decide(look with { Done = true }, spec, 0, 0, null, null) == "done"
              && Parry.Decide(look with { Invincible = false }, spec, 0, 0, null, null) == "wait",
            "parry: press at once in 'Parry Ready' (retry only after a second), blocked hits only while dying + invincible + Death Control 'Ready' (bounded, gap), done when the boss is gone/in an end state");
        var g = new Phantom();
        var r = Parry.Run(g, "pc-a", "pc-a", "Phantom", spec, new HashSet<string>(), 6000, _ => { }, CancellationToken.None, 20).GetAwaiter().GetResult();
        Check((string?) r["outcome"] == "done" && g.Ended && g.Nudges == 3 && g.Presses >= 1, $"parry run: 3 blocked hits, then QuickCast injected inside the 'Parry Ready' window ends the sequence ({g.Presses} press(es), {g.Nudges} hits): {r["summary"]}");
        var ph = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "bosses.json")))!["bosses"]!.AsArray().First(b => (string?) b!["id"] == "phantom")!["defeatCriteria"]!["parry"];
        var flowTxt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "flows", "boss-defeat-shared.json"));
        Check((string?) ph?["state"] == "Parry Ready" && (string?) ph?["action"] == "QuickCast" && flowTxt.IndexOf("\"do\": \"parry\"", StringComparison.Ordinal) is var pi and > 0 && pi < flowTxt.IndexOf("\"do\": \"dyingPhase\"", StringComparison.Ordinal),
            "phantom data + flow: defeatCriteria.parry 'Parry Ready'/QuickCast; the parry step runs before the no-hit dying phase");
        var pd = Path.Combine(Path.GetTempPath(), "parry-plan-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            Console.SetOut(TextWriter.Null);
            PlanGen.Command(new Args(["boss-matrix", "--out", pd, "--bosses", Path.Combine(AppContext.BaseDirectory, "data", "bosses.json"), "--pairs", "pc-a:pc-a-2", "--no-bringup", "--bosses-only", "phantom,grandmothersilk", "--killers", "host"]));
        } finally { Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true }); }
        var plan = JsonNode.Parse(File.ReadAllText(pd))!;
        var defeat = (plan["steps"] as JsonArray)!.OfType<JsonObject>().First(x => (string?) x["flow"] == "boss-defeat-shared" && (string?) x["vars"]?["bossName"] == "Phantom");
        var silkStart = (plan["steps"] as JsonArray)!.OfType<JsonObject>().First(x => (string?) x["flow"] == "boss-start" && (string?) x["vars"]?["bossName"] == "Silk Boss");
        File.Delete(pd);
        Check((string?) defeat["vars"]!["parryState"] == "Parry Ready" && (string?) defeat["vars"]!["parryAction"] == "QuickCast" && (string?) silkStart["vars"]!["arenaX"] == "20" && (string?) silkStart["vars"]!["arenaMaxX"] == "43.5",
            "plan: phantom defeat carries parryState/parryAction; grandmothersilk start places both heroes at x 20 (within 16 x-units of the boss, arena check 12..43.5)");
    }

    private static void RequiredFlagOrderChecks() {
        var t = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "flows", "boss-start.json"));
        int At(string s) => t.IndexOf(s, StringComparison.Ordinal);
        var restore = At("PlayerData back to the fresh state");
        var record = At("record fresh PlayerData");
        var req = At("required flag ${param.reqFalse1} = false");
        var load = At("\"name\": \"${param.on}: load ${param.scene}");
        Check(restore > 0 && record > restore && req > record && load > req && At("required flag ${param.reqTrue1} = true") > record,
            "boss-start: requiredFlags are set AFTER the fresh-state restore/record and before the scene load (s27 firstsinner: the restore put hasSilkBomb back to true)");
    }

    private static void CorpseChecks() {
        var landed = CorpseRun((i, n) => i == "h" ? (10.0, 5.0) : (10.4 + n * 0.4, 5.0)); // 0.4 .. 1.2 units apart (s26 control: 0..1.7)
        Check(landed.Any(c => c.Name == "corpses" && c.Pass) && landed.Any(c => c.Name == "corpse displaced" && c.Pass), "corpses: a corpse that lands near the host's (0.4..1.2 units, looks at 0.3/0.8/1.5 s) passes both checks");
        var fell = CorpseRun((i, n) => i == "h" ? (10.0, 5.0) : (n switch { 0 => (13.0, 3.0), 1 => (22.0, -10.0), _ => (60.0, -60.0) })); // s26: 3, 25, 70 units
        var fd = fell.First(c => c.Name == "corpse displaced");
        Check(fell.First(c => c.Name == "corpses").Pass && !fd.Pass && fd.Detail.Contains("corpse displaced") && fd.Detail.Contains("units from the host's") && fd.Detail.Contains("0.3 s"),
            "corpses: a client corpse that falls away is 'corpse displaced' (count still ok), with the distance and the position at every look: " + fd.Detail[..Math.Min(150, fd.Detail.Length)]);
        var missing = CorpseRun((i, n) => i == "h" ? (10.0, 5.0) : null);
        Check(!missing.First(c => c.Name == "corpses").Pass && missing.All(c => c.Name != "corpse displaced"), "corpses: no corpse on the client stays the separate failure 'corpses' (no displacement check)");
        var none = CorpseRun((i, n) => null);
        Check(none.Count == 1 && none[0].Pass && none[0].Informational, "corpses: host leaves none -> informational, nothing else judged");
        var late = CorpseRun((i, n) => n < 2 ? null : (i == "h" ? (10.0, 5.0) : (10.5, 5.0)));
        Check(late.First(c => c.Name == "corpses").Pass, "corpses: a corpse that appears after the first looks is counted (new at any look)");
        Check(Corpses.DisplaceUnits == 4, "corpses: tolerance 4 units (s26: landed corpses 0..1.7 apart, falling ones 15+ at 0.8 s)");
    }

    private static void DyingChecks() {
        CorpseChecks();
        ProbeChecks();
        FinisherChecks();
        TrobbioChecks();
        RequiredFlagOrderChecks();
        ParryChecks();
        var death = new HashSet<string> { "Death Air", "Faked Death" };
        var vuln = new DyingPhase.Look(false, true, false, "Throw", -176);
        Check(DyingPhase.Decide(vuln, "Faked Death", false, 40000, null, 0, 3, 20000, 10000, death, 0) == "hit-resumed", "dying phase: dying, vulnerable, in a state outside the invincible death sequence -> hit again (multi-stage)");
        Check(DyingPhase.Decide(vuln, "Faked Death", false, 40000, 3000, 0, 3, 20000, 10000, death, 0) != "hit-resumed", "dying phase: the gap between hits is respected");
        Check(DyingPhase.Decide(vuln with { Invincible = true }, "Faked Death", false, 40000, null, 0, 3, 20000, 10000, death, 0) != "hit-resumed", "dying phase: never a resumed hit while invincible");
        Check(DyingPhase.Decide(vuln, "Faked Death", false, 40000, null, 0, 3, 20000, 10000, new HashSet<string>(), 0) != "hit-resumed", "dying phase: no invincible death sequence seen yet -> not 'resumed'");
        Check(DyingPhase.Decide(vuln, "Faked Death", false, 40000, null, 0, 3, 20000, 10000, death, 6) != "hit-resumed", "dying phase: resumed hits are bounded (2 x maxHits)");
        Check(DyingPhase.Decide(vuln with { State = "Death Air" }, "Death Air", false, 25000, null, 0, 3, 20000, 10000, death, 0) == "hit", "dying phase: the old rules still decide for a state of the death sequence (hit after the wait window)");
        Check(DyingPhase.Decide(new DyingPhase.Look(true, false, false, null), null, false, 1000, null, 0, 3, 20000, 10000, death, 0) == "done", "dying phase: dead/gone is done");
        var g = new MultiStage();
        var r = DyingPhase.Run(g, "pc-a", "pc-a", "Trobbio", JsonValue.Create(200), 1000, 100, 3, new HashSet<string>(), _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check(g.Hits.Count == 1 && (string?) r["outcome"] == "done" && ((JsonArray) r["hits"]!)[0]!["resumed"]!.GetValue<bool>() && ((string) r["summary"]!).Contains("invincible"),
            $"dying phase run: invincible death sequence ignored, hit once when the boss fights on in 'Throw', then dead; summary has hp/invincible time ({r["summary"]})");
        // poll trace
        var tr = PollTrace.FromStep(new JsonArray("result.entities[?isDead=false].hp", new JsonObject { ["name"] = "inv", ["path"] = "result.entities[?isDead=false].invincible" }));
        JsonNode Poll(int hp, bool inv) => JsonNode.Parse($"{{\"result\":{{\"entities\":[{{\"isDead\":false,\"hp\":{hp},\"invincible\":{(inv ? "true" : "false")}}}]}}}}")!;
        var c1 = tr.Add(0.0, Poll(786, true)); var c2 = tr.Add(0.7, Poll(786, true)); var c3 = tr.Add(1.4, Poll(586, true)); var c4 = tr.Add(2.1, Poll(586, false));
        Check(c1 && !c2 && c3 && c4 && tr.Polls == 4 && tr.Changes == 3 && tr.ToJson()[2]!.ToString() == "2.1s hp=586 inv=false" && tr.Summary().Contains("4 polls, 3 change(s)"), "poll trace: only changes are recorded (hp / invincible over time), with seconds and a summary");
        Check(!PollTrace.FromStep(null).Active && !PollTrace.FromStep(null).Add(0, Poll(1, true)), "poll trace: without a trace spec nothing is recorded");
    }

    public static int Run() {
        _failures = 0;
        DyingChecks();
        var tmp = Path.Combine(Path.GetTempPath(), "harness-engage-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        var oldOverride = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", tmp);
        try {
            var g = new Game { EngagesAfterReads = 3 };
            var r = Engage.Run(g, "pc-a", "Lace Boss1", "lace1", null, 20000, true, true, true, CancellationToken.None, 4000).GetAwaiter().GetResult();
            Check((bool?) r["engaged"] == true && (string?) r["method"] == "natural" && r["recipe"] == null && !g.Commands.Contains("hero/set") && !g.Commands.Contains("fsm/send"),
                "engage: a boss that leaves its state during the grace period counts as engaged, nothing is walked or sent, no recipe is written");
            Check(!Directory.Exists(Path.Combine(tmp, "recipes")) || Directory.GetFiles(Path.Combine(tmp, "recipes")).Length == 0, "engage: no recipe file is created or replaced when the fight engaged by itself");
            var g2 = new Game { EngagesOnHeroSet = true };
            var r2 = Engage.Run(g2, "pc-a", "Lace Boss1", "lace1", null, 20000, false, true, false, CancellationToken.None, 1000).GetAwaiter().GetResult();
            Check((bool?) r2["engaged"] == true && (string?) r2["method"] != "natural" && g2.Commands.Contains("hero/set"), "engage: a boss still idle after the grace period is walked to as before");
            Check(Engage.PickSceneHost("pc-a", "pc-a-2", false, true) == "pc-a-2" && Engage.PickSceneHost("pc-a", "pc-a-2", true, false) == "pc-a" && Engage.PickSceneHost("pc-a", "pc-a-2", null, null) == "pc-a"
                && Engage.PickSceneHost("pc-a", null, false, true) == "pc-a" && Engage.PickSceneHost("pc-a", "pc-a-2", false, false) == "pc-a",
                "engage: the scene host (the other game when it is the host) is the instance the fight is judged on");
        } catch (Exception e) {
            Check(false, "engage selftest threw " + e);
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", oldOverride);
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }

        return _failures;
    }
}
