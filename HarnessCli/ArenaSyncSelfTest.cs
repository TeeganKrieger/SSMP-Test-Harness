using System.Text.Json.Nodes;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Selftests of the arena comparison (Flows/ArenaSync.cs), the gate states, the opening lock and the load guard.</summary>
internal static class ArenaSyncSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private static JsonNode State(bool closed, double heroX, bool started = true, bool completed = false, string corpses = "[]") => JsonNode.Parse(
        $$$"""
          {"scene":"Tut_03","hero":{"x":{{{heroX}}},"y":5},"gates":[],"corpses":{{{corpses}}},
           "battleScenes":[{"path":"Battle Scene","started":{{{(started ? "true" : "false")}}},"completed":{{{(completed ? "true" : "false")}}},"currentWave":0,
             "trigger":{"enabled":false,"bounds":{"minX":10,"maxX":30,"minY":0,"maxY":12}},"camLocks":{"active":{{{(closed ? "true" : "false")}}},"bounds":[]},
             "gates":[{"path":"Battle Scene/Gates/Gate","x":9,"y":5,"state":"{{{(closed ? "Closed" : "Opened")}}}","closed":{{{(closed ? "true" : "false")}}}}]}]}
          """)!;

    private static bool Door(ArenaSync.Result r) => r.Diffs.Any(d => d.Key.StartsWith("gate|"));

    public static int Run() {
        _failures = 0;
        Check(GateStates.Closed("Close 2") == true && GateStates.Closed("Double Close") == true && GateStates.Closed("Closed") == true && GateStates.Closed("Opened") == false &&
              GateStates.Closed("Finish Open") == false && GateStates.Closed("Destroy") == false && GateStates.Closed("Idle") == null, "gate states: closed/open/unknown from the FSM state name");
        Check(OpeningLock.Holds("Tut_01", true, false) && !OpeningLock.Holds("Tut_01", true, true) && !OpeningLock.Holds("Tut_01", false, false) && !OpeningLock.Holds("Tut_03", true, false) &&
              !OpeningLock.Holds("Tut_01", true, false, atBench: true), "opening lock: only Tut_01 with control relinquished and no input");
        Check(TransitionGuardPolicy.Blocked(false, false, false, false, false) == null, "load guard: a living hero with no transition may load");
        Check(TransitionGuardPolicy.Blocked(true, false, false, false, true)?.Code == "hero_dead" && TransitionGuardPolicy.Blocked(false, true, false, false, false)?.Code == "hero_dead" &&
              TransitionGuardPolicy.Blocked(false, false, false, true, false)?.Code == "hero_dead", "load guard: dead, hazard death and respawning block with hero_dead");
        Check(TransitionGuardPolicy.Blocked(false, false, false, false, true)?.Code == "busy" && TransitionGuardPolicy.Blocked(false, false, false, false, true, includeTransition: false) == null,
            "load guard: a transition blocks loads, not the tools that rescue one");

        var r = ArenaSync.Compare(State(true, 20), State(false, 20), "h", "c", false, false);
        Check(Door(r) && r.HostInside == true && r.ClientInside == true, "arena sync: both inside, door closed on the host only -> difference");
        r = ArenaSync.Compare(State(true, 20), State(false, 2), "h", "c", false, false);
        Check(!Door(r) && r.ClientInside == false && r.Skipped.Count == 1, "arena sync: client outside the arena -> its open door is not a difference during the fight");
        Check(Door(ArenaSync.Compare(State(false, 20), State(true, 2), "h", "c", true, false)), "arena sync: after the defeat doors count wherever the heroes are");
        Check(Door(ArenaSync.Compare(State(false, 2, false, true), State(true, 2), "h", "c", false, false)), "arena sync: a completed battle counts as ended");
        Check(ArenaSync.Compare(State(true, 20), State(true, 20), "h", "c", false, true).Diffs.Count == 0, "arena sync: same state -> nothing");
        Check(ArenaSync.Compare(State(true, 20), State(true, 20, false), "h", "c", false, false).Diffs.Any(d => d.Key.StartsWith("started|")), "arena sync: battle started on one side only");

        string Corpse(string name, bool playing, double x) => $$$"""[{"name":"{{{name}}}","x":{{{x}}},"y":1,"clip":"Death","playing":{{{(playing ? "true" : "false")}}}}]""";
        var a = State(false, 20, true, true, Corpse("Corpse Boss(Clone)", false, 15));
        r = ArenaSync.Compare(a, State(false, 20, true, true, Corpse("Corpse Boss", true, 15)), "h", "c", true, true);
        Check(r.Diffs.Count == 1 && r.Diffs[0].Key.StartsWith("corpse-anim|"), "arena sync: corpse still animating on the client");
        r = ArenaSync.Compare(a, State(false, 20, true, true), "h", "c", true, true);
        Check(r.Diffs.Count == 1 && r.Diffs[0].Key.StartsWith("corpse-count|"), "arena sync: corpse on one side only");
        var apart = ArenaSync.Compare(a, State(false, 20, true, true, Corpse("Corpse Boss", false, 18.5)), "h", "c", true, true);
        Check(apart.Diffs.Count == 0 && apart.Info.Single() == "corpse/body 'Corpse Boss': 3.5 units apart, (15,1) on h, (18.5,1) on c" &&
              ArenaSync.Compare(a, State(false, 20, true, true, Corpse("Corpse Boss", false, 17.5)), "h", "c", true, true).Info.Count == 0,
            "arena sync: a body more than 3 units apart is information: " + string.Join("", apart.Info));

        Check(ArenaSync.Compare(a, State(false, 20, true, true, Corpse("Corpse Boss", false, 25)), "h", "c", true, true).Diffs.Single().Key.StartsWith("corpse-pos|"),
            "arena sync: a body 10 units apart is a fault");

        string Body(string name, string extra) => $$$"""[{"name":"{{{name}}}","x":15,"y":1,"clip":"Fly","playing":false{{{extra}}}}]""";
        ArenaSync.Result Against(string bodies) => ArenaSync.Compare(State(false, 20, true, true, bodies), State(false, 20, true, true), "h", "c", true, true);
        Check(Against(Body("Corpse Shot", ",\"drawn\":false")).Diffs.Count == 0 && Against(Body("Corpses", "")).Diffs.Count == 0 && Against(Body("Corpse Projectiles", "")).Diffs.Count == 0 &&
              Against(Body("Corpse Boss", ",\"drawn\":true")).Diffs.Single().Text == "corpse/body 'Corpse Boss': 1 on h ((15,1), 6 units from the player), 0 on c",
            "arena sync: only drawn bodies count; an old plugin's holders are left out: " + Against(Body("Corpse Boss", ",\"drawn\":true")).Diffs.Single().Text);
        Check(FightRules.MarkOffScreen(["corpse/body 'x': y", "door z"], ["pc-a"]).SequenceEqual(["corpse/body 'x': y (kill off screen on pc-a)", "door z"]),
            "arena sync: a kill off screen is said");
        var first = ArenaSync.Compare(State(true, 20), State(false, 20), "h", "c", false, false);
        Check(ArenaSync.Lasting(first, ArenaSync.Compare(State(true, 20), State(true, 20), "h", "c", false, false)).Count == 0 && ArenaSync.Lasting(first, first).Count == first.Diffs.Count,
            "arena sync: only differences of both looks count (a closing door is not one)");

        // watch: reported after more than 5 s, not before; gone when the door follows
        var w = new WatchEngine(new WatchConfig { SettleSec = 0 }, "h", "c");
        var st = StatusObs.From(JsonNode.Parse("""{"ok":true,"result":{"game":{"gameState":"PLAYING","scene":"Tut_03","isInSceneTransition":false},"ssmp":{"present":true,"connected":true}}}""")!.AsObject());
        List<Note> Poll(double t, bool clientClosed) {
            var notes = w.OnStatus(t, st, st);
            notes.AddRange(w.OnArena(t, State(true, 20).AsObject(), State(clientClosed, 20).AsObject()));
            return notes;
        }

        Poll(0, true);
        Poll(1, true);
        var early = Poll(10, false).Concat(Poll(13, false)).ToList();
        var late = Poll(16, false);
        Check(w.Gate == Gate.Ready && !early.Any(n => n.Text.StartsWith("arena")) && late.Any(n => n.Text.StartsWith("arena") && n.Level == Level.Look),
            "watch: an arena difference is reported only once it lasted over 5 s");

        var mh = ManualSession.BothReady(
            JsonNode.Parse("""{"game":{"gameState":"PLAYING","scene":"Tut_01"},"hero":{"controlRelinquished":true,"acceptingInput":false}}"""),
            JsonNode.Parse("""{"game":{"gameState":"PLAYING","scene":"Tut_01"},"hero":{"controlRelinquished":false,"acceptingInput":true}}"""), out _);
        var mc = ManualSession.BothReady(
            JsonNode.Parse("""{"game":{"gameState":"PLAYING","scene":"Tut_01"},"hero":{"controlRelinquished":false,"acceptingInput":true}}"""),
            JsonNode.Parse("""{"game":{"gameState":"PLAYING","scene":"Tut_01"},"hero":{"controlRelinquished":true,"acceptingInput":false}}"""), out _);
        Check(mh && !mc, "manual-session: the host may stay in the opening lock, the companion may not");
        Check(ManualSession.UpVars("a", "b", 3, 4, "1", "", "", false)["hostBind"] == "player", "manual-session: the host's Bind is left to the person");
        return _failures;
    }
}
