using System.Text.Json.Nodes;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftest of the live sync watch (Flows/Watch*.cs): delay, late joins, scene changes, pauses, revived enemies, restarts, effect pairs, world flags, frame rate and the report. Made-up data, no game.</summary>
internal static class WatchSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    // ---- fake game data ----
    private static JsonObject Ent(int id, string type = "Mossgrub", double x = 10, double y = 5, double hp = 10, bool active = true, bool dead = false, string role = "client", bool live = true, bool root = true, string? scene = null) =>
        new() {
            ["ssmpId"] = id, ["ssmpType"] = type, ["name"] = type + "(Clone)", ["active"] = active, ["isDead"] = dead, ["hp"] = hp, ["position"] = new JsonObject { ["x"] = x, ["y"] = y },
            ["ssmpRole"] = role, ["live"] = live, ["ssmpRoot"] = root, ["scene"] = scene
        };

    private static JsonObject Res(string scene, bool host, params JsonObject[] ents) =>
        new() { ["scene"] = scene, ["isSceneHost"] = host, ["entities"] = new JsonArray(ents.Select(e => (JsonNode) e).ToArray()), ["destroyed"] = new JsonArray() };

    private static StatusObs St(string scene = "Bone_01", string state = "PLAYING", bool paused = false, bool transition = false, bool connected = true, double fps = 60, string proc = "p", bool focused = true, bool ok = true) =>
        ok ? new StatusObs(true, scene, transition, state, paused, true, connected, null, proc, fps, fps - 5, 1, focused) : StatusObs.Down("timeout: no answer");

    /// <summary>Drives an engine with a fixed step like the runner does.</summary>
    private sealed class Sim {
        public readonly WatchEngine E;
        public double T;
        public readonly double Step;
        public readonly List<Note> Notes = new();
        public Sim(double step = 2, Action<WatchConfig>? edit = null) {
            var cfg = new WatchConfig { PollSec = step, SettleSec = 8 };
            edit?.Invoke(cfg);
            E = new WatchEngine(cfg, "host", "client");
            Step = step;
        }

        /// <summary>One poll: status of both, then entity lists when the engine wants them.</summary>
        public void Poll(JsonObject? hostEnts, JsonObject? clientEnts, StatusObs? h = null, StatusObs? c = null) {
            Notes.AddRange(E.OnStatus(T, h ?? St(), c ?? St()));
            if (E.WantEntities && hostEnts != null && clientEnts != null) Notes.AddRange(E.OnEntities(T, hostEnts, clientEnts));
            Notes.AddRange(E.Tick(T));
            T += Step;
        }

        public void Run(double seconds, Func<double, (JsonObject h, JsonObject c)> data, StatusObs? h = null, StatusObs? c = null) {
            var end = T + seconds;
            while (T < end) { var (a, b) = data(T); Poll(a, b, h, c); }
        }

        public FindingBook.Group? Group(string cat) => E.Book.Groups.Values.FirstOrDefault(g => g.Category == cat);
    }

    internal static int Run() {
        _failures = 0;
        Console.WriteLine("-- live sync watch");
        Normalize();
        Delay();
        Persistent();
        LateJoin();
        SceneChange();
        Pause();
        Revive();
        Position();
        Hp();
        Effects();
        ExceptionsAndEvents();
        World();
        Health();
        Restart();
        Report();
        Misc();
        EndToEnd();
        return _failures;
    }

    private static void Normalize() {
        var res = Res("Bone_01", false,
            Ent(1, hp: 20, active: false, role: "host", live: false),                // stale original
            Ent(1, hp: 7),                                                              // live clone
            Ent(2, root: false, hp: 99), Ent(2, hp: 5),                                  // sub-part and entity root
            Ent(3, active: false),                                                      // inactive alive: not there
            Ent(4, dead: true, active: false, hp: 0));                                  // dead
        res["entities"]!.AsArray().Add(new JsonObject { ["name"] = "Plain Enemy", ["active"] = true, ["hp"] = 3 }); // no ssmpId
        res["destroyed"]!.AsArray().Add(new JsonObject { ["ssmpId"] = 5, ["name"] = "Gone", ["scene"] = "Bone_01", ["destroyed"] = true, ["isDead"] = true, ["hp"] = 0 });
        res["destroyed"]!.AsArray().Add(new JsonObject { ["ssmpId"] = 6, ["name"] = "Gone alive", ["scene"] = "Bone_01", ["destroyed"] = true, ["hp"] = 4 });
        res["destroyed"]!.AsArray().Add(new JsonObject { ["ssmpId"] = 7, ["name"] = "Old scene", ["scene"] = "Other", ["destroyed"] = true, ["isDead"] = true });
        var s = WatchNormalize.Side(res);
        Check(s.Ents["1"].Hp == 7 && s.Ents["2"].Hp == 5, "normalize: the live copy and the entity root are used, not the stale original or a sub-part");
        Check(s.Ents["3"].Life == Life.Absent, "normalize: an inactive living copy counts as not there");
        Check(s.Ents["4"].Life == Life.Dead && s.Ents["5"].Life == Life.Dead && !s.Ents.ContainsKey("6") && !s.Ents.ContainsKey("7"), "normalize: dead and destroyed-dead are dead; destroyed-alive and other-scene leftovers are ignored");
        Check(s.Unregistered == 1, "normalize: objects without an SSMP id are counted, not compared");
    }

    private static void Delay() {
        // host kills at t=10, client follows 3 s later: network delay, not a finding
        var sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, role: "host", dead: t >= 10, hp: t >= 10 ? 0 : 10)), Res("Bone_01", false, Ent(1, dead: t >= 13, hp: t >= 13 ? 0 : 10))));
        Check(sim.E.Book.Groups.Count == 0 && sim.E.Transient().GetValueOrDefault("death") == 1, "delay: a death that reaches the client 3 s later is not reported, but counted as a short difference");
        // same with a 4 s hp lag and a position lag while moving
        sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, hp: t >= 10 ? 5 : 10, x: 10 + t)), Res("Bone_01", false, Ent(1, hp: t >= 14 ? 5 : 10, x: 10 + t - 1.5))));
        Check(sim.E.Book.Groups.Count == 0, "delay: hp lagging 4 s and position lagging 1.5 units while moving are not reported");
    }

    private static void Persistent() {
        var sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, role: "host", dead: t >= 10, hp: t >= 10 ? 0 : 10)), Res("Bone_01", false, Ent(1))));
        var g = sim.Group("death");
        Check(g is { Level: Level.Certain, Certain: 1 } && g.Ids.Count == 1 && g.Type == "Mossgrub" && g.Scene == "Bone_01", "persistent: an enemy dead on the host and alive on the client for 30 s is CERTAIN, grouped by type and scene");
        var first = sim.Notes.FirstOrDefault(n => n.Text.StartsWith("death"));
        Check(first is { Level: Level.Look } && sim.Notes.Any(n => n.Level == Level.Certain && n.Text.Contains("now certain")), "persistent: first a 'look' line after the short threshold, then one 'now certain' line (no repeats)");
        Check(sim.Notes.Count(n => n.Level >= Level.Look) == 2, "persistent: exactly two live lines for one problem");
        // many of the same type in one scene: one group, a count
        sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true), Ent(2, role: "host", dead: true), Ent(3, role: "host", dead: true)), Res("Bone_01", false, Ent(1), Ent(2), Ent(3))));
        g = sim.Group("death");
        Check(g != null && sim.E.Book.Groups.Count == 1 && g.Ids.Count == 3 && g.Certain == 3, "persistent: three enemies of one type give one group with a count of 3");
        // presence
        sim = new Sim();
        sim.Run(20, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false)));
        Check(sim.Group("presence") is { Level: Level.Look }, "persistent: active on the host only for 20 s is worth a look");
        sim.Run(20, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false)));
        Check(sim.Group("presence") is { Level: Level.Certain }, "persistent: active on the host only for 40 s is certain");
        // light mode (no dead list): killed on the host = no longer listed there, still alive on the client
        sim = new Sim();
        sim.Run(60, t => (t < 10 ? Res("Bone_01", true, Ent(1, role: "host")) : Res("Bone_01", true), Res("Bone_01", false, Ent(1))));
        Check(sim.Group("death") is { Level: Level.Certain } && sim.Group("presence") == null, "persistent: an enemy that was alive on the host and is no longer listed there, still alive on the client, is a death difference (light mode)");
        sim = new Sim();
        sim.Run(60, t => (Res("Bone_01", true, Ent(1, role: "host")), t < 10 ? Res("Bone_01", false, Ent(1)) : Res("Bone_01", false)));
        Check(sim.Group("death") is { Level: Level.Certain }, "persistent: gone on the client only (it was there) is reported too");
        sim = new Sim();
        sim.Run(40, t => (t < 10 ? Res("Bone_01", true, Ent(1, role: "host")) : Res("Bone_01", true), t < 13 ? Res("Bone_01", false, Ent(1)) : Res("Bone_01", false)));
        Check(sim.E.Book.Groups.Count == 0, "persistent: killed on the host, gone on the client 3 s later (light mode): no finding");
        // dead on one side, not listed on the other is agreement (corpse removed)
        sim = new Sim();
        sim.Run(30, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true, active: false)), Res("Bone_01", false)));
        Check(sim.E.Book.Groups.Count == 0, "persistent: dead on one side and gone on the other is not a difference");
        // special death (dying) on both sides agrees
        sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, hp: 0)), Res("Bone_01", false, Ent(1, hp: 0))));
        Check(sim.E.Book.Groups.Count == 0, "persistent: dying on both sides agrees");
    }

    private static void LateJoin() {
        var sim = new Sim();
        // host alone for 30 s, client in another scene
        sim.Run(30, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false)), c: St("Bone_02"));
        Check(sim.E.Gate == Gate.Apart && sim.E.EntitySamples == 0, "late join: players in different scenes are not compared and no entity list is fetched");
        // client arrives; its entities register after 12 s (late registration)
        var arrive = sim.T;
        sim.Run(12, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false)));
        Check(sim.E.Gate == Gate.Ready && sim.E.EntitySamples > 0, "late join: comparison starts after the settle time");
        var startedAt = sim.E.EntitySamples;
        sim.Run(10, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false, Ent(1))));
        Check(sim.E.Book.Groups.Count == 0 && startedAt > 0, "late join: enemies that register on the client within the settle plus presence time are never reported");
        Check(arrive > 0 && sim.E.TimeByGate.GetValueOrDefault(Gate.Apart) > 20, "late join: the time apart is accounted separately");
    }

    private static void SceneChange() {
        var sim = new Sim();
        // an unconfirmed difference (6 s) when the scene changes, then the same ids in a new scene
        sim.Run(12, t => (Res("Bone_01", true, Ent(5, role: "host", dead: true)), Res("Bone_01", false, Ent(5))));
        Check(sim.E.Book.Groups.Count == 0, "scene change: a 4 s old difference is not reported yet");
        sim.Run(6, t => (Res("Bone_02", true, Ent(5, "Other", role: "host")), Res("Bone_02", false, Ent(5, "Other"))), St("Bone_02"), St("Bone_02"));
        Check(sim.E.Book.Groups.Count == 0 && sim.E.Transient().GetValueOrDefault("death") >= 1, "scene change: the open difference ends at the change and the same id in the new scene starts clean");
        // a confirmed difference ends at the scene change and is reported as it was, once
        sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(5, role: "host", dead: true)), Res("Bone_01", false, Ent(5))));
        sim.Run(20, t => (Res("Bone_02", true, Ent(5, "Other", role: "host")), Res("Bone_02", false, Ent(5, "Other"))), St("Bone_02"), St("Bone_02"));
        var g = sim.Group("death");
        Check(g is { Resolved: 1, Certain: 1 } && sim.E.Book.Groups.Count == 1, "scene change: a reported difference stays in the report (resolved at the change) and does not leak into the new scene");
        // a changed scene between status and entities: the sample is dropped
        sim = new Sim();
        sim.Run(14, t => (Res("Bone_01", true), Res("Bone_01", false)));
        sim.Notes.AddRange(sim.E.OnStatus(sim.T, St(), St()));
        sim.E.OnEntities(sim.T, Res("Bone_02", true, Ent(1, role: "host", dead: true)), Res("Bone_02", false, Ent(1)));
        Check(sim.E.Book.Groups.Count == 0, "scene change: entity lists of another scene than the status are ignored");
        // transition in progress: not compared
        sim = new Sim();
        sim.Run(20, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true)), Res("Bone_01", false, Ent(1))), h: St(transition: true));
        Check(sim.E.EntitySamples == 0 && sim.E.Gate == Gate.Busy, "scene change: nothing is compared during a transition");
    }

    private static void Pause() {
        var sim = new Sim();
        sim.Run(8, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true)), Res("Bone_01", false, Ent(1))));
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true)), Res("Bone_01", false, Ent(1))), h: St(paused: true));
        Check(sim.E.Gate == Gate.Busy && sim.E.Book.Groups.Count == 0, "pause: a paused game is not compared and the difference does not run on through the pause");
        sim.Run(8, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true)), Res("Bone_01", false, Ent(1))));
        Check(sim.E.Book.Groups.Count == 0, "pause: after the pause the settle time and the thresholds start again");
        sim = new Sim();
        sim.Run(20, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St(connected: false));
        Check(sim.E.Gate == Gate.Apart && sim.E.EntitySamples == 0, "pause: a client that is not connected to the server is not compared");
    }

    private static void Revive() {
        // the host kills and revives an enemy (Death -> Emerge); the client still shows it dead for 6 s
        var sim = new Sim();
        var revived = false;
        sim.Run(40, t => {
            var hostDead = t < 12 && t >= 10;
            if (t >= 12 && !revived) { revived = true; sim.Notes.AddRange(sim.E.OnEvent(t, "host", new JsonObject { ["kind"] = "ssmp-test", ["name"] = "entity_revived", ["data"] = new JsonObject { ["ssmpId"] = 1, ["object"] = "Wisp", ["hp"] = 5 } })); }
            return (Res("Bone_01", true, Ent(1, role: "host", dead: hostDead)), Res("Bone_01", false, Ent(1, dead: t >= 10 && t < 18)));
        });
        Check(sim.E.Book.Groups.Values.All(g => g.Category == "revive"), "revive: an enemy that revives by design and a client that follows 6 s later is not a finding");
        // without the revive event and a client that never follows: it is one
        sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false, Ent(1, dead: t >= 10))));
        Check(sim.Group("death") is { Level: Level.Certain }, "revive: dead on the client only for 30 s is a finding (alive on the host)");
    }

    private static void Position() {
        var sim = new Sim();
        sim.Run(60, t => (Res("Bone_01", true, Ent(1, x: 10 + 8 * t)), Res("Bone_01", false, Ent(1, x: 10 + 8 * t - 5))));
        Check(sim.E.Book.Groups.Count == 0, "position: an enemy moving 8 units/s that is 5 units behind on the client is within the movement allowance");
        sim = new Sim();
        sim.Run(60, t => (Res("Bone_01", true, Ent(1, x: 10 + 3 * t)), Res("Bone_01", false, Ent(1, x: 10 + 3 * t - 30))));
        Check(sim.Group("position") is { Level: Level.Look }, "position: a moving enemy 30 units off for a minute is worth a look, not certain");
        sim = new Sim();
        sim.Run(60, t => (Res("Bone_01", true, Ent(1, x: 10)), Res("Bone_01", false, Ent(1, x: 17))));
        Check(sim.Group("position") is { Level: Level.Certain }, "position: a standing enemy 7 units off on the client for a minute is certain");
        sim = new Sim();
        sim.Run(60, t => (Res("Bone_01", true, Ent(1, x: 10)), Res("Bone_01", false, Ent(1, x: 11.5))));
        Check(sim.E.Book.Groups.Count == 0, "position: 1.5 units of difference is within tolerance");
    }

    private static void Hp() {
        var sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true, Ent(1, hp: t >= 10 ? 4 : 10)), Res("Bone_01", false, Ent(1, hp: t >= 14 ? 4 : 10))));
        Check(sim.E.Book.Groups.Count == 0, "hp: a 4 s lag is not reported");
        sim = new Sim();
        sim.Run(50, t => (Res("Bone_01", true, Ent(1, hp: 4)), Res("Bone_01", false, Ent(1, hp: 9))));
        Check(sim.Group("hp") is { Level: Level.Certain }, "hp: a steady 4 vs 9 for 50 s is certain");
        sim = new Sim();
        sim.Run(50, t => (Res("Bone_01", true, Ent(1, hp: 40)), Res("Bone_01", false, Ent(1, hp: 20))));
        Check(sim.Group("hp") is { Level: Level.Look, Hint.Length: > 0 }, "hp: exactly 2x apart is worth a look with the black thread / scaling note, never certain");
        sim = new Sim();
        sim.Run(50, t => (Res("Bone_01", true, Ent(1, hp: 40 - (t % 20))), Res("Bone_01", false, Ent(1, hp: 40 - (t % 20) + 3))));
        Check(sim.Group("hp") is { Level: Level.Look }, "hp: a difference that keeps changing (a fight) is worth a look at most");
    }

    private static JsonObject Ev(string name, JsonObject data, string? kind = null) => new() { ["kind"] = kind ?? "ssmp-test", ["name"] = name, ["data"] = data };

    private static void Effects() {
        var own = new Sim();
        own.Run(10, t => (Res("Bone_01", true), Res("Bone_01", false)));
        for (var i = 0; i < 12; i++) own.E.OnEvent(own.T + i, i % 2 == 0 ? "host" : "client", Ev("camera_shake_started", new JsonObject { ["profile"] = "Hero Damage Shake", ["source"] = "Damage Effect", ["sourceType"] = "GameObject" }));
        own.E.Tick(own.T + 120);
        Check(own.E.Book.Groups.Count == 0 && !own.E.Events.Pairs.Stats.ContainsKey("shake:Hero Damage Shake") && WatchEvents.IsOwnShake("Hero Damage Shake") && !WatchEvents.IsOwnShake("Enemy Kill"),
              "shake: a player's own Hero Damage Shake is never reported as unpaired");
        var sim = new Sim();
        sim.Run(10, t => (Res("Bone_01", true), Res("Bone_01", false)));
        JsonObject Sent(int i) => Ev("effect_sent", new JsonObject { ["kind"] = "camera_shake", ["action"] = "DoShake", ["state"] = "Slam", ["fsm"] = "Control", ["object"] = "Boss", ["seq"] = i });
        JsonObject Rep(int i, string outcome = "replayed") => Ev("effect_replayed", new JsonObject { ["kind"] = "camera_shake", ["action"] = "DoShake", ["state"] = "Slam", ["fsm"] = "Control", ["object"] = "Boss", ["outcome"] = outcome, ["seq"] = i });
        // matched in either arrival order; skipped_* counts as handled
        sim.E.OnEvent(sim.T, "host", Sent(1)); sim.E.OnEvent(sim.T + 0.3, "client", Rep(1));
        sim.E.OnEvent(sim.T + 1, "client", Rep(2, "skipped_not_visible")); sim.E.OnEvent(sim.T + 1.2, "host", Sent(2));
        sim.E.Tick(sim.T + 30);
        Check(sim.E.Events.Pairs.Stats["effect:camera_shake|DoShake|Slam"].Matched == 2 && sim.E.Book.Groups.Count == 0, "effects: sent/replayed pairs match in both arrival orders; a skipped replay counts as handled");
        // the same instance cannot answer itself
        sim.E.OnEvent(sim.T + 40, "host", Sent(3)); sim.E.OnEvent(sim.T + 40.1, "host", Rep(3));
        sim.E.Tick(sim.T + 60);
        Check(sim.E.Events.Pairs.Stats["effect:camera_shake|DoShake|Slam"].Matched == 2, "effects: an event on one instance is never matched by an event of the same instance");
        // 10 effects, none replayed: certain after the count, one live line
        var before = sim.Notes.Count;
        var live = new List<Note>();
        for (var i = 0; i < 10; i++) { sim.E.OnEvent(sim.T + 100 + i, "host", Ev("effect_sent", new JsonObject { ["kind"] = "particle", ["action"] = "Emit", ["state"] = "Fly", ["object"] = "Boss" })); }
        live.AddRange(sim.E.Tick(sim.T + 200));
        var g = sim.E.Book.Groups.Values.FirstOrDefault(x => x.Category == "effect" && x.Type.StartsWith("particle"));
        Check(g is { Level: Level.Certain } && live.Count(n => n.Text.StartsWith("effect")) <= 2 && before >= 0, "effects: ten effects never replayed are certain, announced with few live lines");
        // a few unmatched among many matched stays quiet
        sim = new Sim();
        sim.Run(10, t => (Res("Bone_01", true), Res("Bone_01", false)));
        for (var i = 0; i < 20; i++) { sim.E.OnEvent(sim.T + i, "host", Sent(i)); if (i % 10 != 0) sim.E.OnEvent(sim.T + i + 0.2, "client", Rep(i)); }
        sim.E.Tick(sim.T + 100);
        Check(!sim.E.Book.Groups.Values.Any(x => x.Category == "effect" && x.Level >= Level.Look), "effects: 2 unmatched of 20 (rate limiting) are not reported");
        // not together: ignored
        sim = new Sim();
        sim.Run(10, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St("Bone_02"));
        sim.E.OnEvent(sim.T, "host", Sent(1)); sim.E.Tick(sim.T + 100);
        Check(sim.E.Events.IgnoredApart == 1 && sim.E.Book.Groups.Count == 0, "effects: events while the players are in different scenes are ignored");
        // boss reward and title
        sim = new Sim();
        sim.Run(10, t => (Res("Bone_01", true), Res("Bone_01", false)));
        sim.E.OnEvent(sim.T, "host", Ev("boss_reward_sent", new JsonObject { ["flag"] = "defeatedX", ["reward"] = "Rosary", ["boss"] = "X" }));
        sim.E.Tick(sim.T + 40);
        Check(sim.E.Book.Groups.Values.Any(x => x.Category == "reward" && x.Level == Level.Certain), "rewards: a boss reward sent by the host and never granted on the client is certain");
        sim.E.OnEvent(sim.T + 50, "host", Ev("boss_title_shown", new JsonObject { ["scene"] = "Bone_01", ["key"] = "SKULL_KING", ["via"] = "local" }));
        sim.E.OnEvent(sim.T + 51, "client", Ev("boss_title_shown", new JsonObject { ["scene"] = "Bone_01", ["key"] = "SKULL_KING", ["via"] = "remote" }));
        sim.E.Tick(sim.T + 100);
        Check(sim.E.Events.Pairs.Stats["title:Bone_01|SKULL_KING"].Matched == 1 && !sim.E.Book.Groups.Values.Any(x => x.Category == "title"), "titles: shown on both players pairs up");
        sim.E.OnEvent(sim.T + 110, "host", Ev("boss_title_shown", new JsonObject { ["scene"] = "Bone_01", ["key"] = "OTHER", ["via"] = "local" }));
        sim.E.Tick(sim.T + 140);
        Check(sim.E.Book.Groups.Values.Any(x => x.Category == "title" && x.Level == Level.Look), "titles: shown on one player only is worth a look");
    }

    private static void ExceptionsAndEvents() {
        var sim = new Sim();
        sim.Run(10, t => (Res("Bone_01", true), Res("Bone_01", false)));
        JsonObject Log(string src, string msg) => new() { ["kind"] = "log", ["level"] = "Error", ["logSource"] = src, ["message"] = msg };
        sim.E.OnEvent(sim.T, "client", Log("SSMP", "NullReferenceException at Entity 12 (id 4711)"));
        sim.E.OnEvent(sim.T + 1, "client", Log("SSMP", "NullReferenceException at Entity 99 (id 4712)"));
        sim.E.OnEvent(sim.T + 2, "host", Log("Unity", "Some Exception in game code"));
        sim.E.OnEvent(sim.T + 3, "host", new JsonObject { ["kind"] = "log", ["level"] = "Info", ["message"] = "fine" });
        var ex = sim.E.Book.Groups.Values.Where(x => x.Category == "exception").ToList();
        Check(ex.Count == 2 && ex.Any(x => x.Type == "client" && x.Occurrences == 2 && x.Level == Level.Certain) && ex.Any(x => x.Type == "host" && x.Level == Level.Look), "exceptions: repeats group by normalised text per instance; SSMP's own are certain, others worth a look; info logs ignored");
        var n = sim.E.OnEvent(sim.T + 5, "client", Ev("entity_client_body_kinematic", new JsonObject { ["type"] = "Garpid", ["object"] = "Garpid(Clone)", ["ssmpId"] = 3 }));
        sim.E.OnEvent(sim.T + 6, "client", Ev("client_nail_immunity", new JsonObject { ["object"] = "Skull Tyrant", ["immune"] = true }));
        Check(n.Count == 0 && sim.E.Book.Groups.Values.Where(x => x.Category.StartsWith("event:")).All(x => x.Level == Level.Info), "events: client-side repairs and nail immunity are information, not problems, and print no line");
        var n2 = sim.E.OnEvent(sim.T + 7, "client", Ev("entity_repeated_death", new JsonObject { ["object"] = "Mossgrub", ["count"] = 10 }));
        Check(n2.Count == 1 && n2[0].Level == Level.Certain, "events: entity_repeated_death is certain with a live line");
        sim.E.OnEvent(sim.T + 8, "host", Ev("player_disconnect", new JsonObject { ["name"] = "Bob", ["reason"] = "timeout", ["scene"] = "Bone_01" }));
        Check(sim.Group("disconnect") is { Level: Level.Look }, "events: a timeout disconnect is worth a look");
        sim.E.OnEvent(sim.T + 9, "host", Ev("entity_health_remote", new JsonObject { ["object"] = "Mossgrub", ["result"] = "applied" }));
        sim.E.OnEvent(sim.T + 9, "host", Ev("entity_health_remote", new JsonObject { ["object"] = "Mossgrub", ["result"] = "dropped_stale_epoch" }));
        Check(sim.Group("hit-dropped")?.Occurrences == 1, "events: only a dropped remote hit is reported");
    }

    private static void World() {
        var cfg = new WatchConfig { FlagPollSec = 30 };
        var e = new WatchEngine(cfg, "host", "client");
        e.OnStatus(0, St(), St());
        var h = new Dictionary<string, string> { ["defeatedMossMother"] = "true", ["playTime"] = "100", ["CrawbellTimer"] = "5", ["x"] = "1" };
        var c = new Dictionary<string, string> { ["defeatedMossMother"] = "false", ["playTime"] = "999", ["CrawbellTimer"] = "9", ["x"] = "1.0" };
        var notes = new List<Note>();
        for (var t = 25.0; t <= 200; t += 30) { e.OnStatus(t, St(), St()); notes.AddRange(e.OnWorld(t, h, c, null, null, null)); }
        var g = e.Book.Groups.Values.Single();
        Check(g.Category == "worldflag" && g.Level == Level.Certain && g.Ids.Count == 1 && !notes.Any(n => n.Text.Contains("playTime") || n.Text.Contains("CrawbellTimer")), "world: a flag that differs for minutes is certain; timers, play time and equal numbers are ignored");
        Check(notes.Count(n => n.Level >= Level.Look) == 2 && g.Preexisting == 1, "world: two live lines (look, certain) and 'already there at first look' is noted");
        // a flag the client catches up with in time
        e = new WatchEngine(cfg, "host", "client");
        e.OnStatus(0, St(), St());
        for (var t = 25.0; t <= 200; t += 30) { e.OnStatus(t, St(), St()); e.OnWorld(t, new Dictionary<string, string> { ["f"] = "true" }, new Dictionary<string, string> { ["f"] = t < 60 ? "false" : "true" }, null, null, null); }
        Check(e.Book.Groups.Count == 0 && e.Transient().GetValueOrDefault("worldflag") == 1, "world: a flag that arrives within the delay is not reported");
        // scene items: look at most
        e = new WatchEngine(cfg, "host", "client");
        for (var t = 0.0; t <= 600; t += 30) {
            e.OnStatus(t, St(), St());
            e.OnWorld(t, new Dictionary<string, string>(), new Dictionary<string, string>(), "Bone_01", new Dictionary<string, string> { ["Lever|bool"] = "true" }, new Dictionary<string, string> { ["Lever|bool"] = "false", ["Only client|bool"] = "true" });
        }

        Check(e.Book.Groups.Values.Single().Category == "worlditem" && e.Book.Groups.Values.Single().Level == Level.Look, "world: a scene item that differs for 10 minutes is worth a look (never certain); items only one side has are not differences");
    }

    private static void Health() {
        var sim = new Sim();
        sim.Run(40, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St(fps: 12));
        Check(sim.Group("fps") is { Level: Level.Look, Type: "client" }, "fps: a client at 12 fps for 40 s is worth a look");
        sim = new Sim();
        sim.Run(80, t => (Res("Bone_01", true), Res("Bone_01", false)), h: St(fps: 4));
        Check(sim.Group("fps") is { Level: Level.Certain, Type: "host" }, "fps: 4 fps for 80 s is certain");
        sim = new Sim();
        sim.Run(80, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St(fps: 4, focused: false));
        Check(sim.Group("fps") is { Level: Level.Look, Hint.Length: > 0 }, "fps: a game whose window is not focused never gets 'certain', with a note");
        sim = new Sim();
        sim.Run(80, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St(fps: 5, paused: true));
        Check(sim.Group("fps") == null, "fps: a paused game's frame rate is not judged");
        sim = new Sim();
        sim.Run(30, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St(ok: false));
        Check(sim.Group("hang") is { Level: Level.Certain, Type: "client" }, "hang: a game that stops answering for 30 s is certain");
        sim = new Sim();
        for (var i = 0; i < 20; i++) sim.Poll(Res("Bone_01", true), Res("Bone_01", false), St(), StatusObs.Down("gone: not connected to the daemon"));
        Check(sim.Group("hang") == null && sim.E.Gate == Gate.Down, "hang: an instance that left the daemon (restart) is not a hang");
        sim = new Sim();
        for (var i = 0; i < 20; i++) { sim.Notes.AddRange(sim.E.OnStatus(sim.T, St(), St(), 20, 5000)); sim.T += 2; }
        Check(sim.Group("hang") is { Type: "client" }, "hang: a status call that takes 5 s each time is reported");
    }

    private static void Restart() {
        var sim = new Sim();
        sim.Run(30, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false)));
        var open = sim.E.OpenEpisodes.Count();
        sim.Run(30, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false, Ent(1))), c: St(proc: "p2"));
        Check(sim.E.Restarts == 1 && sim.E.Timeline.Any(l => l.Contains("restarted")) && open > 0, "restart: a new game process of the client is noticed and the comparison starts again");
        Check(sim.E.Book.Groups.Values.All(g => g.Category != "presence" || g.Resolved > 0 || g.Look + g.Certain == 0 || g.Last > 0), "restart: nothing from before the restart carries into the new session");
        // client restart: gone, then back
        sim = new Sim();
        sim.Run(20, t => (Res("Bone_01", true), Res("Bone_01", false)));
        sim.Run(20, t => (Res("Bone_01", true), Res("Bone_01", false)), c: StatusObs.Down("gone: not connected to the daemon"));
        sim.Run(20, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false, Ent(1))), c: St(proc: "p3"));
        Check(sim.E.Gate == Gate.Ready && sim.E.Book.Groups.Count == 0 && sim.E.Restarts == 1, "restart: client gone and back is a restart, then comparison resumes without findings");
    }

    private static void Report() {
        var sim = new Sim();
        sim.Run(60, t => (Res("Bone_01", true, Ent(1, role: "host", dead: true), Ent(2)), Res("Bone_01", false, Ent(1), Ent(2))));
        var calls = new CallStats();
        calls.Add("status", 4); calls.Add("status", 6); calls.Add("entities", 30);
        var start = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var marks = new List<MarkRecord> { new(30, start.AddSeconds(30), "boss looked frozen", "/tmp/mark-001.json") };
        var (md, json) = WatchSummary.Build(sim.E, start, sim.T, calls, marks, "/tmp/run", "stopped with Ctrl+C");
        Check(md.Contains("## Certain problems") && md.Contains("**Mossgrub** in Bone_01: died on one side only") && md.Contains("boss looked frozen") && md.Contains("| entities | 1 | 30 |"), "report: sections, the grouped line with type and scene, the marker and the cost table are in the summary");
        Check(md.Contains("1 certain problem group(s)") && json["certain"]!.AsArray().Count == 1 && (int?) json["distinctEntities"] == 2, "report: verdict and json counts agree");
        var quiet = new Sim();
        quiet.Run(60, t => (Res("Bone_01", true, Ent(1, role: "host")), Res("Bone_01", false, Ent(1))));
        var (md2, _) = WatchSummary.Build(quiet.E, start, quiet.T, calls, [], "/tmp/run", "time limit reached");
        Check(md2.Contains("No sync problems found") && md2.Contains("1 different enemies"), "report: a clean run says so and says how much was compared");
        var short1 = new Sim();
        short1.Run(6, t => (Res("Bone_01", true), Res("Bone_01", false)), c: St("Bone_02"));
        Check(WatchSummary.Build(short1.E, start, short1.T, calls, [], "/tmp/run", "x").md.Contains("Nothing was compared for long enough"), "report: a run without time together does not claim 'no problems'");
        // the marker snapshot content comes from the digest
        var d = sim.E.Digest(sim.T);
        Check((string?) d["gate"] == "Ready" && d["open"]!.AsArray().Count == 1 && sim.E.Ring.Count > 0 && sim.E.Ring.Count <= 14, "marker: the digest holds the gate, the open differences and a ring of the last polls");
    }

    private static void Misc() {
        Check(WatchSync.ParseDuration("2h") == 7200 && WatchSync.ParseDuration("90m") == 5400 && WatchSync.ParseDuration("300") == 300 && WatchSync.ParseDuration(null) == 0, "options: --for understands h, m and s");
        var g = new TogetherGate();
        var cfg = new WatchConfig();
        Check(g.Update(0, St(), St(), cfg) == Gate.Settling && g.Update(9, St(), St(), cfg) == Gate.Ready && g.Update(10, St(), St("Bone_02"), cfg) == Gate.Apart && g.Update(11, St(), St(), cfg) == Gate.Settling, "gate: settling, ready, apart, settling again after coming back");
        Check(g.Update(20, St(state: "MAIN_MENU"), St(), cfg) == Gate.Busy, "gate: a game in the main menu is not compared");
        // plain StatusObs.From on a made-up status result
        var st = StatusObs.From(new JsonObject { ["ok"] = true, ["result"] = new JsonObject {
            ["game"] = new JsonObject { ["scene"] = "Bone_01", ["gameState"] = "PLAYING", ["isInSceneTransition"] = false, ["paused"] = false, ["hasFinishedEnteringScene"] = true, ["frame"] = 100, ["focused"] = true },
            ["ssmp"] = new JsonObject { ["connected"] = true, ["isSceneHost"] = true }, ["harness"] = new JsonObject { ["processId"] = "abc", ["perf"] = new JsonObject { ["fpsAvg"] = 59.5, ["fpsMin"] = 40 } } } });
        Check(st.Ok && st.Scene == "Bone_01" && st.Connected && st.SceneHost == true && st.FpsAvg == 59.5 && st.Process == "abc", "status: the plugin's status is read into what the watch needs");
        Check(!StatusObs.From(Hx.Fail("timeout", "x")).Ok, "status: a failed call is a not-answering game, not an exception");
        var cmp = WatchCompare.Entities(WatchNormalize.Side(Res("S", true, Ent(1, role: "host", dead: true, active: false))), WatchNormalize.Side(Res("S", false, Ent(1, dead: true))), null, null, 2, new WatchConfig());
        Check(cmp.Count == 0, "compare: dead on both sides agrees");
        // the mod-side 'live' logic: on the scene host the original (role host) is the real one
        var hostSide = Res("S", true, Ent(1, role: "host", hp: 7, live: true), Ent(1, role: "client", hp: 20, live: false, active: false));
        Check(WatchNormalize.Side(hostSide).Ents["1"].Hp == 7, "compare: on the scene host the live original is read, not the hidden clone");
    }

    /// <summary>A scripted game behind the real runner: status, entities, events, a marker, a missing command, a client that vanishes.</summary>
    private sealed class FakeGame : HarnessCli.Client.IHarnessBackend {
        public string Description => "fake";
        public readonly List<string> Commands = new();
        public bool ClientGone, NoEntities;
        public long Seq = 10;
        public readonly List<JsonObject> Events_ = new();
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray(new JsonObject { ["instance"] = "h" }, ClientGone ? null : new JsonObject { ["instance"] = "c" }).DeepClone().AsArray());
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            lock (Commands) Commands.Add($"{instance} {command}");
            JsonObject Ok(JsonNode r) => new() { ["ok"] = true, ["result"] = r };
            switch (command) {
                case "status":
                    return Task.FromResult(Ok(new JsonObject {
                        ["game"] = new JsonObject { ["scene"] = "Bone_01", ["gameState"] = "PLAYING", ["isInSceneTransition"] = false, ["paused"] = false, ["hasFinishedEnteringScene"] = true, ["frame"] = 1, ["focused"] = true },
                        ["ssmp"] = new JsonObject { ["connected"] = true }, ["harness"] = new JsonObject { ["processId"] = instance, ["perf"] = new JsonObject { ["fpsAvg"] = 60.0, ["fpsMin"] = 50.0 } } }));
                case "entities" when !NoEntities:
                    return Task.FromResult(Ok(instance == "h" ? Res("Bone_01", true, Ent(1, role: "host", dead: true), Ent(2, "Grub", role: "host")) : Res("Bone_01", false, Ent(1), Ent(2, "Grub"))));
                case "playerdata/get":
                    return Task.FromResult(Ok(new JsonObject { ["values"] = new JsonObject { ["defeatedMossMother"] = instance == "h" } }));
                default:
                    return Task.FromResult(new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "unknown_command", ["message"] = command } });
            }
        }

        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) {
            var list = new JsonArray();
            if (source == "c" && since < Seq && Events_.Count > 0) foreach (var e in Events_) list.Add(e.DeepClone());
            return Task.FromResult(new JsonObject { ["events"] = list, ["lastSeq"] = Seq });
        }

        public Task<long> LatestEventSeq() => Task.FromResult(5L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void EndToEnd() {
        var dir = Path.Combine(Path.GetTempPath(), "watch-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        var old = Environment.GetEnvironmentVariable("HARNESS_REPORT_DIR");
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", dir);
        try {
            var game = new FakeGame();
            game.Events_.Add(new JsonObject { ["kind"] = "log", ["level"] = "Error", ["logSource"] = "SSMP", ["message"] = "NullReferenceException in test", ["receivedAt"] = DateTime.UtcNow.AddSeconds(1).ToString("o") });
            var cfg = new WatchConfig { PollSec = 0.2, SettleSec = 0.3, DeathLook = 1, DeathCertain = 2, FlagPollSec = 1, WorldSettleSec = 0.2, GapSec = 30 };
            var runDir = Path.Combine(dir, "run");
            var marker = Task.Run(async () => { await Task.Delay(1500); WatchSync.MarkCommand(new Args(["something", "looked", "wrong"])); });
            var rc = WatchSync.RunForTest(game, cfg, "h", "c", runDir, 5).GetAwaiter().GetResult();
            marker.GetAwaiter().GetResult();
            var md = File.Exists(Path.Combine(runDir, "summary.md")) ? File.ReadAllText(Path.Combine(runDir, "summary.md")) : "";
            var jsonl = File.Exists(Path.Combine(runDir, "watch.jsonl")) ? File.ReadAllText(Path.Combine(runDir, "watch.jsonl")) : "";
            Check(rc == 0 && md.Contains("died on one side only") && md.Contains("**Mossgrub** in Bone_01"), "end to end: the runner finds the dead-on-host enemy through status + entities and writes summary.md");
            Check(jsonl.Contains("\"type\":\"finding\"") && jsonl.Contains("\"type\":\"mark\"") && jsonl.Contains("\"type\":\"start\""), "end to end: watch.jsonl has the findings, the marker and the start");
            Check(md.Contains("error in the game log") && md.Contains("something looked wrong"), "end to end: an error from the log and the marker text are in the report");
            var markFiles = Directory.Exists(Path.Combine(runDir, "marks")) ? Directory.GetFiles(Path.Combine(runDir, "marks")) : [];
            Check(markFiles.Length == 1 && File.ReadAllText(markFiles[0]).Contains("hostEntities") && File.ReadAllText(markFiles[0]).Contains("\"after\""), "end to end: the marker file holds both games' entity lists, the polls before and the poll after");
            Check(File.Exists(Path.Combine(runDir, "summary.json")) && !File.Exists(Path.Combine(dir, "watch-markers", "active.json")), "end to end: summary.json written, the active marker removed at the end");
            string[] cmds; lock (game.Commands) cmds = game.Commands.ToArray();
            var allowed = new[] { "status", "entities", "arena/state", "playerdata/get", "scenedata/get" };
            Check(cmds.Length > 0 && cmds.All(c => allowed.Contains(c.Split(' ')[1])), "end to end: only the read-only commands status, entities, arena/state, playerdata/get and scenedata/get are ever sent");
            // the client vanishes (restart) during a run: no crash, comparison pauses
            var game2 = new FakeGame { ClientGone = true };
            var rc2 = WatchSync.RunForTest(game2, cfg, "h", "c", Path.Combine(dir, "run2"), 2).GetAwaiter().GetResult();
            var md2 = File.ReadAllText(Path.Combine(dir, "run2", "summary.md"));
            Check(rc2 == 0 && md2.Contains("Nothing was compared") && game2.Commands.All(c => !c.StartsWith("c ")), "end to end: a client that is not connected is tolerated and never called");
            // an old plugin without the entities command: reported as not checked, the watch goes on
            var game3 = new FakeGame { NoEntities = true };
            var rc3 = WatchSync.RunForTest(game3, cfg, "h", "c", Path.Combine(dir, "run3"), 2).GetAwaiter().GetResult();
            var md3 = File.ReadAllText(Path.Combine(dir, "run3", "summary.md"));
            Check(rc3 == 0 && md3.Contains("NOT CHECKED: entities on h") && game3.Commands.Count(c => c == "h entities") == 1, "end to end: a plugin without the entities command is noted once as not checked and not asked again");
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", old);
            try { Directory.Delete(dir, true); } catch (IOException) { /* temp */ }
        }
    }
}
