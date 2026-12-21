using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>
/// Selftest of the boss defeat decisions fixed in s30 (from the s29 live findings): a boss in its defeat state / with the defeat flag is never hit any more (parry, dying phase, unstick),
/// the partner rule (hp&lt;=0 and dying counts as dead when the boss data says so), exact name selection of the end FSM, the kill order, and the generated plan vars of the changed bosses.
/// </summary>
internal static class DefeatSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    /// <summary>A defeated Phantom: Control 'Get Control' (the end state), hp&lt;0, dying, invincible, Death Control 'Ready' (so the old nudge rule WOULD hit). Counts every hit and press.</summary>
    private sealed class Defeated : IHarnessBackend {
        public int Hits, Presses, FsmCalls, FlagReads;
        public string Control = "Get Control";
        public bool Invincible = true;
        public double FlagAfterSec = double.MaxValue; // the defeat flag turns true this many seconds after the start
        private readonly DateTime _t0 = DateTime.UtcNow;
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            switch (command) {
                case "entities":
                    res["entities"] = new JsonArray(new JsonObject { ["name"] = "Phantom", ["path"] = "Boss Scene/Phantom", ["isDead"] = false, ["active"] = true, ["dying"] = true, ["hp"] = -95, ["initHp"] = 600, ["invincible"] = Invincible, ["controlState"] = Control,
                        ["fsmStates"] = new JsonObject { ["Control"] = Control } });
                    break;
                case "fsm/list":
                    FsmCalls++;
                    res["fsms"] = new JsonArray(new JsonObject { ["path"] = "Boss Scene/Phantom", ["fsmName"] = "Control", ["activeState"] = Control }, new JsonObject { ["path"] = "Boss Scene/Phantom", ["fsmName"] = "Death Control", ["activeState"] = "Ready" });
                    break;
                case "playerdata/get":
                    FlagReads++;
                    res["values"] = new JsonObject { ["defeatedPhantom"] = (DateTime.UtcNow - _t0).TotalSeconds >= FlagAfterSec };
                    break;
                case "input": Presses++; break;
                case "entities/damage": Hits++; break;
            }

            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    internal static int Run() {
        _failures = 0;
        Console.WriteLine("-- boss defeat decisions (s30)");
        GuardChecks();
        PlanChecks();
        FlowChecks();
        return _failures;
    }

    private static void GuardChecks() {
        var spec = new Parry.Spec("Parry Ready", NudgeGapMs: 20);
        var ends = new HashSet<string> { "Get Control" };
        // control (the s29 bug): defeat state NOT configured -> the nudge rule hits the already defeated boss (this is what restarted the fight)
        var old = new Defeated();
        var r0 = Parry.Run(old, "pc-a", "pc-a", "Phantom", spec, new HashSet<string>(), 700, _ => { }, CancellationToken.None, 20).GetAwaiter().GetResult();
        Check(old.Hits > 0 && (string?) r0["outcome"] == "timeout", $"control: without a configured defeat state the parry step hits a defeated boss and runs to its timeout ({old.Hits} hit(s)): the s29 phantom failure");
        // fix: defeat state configured -> done at once, nothing hit, nothing pressed
        var g = new Defeated();
        var r1 = Parry.Run(g, "pc-a", "pc-a", "Phantom", spec, ends, 5000, _ => { }, CancellationToken.None, 20).GetAwaiter().GetResult();
        Check((string?) r1["outcome"] == "done" && g.Hits == 0 && g.Presses == 0, $"parry: a boss already in its defeat state 'Get Control' ends the step, no hit, no press ({r1["summary"]})");
        var d1 = DyingPhase.Run(new Defeated(), "pc-a", "pc-a", "Phantom", JsonValue.Create(30), 0, 20, 3, new HashSet<string>(), _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        var dOld = new Defeated { Invincible = false };
        var d0 = DyingPhase.Run(dOld, "pc-a", "pc-a", "Phantom", JsonValue.Create(30), 0, 20, 3, new HashSet<string>(), _ => { }, CancellationToken.None, finisher: true).GetAwaiter().GetResult();
        Check(dOld.Hits > 0, "control: a dying phase without a configured defeat state (finisher) hits the defeated boss");
        var gd = new Defeated { Invincible = false };
        var d2 = DyingPhase.Run(gd, "pc-a", "pc-a", "Phantom", JsonValue.Create(30), 0, 20, 3, ends, _ => { }, CancellationToken.None, finisher: true).GetAwaiter().GetResult();
        var gd2 = new Defeated { Invincible = false };
        var d3 = DyingPhase.Run(gd2, "pc-a", "pc-a", "Phantom", JsonValue.Create(30), 0, 20, 3, ends, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        Check((string?) d2["outcome"] == "done" && gd.Hits == 0 && (string?) d3["outcome"] == "done" && gd2.Hits == 0, "dying phase (plain and finisher): a boss in its defeat state is never hit");

        // the Done decision wins over every hit rule, in both steps
        var dl = new DyingPhase.Look(true, true, false, "Get Control", -95);
        Check(new[] { false, true }.All(f => DyingPhase.Decide(dl, "Get Control", false, 100000, null, 0, 40, 0, 500, new HashSet<string> { "Death Hit" }, 0, f) == "done"), "dying phase decision: defeat state reached = done, also for a boss that 'resumed' and in finisher mode");
        Check(Parry.Decide(new Parry.Look(true, true, true, "Parry Ready", "Ready"), spec, 0, 0, null, null) == "done", "parry decision: defeat state reached = done even inside the 'Parry Ready' window or the nudge state");

        // defeat FLAG ends the parry step although no defeat state is configured; a flag that was already true is no signal
        var f1 = new Defeated { Control = "Clash Cutscene", FlagAfterSec = 0.25 };
        var pf = DefeatGuard.Build(f1, "pc-a", "defeatedPhantom", null, null)!;
        var r2 = Parry.Run(f1, "pc-a", "pc-a", "Phantom", spec with { NudgeHits = 100 }, new HashSet<string>(), 6000, _ => { }, CancellationToken.None, 20, pf).GetAwaiter().GetResult();
        Check((string?) r2["outcome"] == "done" && f1.Hits < 100, $"parry: the defeat flag turning true ends the step (even without a defeat state; {f1.Hits} blocked hit(s) before it)");
        var w = new DefeatGuard.FlagWatch();
        Check(!w.Update(false) && w.Update(true) && !new DefeatGuard.FlagWatch().Update(true) && !new DefeatGuard.FlagWatch().Update(null), "flag watch: not-true then true is the signal; a flag already true at the first look (left over) or unreadable is not");
        Check(DefeatGuard.Build(f1, "pc-a", null, null, null) == null && DefeatGuard.Build(f1, "pc-a", "__none__", "", "x") == null && DefeatGuard.Build(f1, "pc-a", null, "Centipede Control", "Bell Best Appear") != null, "defeat guard: built only when a flag or a scene end FSM is configured");
        // scene end FSM (belleater): reached = the dying phase of any part stops hitting
        var s1 = new Defeated { Control = "Bell Best Appear" };
        s1.Control = "Attack"; // the boss itself is alive; the SCENE logic row says 'Bell Best Appear'
        var guard = DefeatGuard.Build(new SceneEnd(), "pc-a", null, "Centipede Control", "Bell Best Appear")!;
        var sc = new SceneEnd();
        var d4 = DyingPhase.Run(sc, "pc-a", "pc-a", "Giant Centipede Butt", JsonValue.Create(30), 0, 20, 40, new HashSet<string>(), _ => { }, CancellationToken.None, false, null, DefeatGuard.Build(sc, "pc-a", null, "Centipede Control", "Bell Best Appear")).GetAwaiter().GetResult();
        Check((string?) d4["outcome"] == "done" && sc.Hits == 0 && guard != null, "dying phase: the scene end FSM 'Bell Best Appear' stops the hits on a still living part");
        var u = Unstick.Run(sc, "pc-a", "Giant Centipede Butt", 100, 12, new HashSet<string>(), CancellationToken.None, null, DefeatGuard.Build(sc, "pc-a", null, "Centipede Control", "Bell Best Appear")).GetAwaiter().GetResult();
        Check((bool?) u["needed"] == false && sc.Sends == 0, "unstick: nothing is sent once the scene end FSM is reached");

        // exact name selection: the last path segment equals the name
        var rx = new System.Text.RegularExpressions.Regex(DefeatGuard.ExactNameMatch("Silk Boss"), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Check(rx.IsMatch("Boss Scene/Silk Boss") && rx.IsMatch("Silk Boss") && !rx.IsMatch("Boss Scene/Strand Patterns/Pattern 1/Silk Boss WebStrand (7)") && !rx.IsMatch("Boss Scene/Silk Boss(Clone)"),
            "exact name selection: 'Silk Boss' selects Boss Scene/Silk Boss, not 'Silk Boss WebStrand (7)' or a clone");
        Check(new System.Text.RegularExpressions.Regex(DefeatGuard.ExactNameMatch("Thing (1)")).IsMatch("A/Thing (1)") && !new System.Text.RegularExpressions.Regex(DefeatGuard.ExactNameMatch("Thing (1)")).IsMatch("A/Thing 1"), "exact name selection escapes regex characters in the name");
        Check(DefeatGuard.FsmRowsInState(JsonNode.Parse("[{\"fsmName\":\"Phase Control\",\"activeState\":\"Disappear\"}]")!.AsArray(), "Disappear") && !DefeatGuard.FsmRowsInState(new JsonArray(), "Disappear") && !DefeatGuard.FsmRowsInState(null, "x"), "end FSM rows: state reached / not reached / no rows");
        _ = d1; _ = d0; _ = s1;
    }

    /// <summary>A scene whose end logic 'Centipede Control' sits in 'Bell Best Appear' while the part is still alive and dying; counts hits and unstick events.</summary>
    private sealed class SceneEnd : IHarnessBackend {
        public int Hits, Sends;
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            if (command == "entities") res["entities"] = new JsonArray(new JsonObject { ["name"] = "Giant Centipede Butt", ["path"] = "Boss Scene/Giant Centipede Butt", ["isDead"] = false, ["active"] = true, ["dying"] = true, ["hp"] = 0, ["initHp"] = 700, ["invincible"] = false, ["controlState"] = "Stay Away", ["fsmStates"] = new JsonObject { ["Control"] = "Stay Away" } });
            else if (command == "fsm/list") res["fsms"] = new JsonArray(new JsonObject { ["path"] = "Boss Scene/Centipede Control", ["fsmName"] = "Control", ["activeState"] = "Bell Best Appear" }, new JsonObject { ["path"] = "Boss Scene/Giant Centipede Butt", ["fsmName"] = "Control", ["activeState"] = "Stay Away", ["transitions"] = new JsonArray("ZERO HP -> Die") });
            else if (command == "entities/damage") Hits++;
            else if (command == "fsm/send") Sends++;
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    private static JsonObject? Defeat(JsonNode plan, string id, string killer = "host") =>
        (plan["steps"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => (string?) x["id"] == $"boss-{id}-{killer}-defeat");

    private static void PlanChecks() {
        var bosses = Path.Combine(AppContext.BaseDirectory, "data", "bosses.json");
        var pd = Path.Combine(Path.GetTempPath(), "defeat-plan-" + Guid.NewGuid().ToString("N") + ".json");
        try {
            Console.SetOut(TextWriter.Null);
            PlanGen.Command(new Args(["boss-matrix", "--out", pd, "--bosses", bosses, "--pairs", "pc-a:pc-a-2", "--no-bringup", "--include-guesses", "--include-no-arena", "--include-slow", "--ignore-prefer-scene-host", "--tier", "full", "--killers", "host",
                "--bosses-only", "phantom,grandmothersilk,belleater,forebrothers,groal,savagebeastfly-marrow,unravelled,trobbio,voltvyrm", "--ledger", pd + ".ledger"]));
        } finally { Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true }); }
        var plan = JsonNode.Parse(File.ReadAllText(pd))!;
        File.Delete(pd);
        JsonObject? V(string id) => Defeat(plan, id)?["vars"] as JsonObject;
        string? S(string id, string k) => V(id)?[k]?.ToString();
        Check(S("phantom", "defeatState") == "Get Control" && S("phantom", "deathEvents") == "false" && S("phantom", "hpZeroOnOther") == "true" && S("phantom", "parryState") == "Parry Ready", "plan phantom: defeatState 'Get Control', deathEvents false, hpZeroOnOther true, parry kept");
        Check(S("grandmothersilk", "damage") == "5000" && S("grandmothersilk", "damagePct") == "0" && S("grandmothersilk", "finisher") == "true" && S("grandmothersilk", "dyingWaitMs") == "0" && S("grandmothersilk", "dyingGapMs") == "1500" && S("grandmothersilk", "dyingHits") == "60"
              && S("grandmothersilk", "defeatFsmKey2") == "Phase Control" && S("grandmothersilk", "defeatFsmState") == "Disappear" && S("grandmothersilk", "deathEvents") == "false" && S("grandmothersilk", "hpZeroOnOther") == "true", "plan grandmothersilk: recommended values (overkill 5000, finisher every 1500 ms, end FSM Phase Control=Disappear)");
        Check(S("grandmothersilk", "defeatFsmMatch") == "(^|/)Silk Boss$", "plan grandmothersilk: the end FSM is selected by exact object name '(^|/)Silk Boss$' (not the substring 'Silk Boss')");
        Check(S("belleater", "partnerName") == "Giant Centipede Butt" && S("belleater", "partnerDyingDead") == "true" && S("belleater", "endFsmMatch") == "Centipede Control" && S("belleater", "endFsmState") == "Bell Best Appear" && S("belleater", "hpZeroOnOther") == "true", "plan belleater: partner Giant Centipede Butt (hp<=0 + dying counts as dead), scene end FSM kept, clone judged by hp<=0");
        Check(S("forebrothers", "bossName") == "Dock Guard Slasher" && S("forebrothers", "partnerName") == "Dock Guard Thrower" && S("forebrothers", "deathEvents") == "false", "plan forebrothers: Slasher first, then the Thrower (never the Thrower first), no death events");
        var fbStart = (plan["steps"] as JsonArray)!.OfType<JsonObject>().First(x => (string?) x["id"] == "boss-forebrothers-host-start");
        Check((string?) fbStart["vars"]?["bossName"] == "Dock Guard Thrower", "plan forebrothers: boss-start stays on the Thrower");
        Check(S("groal", "defeatState") == "End Battle", "plan groal: 'End Battle' is a defeat state");
        var mar = (plan["steps"] as JsonArray)!.OfType<JsonObject>().First(x => (string?) x["id"] == "boss-savagebeastfly-marrow-host-start");
        Check(S("savagebeastfly-marrow", "defeatedFlag") == "defeatedBoneFlyerGiantGolemScene" && (string?) mar["vars"]?["defeatedFlag"] == "defeatedBoneFlyerGiantGolemScene" && S("savagebeastfly-marrow", "finisher") == "true" && S("savagebeastfly-marrow", "dyingWaitMs") == "0" && S("savagebeastfly-marrow", "dyingGapMs") == "1000",
            "plan savagebeastfly-marrow: flag defeatedBoneFlyerGiantGolemScene, the dying phase hits repeatedly (finisher, 1 s gap) until it is dead; start recipe untouched");
        // unchanged bosses carry none of the new vars
        Check(new[] { "trobbio", "voltvyrm", "unravelled" }.All(i => V(i) != null && V(i)!["partnerDyingDead"] == null && V(i)!["defeatFsmMatch"] == null) && S("trobbio", "defeatState") == "Fanning" && S("unravelled", "defeatState") == null,
            "plan: unchanged bosses (trobbio, voltvyrm, unravelled: no end state in the data) get none of the new vars");
    }

    private static void FlowChecks() {
        var flowTxt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "flows", "boss-defeat-shared.json"));
        // partner rule: the real-object partner wait accepts 'dying' only when partnerDyingDead=true; the entity filter is evaluated by the flow's own JSON path engine
        var alive = JsonNode.Parse("{\"result\":{\"entities\":[{\"isDead\":false,\"dying\":true,\"hp\":0},{\"isDead\":false,\"dying\":false}]}}");
        var onlyDying = JsonNode.Parse("{\"result\":{\"entities\":[{\"isDead\":false,\"dying\":true,\"hp\":0}]}}");
        Check(flowTxt.Split("result.entities[?dying=${param.partnerDyingDead}]").Length == 4 && flowTxt.Contains("\"partnerDyingDead\": \"__none__\""), "flow: all 3 partner real-object waits accept hp<=0 + dying only through partnerDyingDead (default __none__ = old behaviour)");
        Check(HarnessCli.Scenario.JsonPath.TrySelect(onlyDying, "result.entities[?dying=true]", out var h1) && h1 != null && !HarnessCli.Scenario.JsonPath.TrySelect(onlyDying, "result.entities[?dying=__none__]", out _) && !HarnessCli.Scenario.JsonPath.TrySelect(JsonNode.Parse("{\"result\":{\"entities\":[{\"isDead\":false,\"dying\":false}]}}"), "result.entities[?dying=true]", out _) && alive != null,
            "partner rule: a living partner with dying=true matches partnerDyingDead=true, never with the default; a non-dying partner never matches");
        // defeatFsm check: skipped when endFsmMatch is set, selected by match (exact name) when defeatFsmMatch is given
        Check(flowTxt.Contains("\"args\": { \"match\": \"${param.defeatFsmMatch}\", \"fsm\": \"${param.defeatFsmKey2}\"") && flowTxt.Split("{ \"left\": \"${param.endFsmMatch}\", \"op\": \"falsy\" }").Length == 3,
            "flow: the defeatFsm wait selects the boss by exact path match and both variants are skipped when endFsmMatch is set");
        // every hitting step knows the scene end / the flag
        var parryAt = flowTxt.IndexOf("\"do\": \"parry\"", StringComparison.Ordinal);
        var parryStep = flowTxt[parryAt..flowTxt.IndexOf("Phase 1b", parryAt, StringComparison.Ordinal)];
        Check(parryStep.Contains("\"flag\": \"${param.defeatedFlag}\"") && parryStep.Contains("\"endFsmMatch\""), "flow: the parry step ends on the defeat flag or the scene end state");
        Check(flowTxt.Split("\"endFsmMatch\": \"${param.endFsmMatch}\"").Length - 1 >= 7, "flow: parry, every dying phase (boss, 3 partners, again) and the unstick get the scene end signal");
    }
}
