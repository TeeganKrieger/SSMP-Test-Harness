using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;
using static HarnessCli.Flows.FightRules;

namespace HarnessCli;

/// <summary>Selftests of fight-batch: the rules on made-up observations, the plan vars, the ledger lines and the batch runner's retry.</summary>
internal static class FightSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private static Boss B(int hp = 500, double x = 10, string state = "Slash", bool alive = true, string id = "7", int copies = 1) => new(true, alive, hp, 1000, x, 5, state, id, copies);

    private static Side S(string name, Boss? boss = null, bool host = false, string scene = "Arena", bool control = true, bool hud = true, bool dead = false) =>
        new(name, scene, true, control, dead, 1, 1, host, hud, true, boss ?? B());

    private static Side H(Boss? boss = null) => S("a", boss, true);
    private static Side C(Boss? boss = null) => S("b", boss);
    private static readonly Boss Gone = Boss.None;
    private static readonly string[] None = [];

    public static int Run() {
        _failures = 0;
        Rules();
        Reading();
        Plan();
        Ledger();
        Retry();
        Gates();
        ArenaBox();
        Leaving();
        Stopping();
        Elsewhere();
        Placement();
        Floors();
        Asleep();
        Watching();
        Downed();
        return _failures;
    }

    private static void Watching() {
        var dead = S("a", dead: true);
        DeathWatch.Seen Seen(IReadOnlyList<string>? targets = null, string? early = null, string? still = null, bool died = true, string? ended = "wipe", bool back = true, bool hud = true, bool bench = true) =>
            new("a", "b", "Ben", targets ?? ["Ben"], early, still, false, died, ended, back, true, S("a", hud: hud), S("b"), bench, true);
        Check(DeathWatch.Watched(Seen()) is { Status: Pass, Partial: false }, "watching: watches the living one, ends with everybody dead, both back: pass");
        Check(new[] { Seen(early: "fight_over"), Seen(targets: []), Seen(targets: ["Eve"]), Seen(still: "Idle"), Seen(ended: null), Seen(back: false), Seen(hud: false), Seen(bench: false) }
            .All(s => DeathWatch.Watched(s).Status == Fail), "watching: early end, wrong target, frozen boss, never released or not back properly fail");
        Check(DeathWatch.Watched(Seen(died: false)).Status == NotTested, "watching: the other not killable is not tested");
        Check(DeathWatch.ModeName("1") == "Downed" && DeathWatch.ModeName("3") == "Spectate" && DeathWatch.ModeName("Normal") == "Normal" && DeathWatch.ModeName("2") == "RespawnOutside" && DeathWatch.ModeName("x") == null,
            "watching: the server's mode by number or name");

        // the whole sequence against a made-up pair
        var (step, pair) = Play(new FakePair());
        Check(step.Status == Pass && !pair.Dead["a"] && !pair.Dead["b"], $"watching sequence: pass and both alive afterwards ({step.Note})");
        (step, pair) = Play(new FakePair { RespawnsAlone = true });
        Check(step.Status == Fail && !pair.Dead["a"] && !pair.Dead["b"], $"watching sequence: a respawn during the fight fails ({step.Note})");
        (step, pair) = Play(new FakePair { LivingLeft = true });
        Check(pair.Dead.Values.All(d => !d), $"watching sequence: whatever was seen, nobody is left watching ({step.Note})");
        var fake = new FakePair();
        var watch = Make(fake);
        Check(watch.ReadMode().GetAwaiter().GetResult() == "Downed" && fake.Sent.SequenceEqual(["/set bossdeath"]), "watching: the mode is read and not changed");
        Check(watch.FightRunning("Arena", 0, 1).GetAwaiter().GetResult() && !watch.FightRunning("Other", 0, 1).GetAwaiter().GetResult(), "watching: a fight runs after boss_fight_started");
        fake.Event("a", "boss_fight_over", new JsonObject { ["scene"] = "Arena" });
        Check(!watch.FightRunning("Arena", 0, 1).GetAwaiter().GetResult(), "watching: not after boss_fight_over");
        var none = Reward(true, true, new Dictionary<string, (bool?, bool?)>(), true);
        Check(Room(true, H(B(0, alive: false)), C(B(0, alive: false)), "Arena", None, true) is { Status: Pass, Partial: true } &&
              Room(true, H(), C(), "Arena", None, true).Status == NotTested && none.Status == NotTested,
            "re-entry with a flag set by the tool: a beaten room counts in part, anything else is not tested");
    }

    private static DeathWatch Make(FakePair pair) => new(pair, "a", pair.Look, pair.Die, _ => Task.CompletedTask, _ => { });

    private static (Step, FakePair) Play(FakePair pair) {
        var watch = Make(pair);
        pair.Die("a").GetAwaiter().GetResult();
        var (state, _) = watch.Starts("a", 0).GetAwaiter().GetResult();
        if (state != "watching") return (Skip(state), pair);
        return (watch.Judge("a", "b", "Arena", 0).GetAwaiter().GetResult(), pair);
    }

    /// <summary>Two players and a server that lets the dead one watch.</summary>
    private static void Downed() {
        DeathWatch.Downs D() => new("a", "b", true, null, true, true, null, false, "Ben", ["Ben"], null, false, true, true, true, 1, true, true, []);
        Check(DeathWatch.DownedUp(D()) is { Status: Pass, Partial: false }, "downed: down, watches, up with 1 mask after the win: pass");
        Check(new[] { D() with { Down = false }, D() with { Accepted = false }, D() with { Lost = "dies for real" }, D() with { Left = true }, D() with { Targets = [] },
                D() with { Targets = ["Eve"] }, D() with { Still = "Idle" }, D() with { BossGone = true }, D() with { GotUp = false }, D() with { InRoom = false },
                D() with { Health = 5 }, D() with { Control = false }, D() with { Hud = false }, D() with { Closed = ["gate"] } }
            .All(d => DeathWatch.DownedUp(d).Status == Fail), "downed: each thing that goes wrong fails");
        Check(DeathWatch.DownedUp(D() with { Died = false }).Status == NotTested && DeathWatch.DownedUp(D() with { Skipped = "alone" }).Status == NotTested &&
              DeathWatch.DownedUp(D() with { Killed = false }).Status == NotTested, "downed: not killable, skipped by the game or boss not finished is not tested");
        var w = new DeathWatch.Woken("a", true, true, true, false, true, true);
        Check(DeathWatch.Wiped([w, w with { AtBench = false, Control = true }]).Status == Pass && DeathWatch.Wiped([w, w with { Down = false }]).Status == NotTested &&
              new[] { w with { Back = false }, w with { AtBench = false }, w with { Hud = false }, w with { Playing = false } }.All(x => DeathWatch.Wiped([w, x]).Status == Fail),
            "downed wipe: both back at bench or in control with a picture, else fail");
        Check(FightBatch.Steps(null) == null && FightBatch.Steps("death")!.SetEquals(["start", "death"]), "fight: --steps keeps start");

        // the sequence against a game that says what the mod says
        foreach (var (gotUp, expected) in new[] { (true, Pass), (false, Fail) }) {
            var pair = new FakePair();
            pair.Event("a", "downed", new JsonObject { ["scene"] = "Arena" });
            pair.Event("a", "spectate_target", new JsonObject { ["target"] = "Ben" });
            pair.Event("a", "downed_accepted", new JsonObject());
            var dead = false;
            var down = new DeathWatch(pair, "a", inst => Task.FromResult(new Side(inst, "Arena", true, true, false, 1, 1, inst == "b", true, true,
                    dead ? B(0, alive: false) : B(x: 10 * Random.Shared.NextDouble()))), pair.Die, _ => Task.CompletedTask, _ => { })
                .Down("a", "b", "Arena", 0, true, () => {
                    dead = true;
                    if (gotUp) pair.Event("a", "got_up", new JsonObject { ["reason"] = "fight_won" });
                    return Task.FromResult(true);
                }, _ => Task.FromResult(new List<string>()), _ => Task.CompletedTask).GetAwaiter().GetResult();
            Check(down.Status == expected, $"downed sequence: {(gotUp ? "gets up after the win" : "never gets up")} ({down.Note})");
        }

        // gates that open late pass, gates that never open fail
        foreach (var (opensAfter, expected) in new[] { (15, Pass), (int.MaxValue, Fail) }) {
            var pair = new FakePair();
            pair.Event("a", "downed", new JsonObject { ["scene"] = "Arena" });
            pair.Event("a", "spectate_target", new JsonObject { ["target"] = "Ben" });
            pair.Event("a", "downed_accepted", new JsonObject());
            var dead = false;
            var asked = 0;
            var down = new DeathWatch(pair, "a", inst => Task.FromResult(new Side(inst, "Arena", true, true, false, 1, 1, inst == "b", true, true,
                    dead ? B(0, alive: false) : B(x: 10 * Random.Shared.NextDouble()))), pair.Die, _ => Task.CompletedTask, _ => { })
                .Down("a", "b", "Arena", 0, true, () => {
                    dead = true;
                    pair.Event("a", "got_up", new JsonObject { ["reason"] = "fight_won" });
                    return Task.FromResult(true);
                }, _ => Task.FromResult(!dead || ++asked < opensAfter ? new List<string> { "gate" } : []), _ => Task.CompletedTask).GetAwaiter().GetResult();
            Check(down.Status == expected, $"downed doors: {(expected == Pass ? "open late: pass" : "never open: fail")} ({down.Note})");
        }

        // nothing is written while a hero is dying
        var dying = new FakePair { Health = { ["a"] = 0 } };
        Check(!LateBatch.WaitAlive(dying, "a", "b", "Bay_01", TextWriter.Null, 0, 1).GetAwaiter().GetResult() && dying.Loads.SequenceEqual(["b"]),
            "put-back: a dying hero stops it; only the one who is up is taken out of the room");
        var fine = new FakePair();
        Check(LateBatch.WaitAlive(fine, "a", "b", "Bay_01", TextWriter.Null, 0, 1).GetAwaiter().GetResult() && fine.Loads.Count == 0, "put-back: both up: at once");
    }

    private sealed class FakePair : IHarnessBackend {
        public readonly Dictionary<string, int> Health = new() { ["a"] = 1, ["b"] = 5 };
        public readonly List<string> Loads = [];
        public readonly Dictionary<string, bool> Dead = new() { ["a"] = false, ["b"] = false };
        public readonly List<string> Sent = [];
        public bool RespawnsAlone, LivingLeft;
        private readonly List<JsonObject> _events = [];

        public FakePair() => Event("a", "boss_fight_started", new JsonObject { ["scene"] = "Arena" });

        public void Event(string source, string name, JsonObject data, string kind = "ssmp-test") =>
            _events.Add(new JsonObject { ["seq"] = _events.Count + 1, ["source"] = source, ["kind"] = kind, ["name"] = name, ["data"] = data });

        public Task<Side> Look(string inst) {
            if (RespawnsAlone && inst == "a" && Dead["a"] && !Dead["b"]) Dead["a"] = false;
            var boss = LivingLeft && inst == "b" ? Boss.None : B(x: _events.Count + 10 * Random.Shared.NextDouble());
            return Task.FromResult(new Side(inst, Dead[inst] ? "Arena" : "Bench", true, !Dead[inst], Dead[inst], 1, 1, inst == "b", true, true, boss));
        }

        public Task<bool> Die(string inst) {
            Dead[inst] = true;
            var other = inst == "a" ? "b" : "a";
            if (Dead[other]) {
                Event(other, "spectate_ended", new JsonObject { ["reason"] = "wipe" });
                Event(inst, "spectate_skipped", new JsonObject { ["reason"] = "nobody_alive" });
            } else {
                Event(inst, "spectate_started", new JsonObject { ["scene"] = "Arena" });
                Event(inst, "spectate_target", new JsonObject { ["target"] = "Ben" });
            }

            return Task.FromResult(true);
        }

        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());

        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var result = new JsonObject();
            if (command == "status") result["hero"] = new JsonObject { ["health"] = Health[instance] };
            if (command == "scene/load") Loads.Add(instance);
            if (command == "ssmp/status") result["username"] = instance == "b" ? "Ben" : "Ann";
            if (command == "ssmp/command") {
                Sent.Add((string) args!["text"]!);
                Event(instance, "chat_line", new JsonObject { ["text"] = "Setting 'BossDeathMode' currently has value: 1" }, "chat");
            }

            if (command == "hero/respawn-wait") {
                Dead[instance] = false;
                result["atBench"] = true;
            }

            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = result });
        }

        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject {
            ["events"] = new JsonArray(_events.Where(e => (long) (int) e["seq"]! > since && (source == null || (string) e["source"]! == source) && (kind == null || (string) e["kind"]! == kind))
                .Take(limit).Select(e => e.DeepClone()).ToArray())
        });

        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Rules() {
        Check(Start(H(), C(), "Arena", true, false, true, true) is { Status: Pass, Partial: false } && Start(H(), C(), "Arena", true, true, true, true).Partial &&
              Start(H(), C(), "Arena", true, false, false, false).Partial, "fight start: forced or without a title is only part of the check");
        Check(Start(H(), C(Gone), "Arena", true, false, false, false).Status == Fail && Start(H(), C(), "Arena", true, false, true, false).Status == Fail &&
              Start(H(), C(), "Arena", false, false, false, false).Status == NotTested && Start(H(), S("b", scene: "Bay_01"), "Arena", true, false, false, false).Status == NotTested,
            "fight start: boss or title on one side fails; no fight or a player not there is not tested");

        List<(Side, Side)> Watch(Func<int, Boss> host, Func<int, Boss> client) => Enumerable.Range(0, 10).Select(i => (H(host(i)), C(client(i)))).ToList();
        Check(Fight(Watch(i => B(x: 10 + i), i => B(x: 11 + i, state: ""))).Status == Pass && Fight(Watch(i => B(x: 10 + i), i => B(x: 30 + i))).Status == Fail &&
              Fight(Watch(i => B(x: 10 + i), i => B(400, 10 + i))).Status == Fail && Fight(Watch(_ => B(), _ => B())).Status == NotTested,
            "fight watch: apart or other health fails; a boss doing nothing is not tested");

        var lower = B(495);
        Check(Damage("b", H(), C(), H(lower), C(lower), true).Status == Pass && Damage("b", H(), C(), H(), C(lower), true).Status == Fail &&
              Damage("b", H(), C(), H(), C(), true).Status == Fail && Damage("b", H(), C(), H(), C(), false).Status == NotTested,
            "fight damage: must count on both; never open to hits is not tested");

        Check(Death("b", 500, true, true, C(), H(), None).Status == Pass && Death("b", 500, false, false, C(), H(), None).Status == NotTested &&
              Death("b", 500, true, false, S("b", scene: "Bench"), H(), None).Status == Fail && Death("b", 500, true, false, C(), H(), None).Status == NotTested,
            "fight death: not killed or spectating is not tested; not coming back fails");
        Check(Death("b", 500, true, true, C(Gone), H(), None).Status == Fail && Death("b", 500, true, true, C(B(1000)), H(B(1000)), None).Status == Fail &&
              Death("b", 500, true, true, S("b", control: false), H(), None).Status == Fail && Death("b", 500, true, true, S("b", hud: false), H(), None).Status == Fail &&
              Death("b", 500, true, true, C(), H(), ["door"]).Status == Fail, "fight death: boss gone, reset, no control, no health display or other doors fail");
        var half = Both(Ok("client fine"), Skip("could not get a killed"));
        Check(half is { Status: Pass, Partial: true } && Both(Ok("x"), Bad("y")).Status == Fail && Both(Skip("z"), Skip("z")) is { Status: NotTested, Note: "z" },
            "fight: two halves: a fault in either counts, one untested makes the other partial");

        var alone = Enumerable.Range(0, 12).Select(i => S("b", B(state: "s" + i % 3), true)).ToList();
        var back = S("a", host: false);
        var stayed = S("b", host: true);
        Step Over(bool became = true, List<Side>? looks = null, Side? a = null, Side? b = null, double? after = 20) => Takeover(500, became, looks ?? alone, a ?? back, b ?? stayed, 20, after);
        Check(Over().Status == Pass && Over(false).Status == Fail && Over(looks: Enumerable.Repeat(alone[0], 12).ToList()).Status == Fail && Over(after: 900).Status == Fail &&
              Over(looks: alone.Select(s => s with { Boss = B(1000) }).ToList()).Status == Fail, "fight takeover: nobody takes it, frozen, reset or a traffic jump fail");
        Check(Over(a: back with { Boss = B(copies: 2) }).Status == Fail && Over(a: back with { Boss = B(id: "8") }).Status == Fail && Over(a: back with { SceneHost = true }).Status == Fail &&
              Over(a: back with { Scene = "Bay_01" }).Status == NotTested, "fight takeover: two bosses, another boss or two hosts on return fail");

        var dead = B(0, alive: false);
        Step Killed(Boss host, Boss client, string[]? shut = null, bool? fh = true, bool? fc = true) => Kill("b", H(host), C(client), shut ?? None, None, fh, fc, "");
        Check(Killed(dead, dead).Status == Pass && Killed(B(30), B(30)).Status == NotTested && Killed(dead, B(30)).Status == Fail && Killed(dead, dead, ["g"]).Status == Fail &&
              Killed(dead, dead, fc: false).Status == Fail && Killed(dead, dead, fh: false, fc: false).Status == Pass,
            "fight kill: a boss the harness could not finish is not tested; alive on the other, shut doors or one-sided defeat fail");

        Check(Room(true, H(dead), C(dead), "Arena", None) is { Status: Pass, Partial: true } && Room(true, H(dead), C(), "Arena", None).Status == Fail &&
              Room(false, H(), C(), "Arena", None).Status == NotTested, "fight re-entry: a boss back fails; with no saved defeat it is not tested");
        var none = new Dictionary<string, (bool?, bool?)>();
        Check(Reward(true, true, none) is { Status: Pass, Partial: true } && Reward(true, false, none).Status == Fail && Reward(false, false, none).Status == NotTested &&
              Reward(true, true, new Dictionary<string, (bool?, bool?)> { ["x"] = (true, false) }).Status == Fail, "fight reward: partial without reward data; one player only fails");
    }

    private static void Reading() {
        JsonObject E(string name, int hp, bool live, bool active = true, string id = "3") => new() {
            ["name"] = name, ["hp"] = hp, ["initHp"] = 900, ["live"] = live, ["active"] = active, ["ssmpId"] = id, ["position"] = new JsonObject { ["x"] = 4, ["y"] = 2 }
        };
        var boss = FightBatch.ReadBoss(new JsonArray(E("Lace", 900, false, false), E("Lace(Clone)", 450, true)), "Lace", new HashSet<string>());
        Check(boss is { Alive: true, Hp: 450, Copies: 1 }, "fight: the live copy is read, the switched-off original is not a second boss");
        Check(FightBatch.ReadBoss(new JsonArray(), "Lace", new HashSet<string>()) == Boss.None &&
              !FightBatch.ReadBoss(new JsonArray(E("Lace", 0, true)), "Lace", new HashSet<string>()).Alive, "fight: no entity is no boss; health 0 is not alive");
    }

    private static void Plan() {
        var overrides = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", Path.Combine(Path.GetTempPath(), "harness-none"));
        try {
            foreach (var (boss, skip) in LateBatch.Select(RoomDiff.AllBosses(), "all", new())) {
                if (skip != null) continue;
                var p = new FightBatch.BossPlan(boss, "a", "b", "a", new());
                var (kill, timeout) = p.Kill("client");
                if (kill["killer"] == "client" && kill["clientInstance"] == "b" && kill["restoreAfter"] == "false" && timeout > 100000 && p.Start["bossId"] == p.Id &&
                    !p.Start.Values.Concat(kill.Values).Any(v => v.Contains("${"))) continue;
                Check(false, $"fight plan: {p.Id}");
                return;
            }

            Check(true, "fight plan: every boss gets complete start and kill vars");
            var moss = new FightBatch.BossPlan(LateBatch.Select(RoomDiff.AllBosses(), "mossmother", new())[0].boss, "a", "b", "a", new());
            Check(moss.Start["scene"] == "Tut_03" && moss.Kill("host").vars["defeatedFlag"] == "defeatedMossMother", "fight plan: the vars of gen-plan");
            Check(FightBatch.BossPlan.Forces(JsonNode.Parse("""{"steps":[{"command":"wait/until"},{"command":"fsm/send"}]}""")!.AsObject()) &&
                  !FightBatch.BossPlan.Forces(JsonNode.Parse("""{"steps":[{"command":"hero/set"},{"command":"hero/goto"}]}""")!.AsObject()),
                "fight plan: a recipe that sends events is a forced start, one that walks is not");
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", overrides);
        }
    }

    private static void Ledger() {
        var row = new FightBatch.Row { Boss = "x", Steps = new() { ["start"] = Ok("forced start", true), ["death"] = Bad("boss gone"), ["takeover"] = Skip("could not run"), ["killhost"] = Ok("dead on both") } };
        var lines = FightBatch.LedgerEntries(row, "/tmp/x");
        Check(string.Join(",", lines.Select(l => $"{l.Check}={l.Status}")) == "start=partly,death=broken,killhost=ok" && lines[0].Note == "Forced start",
            "fight ledger: ok only when seen whole, partly, broken; not tested is not written");
        var current = BossLedger.Current("Moss | Grotto |\n  ok       start        Starts <a>  \n  broken   death        Stuck <b> \n");
        Check(current["death"] == "broken" && !BossLedger.MayWrite(current["death"], "ok") && BossLedger.MayWrite(current["start"], "ok") && BossLedger.MayWrite(current["death"], "partly"),
            "ledger: a new ok does not wipe out a fault somebody saw");
        Check(!BossLedger.MayWrite("ok", "partly", true) && BossLedger.MayWrite("ok", "partly") && BossLedger.MayWrite("untested", "partly", true) && BossLedger.MayWrite("fixed", "partly", true),
            "ledger: a part check does not replace a result, a fault does");
        Check(BossLedger.Plain(new string('a', 200)).Length == 110 && BossLedger.Plain("the FSM of Boss_Scene") == "the state machine of Boss Scene", "ledger: notes short and without internal names");

        // the calls themselves, against a stand-in for track.py
        var fake = Path.Combine(Path.GetTempPath(), "harness-track-" + Guid.NewGuid().ToString("N")[..8] + ".py");
        try {
            File.WriteAllText(fake, "import sys\nif sys.argv[1] == 'show': print('  broken   death   x')\nelse: open(__file__ + '.log', 'a').write('|'.join(sys.argv[1:]) + '\\n')\n");
            var ledger = BossLedger.From(new Args(["--ledger", "--by", "D", "--kit", "25", "--track", fake]))!;
            ledger.Write("x", [new("start", "ok", "Starts", "/e"), new("death", "ok", "Fine", "/e")]).GetAwaiter().GetResult();
            Check(File.ReadAllText(fake + ".log") == "set|bosses|x|start|ok|Starts|--src|/e|--by|D|--kit|25\n", "ledger: one `set` per check, none over a recorded fault");
        } finally {
            File.Delete(fake);
            File.Delete(fake + ".log");
        }

        var dir = Path.Combine(Path.GetTempPath(), "harness-lateledger-" + Guid.NewGuid().ToString("N")[..8]);
        Check(LateBatch.LedgerEntries(new LateBatch.Row { Result = "ok", Settings = 0, Late = 0 }, dir) is [{ Status: "ok" }] &&
              LateBatch.LedgerEntries(new LateBatch.Row { Result = "ok", Settings = 0, Late = 2 }, dir) is [{ Status: "partly", Note: "Late joiner: 2 thing(s) in the room differ(s)" }] &&
              LateBatch.LedgerEntries(new LateBatch.Row { Result = "fight not started (run 1)", Settings = 0, Late = 0 }, dir).Count == 0,
            "late ledger: ok when quiet, partly with the number, nothing for a fight that did not start");
    }

    private static void Retry() {
        var watch = new TransportWatch(new Failing());
        var runs = 0;
        var restores = 0;
        Task<bool> Back() {
            restores++;
            return Task.FromResult(true);
        }

        async Task<string> Run(bool breakFirst) {
            if (++runs == 1 && breakFirst) {
                try {
                    await watch.Call("a", "status", null, 1);
                } catch (HttpRequestException) {
                    return "error";
                }
            }

            return runs == 1 ? "error" : "ok";
        }

        var result = watch.Once(() => Run(true), r => r == "ok", Back).GetAwaiter().GetResult();
        Check(result == "ok" && runs == 2 && restores == 1, "batch: a request that did not get through: put back and one more try");
        runs = restores = 0;
        result = watch.Once(() => Run(false), r => r == "ok", Back).GetAwaiter().GetResult();
        Check(result == "error" && runs == 1 && restores == 0, "batch: a bad result without a transport error is not tried again");
        // the daemon's listener drops an idle connection after 15 s; a request sent on it just then fails
        Check(HarnessCli.Client.HttpBackend.IdleConnection < TimeSpan.FromSeconds(12), "backend: idle connections are given up before the daemon closes them");
    }

    /// <summary>Replays of the first real run (mossmother, 2026-12-22).</summary>
    private static void Gates() {
        // Tut_03 as recorded: no left1 (the game took top1, and the joining client fell through into Bonetown)
        var tut = new List<SceneGates.Gate> { new("door2", 10, 17, true, true), new("top1", 28, 31, false, false), new("right1", 122.5, 4, false, false), new("door1", 28, 17, true, false) };
        var none = new HashSet<string>();
        Check(SceneGates.Choose(tut, "left1", none) == "right1" && SceneGates.Choose(tut, "top1", none) == "right1", "gates: a side gate is taken over a missing or a top gate");
        Check(SceneGates.Choose(tut, "right1", new HashSet<string> { "right1" }) == "door1" && SceneGates.Choose(tut, "right1", new HashSet<string> { "right1", "door1" }) == "top1" &&
              SceneGates.Choose(tut, "right1", new HashSet<string> { "right1", "door1", "top1" }) == null && SceneGates.Choose([], "left1", new HashSet<string> { "left1" }) == null,
            "gates: a failed load is never repeated with the same gate");
        Check(SceneGates.Choose(tut, "top1", none, new HashSet<string> { "right1" }) == "right1", "gates: a side gate without floor is still before a top gate");
        var island = new[] { "door_memoryEnd", "bot_sub", "door_arrive" }.Select(n => new SceneGates.Gate(n, 0, 0, true, true)).ToList();
        Check(SceneGates.Choose(island, "door_memoryEnd", none) == "door_memoryEnd" && SceneGates.Choose(island, "door_memoryEnd", new HashSet<string> { "door_memoryEnd" }) == null &&
              SceneGates.Choose(island, "left1", none) == null, "gates: a scene with every gate off is entered by the data's one");
        var flame = new FightBatch.BossPlan(RoomDiff.AllBosses().First(b => (string?) b["id"] == "fatheroftheflame"), "a", "b", "a", new());
        Check(flame.Fsm is { Fsm: "Summon Control", HpVar: "HP", KillEvent: "FINAL BREAK" } && System.Text.RegularExpressions.Regex.IsMatch("Boss Scene/Wisp Pyre Effigy(Clone)", flame.Fsm.Match),
            "fight: a boss without a health object is read and finished by its FSM");
        // Memory_Ant_Queen (kit 37): the wake door reads inactive after the first load and is the only way in
        var memory = new List<SceneGates.Gate> { new("door_wakeInMemory", 50, 10, true, true) };
        Check(SceneGates.Choose(memory, "door_wakeInMemory", none) == "door_wakeInMemory" && SceneGates.Choose(memory, "door_wakeInMemory", new HashSet<string> { "door_wakeInMemory" }) == null,
            "gates: a memory's wake door is used although it reads inactive");

        var overrides = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", Path.Combine(Path.GetTempPath(), "harness-none"));
        try {
            // scenes where the census (data of 2026-12-19) saw "Couldn't find transition point left1"
            string[] noLeft = ["Tut_03", "Bone_01", "Bone_Steel_Servant", "Bonegrave", "Memory_Ant_Queen", "Shellwood_22", "Peak_07", "Belltown_08", "Belltown_Shrine",
                "Bellway_Centipede_Arena", "Coral_33", "Coral_39", "Crawl_10", "Song_Tower_01", "Room_CrowCourt_02", "Ward_02", "Abyss_02b", "Abyss_Cocoon", "Cradle_03",
                "Bay_Island_Basement", "Bay_Island_Pillars", "Bay_Treasure_Island", "Shellgrave", "Greymoor_08"];
            var known = RoomDiff.AllBosses();
            var wrong = known.Where(b => noLeft.Contains(b["scene"]?.ToString()) && b["gate"]?.ToString() == "left1").Select(b => b["id"]!.ToString()).ToList();
            Check(wrong.Count == 0, "gates: no boss is loaded by a gate its scene lacks " + string.Join(",", wrong));
            var all = FightBatch.Select(known, "all", new()).ToDictionary(x => x.boss["id"]!.ToString(), x => x.skip);
            Check(FightBatch.Softlocks.Keys.All(k => all.ContainsKey(k) && all[k] != null) && FightBatch.Select(known, "widow", new())[0].skip == null,
                "fight: bosses with an open softlock are left out of 'all', not out of an explicit list");
            var no = known.Where(b => b["noFight"] != null).Select(b => b["id"]!.ToString()).ToList();
            Check(no.Count > 0 && no.All(i => all[i]!.StartsWith("no single boss fight: ", StringComparison.Ordinal)), "fight: entries that are no single fight say why they are skipped");
            var empty = known.Where(b => b["noFight"] == null && ((b["scene"]?.ToString() ?? "") == "" || (b["bossEntityName"]?.ToString() ?? "") == "")).Select(b => b["id"]!.ToString()).ToList();
            Check(empty.Count == 0, "boss data: every fight has a scene and an entity name " + string.Join(",", empty));
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", overrides);
        }
    }

    private static void ArenaBox() {
        // the boss waits above the ceiling (54.8,99) of a 126 x 35 scene: the log had "arena x 40.4..69.2 y 90.9..35"
        Arena.HeroState Hero(string n, double x) => new(n, "Tut_03", x, 17.6, true, new Arena.Rect(x - 14.4, x + 14.4, 10, 26), [], [], null, [], 126, 35);
        var heroes = new[] { Hero("a", 37.2), Hero("b", 28) };
        var waiting = new Arena.BossState(54.8, 99, true, false);
        var data = new Arena.Data(null, null, null, null);
        Check(Arena.ArenaRectOf(data, waiting, heroes) == null, "arena: a box that cannot exist is refused");
        var gates = Arena.ReadGates(JsonNode.Parse("""
            {"battleScenes":[{"gates":[{"path":"Battle Gate Mossbone","x":69.98,"y":18.42},{"path":"Battle Gate Mossbone (1)","x":44.1,"y":18.42}]}],
             "gates":[{"path":"Some Door Gate","x":54,"y":18}]}
            """));
        var arena = Arena.ArenaRectOf(data, waiting, heroes, gates);
        Check(gates.Count == 2 && arena != null && arena.Rect.MinY < arena.Rect.MaxY && arena.Rect.Contains(55, 17.6) && !arena.Rect.Contains(37.2, 17.6) && !arena.BossIsRef &&
              Arena.Candidates(arena, -1).All(c => c.X is > 44.1 and < 69.98), "arena: the box between the gates, heroes at x 37 and 28 are outside it");
        Check(Arena.ArenaRectOf(data, new(54.8, 20, true, false), heroes) is { } seen && seen.Rect.Contains(54.8, 20), "arena: around the boss once it is in the room");
    }

    private static void Leaving() {
        Leaver Out(string n, bool placed = false) => new(n, true, "walked out through right1", placed, 0, 0, true, [], false);
        Leaver In(string n, bool control = true, string[]? shut = null, bool onlyUp = false) => new(n, false, "", false, 50, 17.6, control, shut ?? None, onlyUp);
        var widow = Exit(Out("a"), In("b", shut: ["Gate"]));
        Check(Exit(Out("a"), Out("b")) is { Status: Pass, Partial: false } && Exit(Out("a"), Out("b", true)).Partial && widow.Status == Fail && widow.Note.Contains("stuck: b") &&
              widow.Note.Contains("Gate") && widow.Note.Contains("(50,17.6)"), "leave: a player behind shut gates is stuck, with position and gates");
        Check(Exit(Out("a"), In("b")).Status == Fail && Exit(In("a", false), In("b", false)).Status == Fail && Exit(In("a", onlyUp: true), In("b", onlyUp: true)).Status == NotTested,
            "leave: stranded in a memory arena fails; a room with its way out above is not tested");
        var row = new FightBatch.Row { Boss = "x", Steps = new() { ["killhost"] = Ok("dead on both"), ["exithost"] = Bad("stuck: b could not leave"), ["killclient"] = Ok("dead"), ["exitclient"] = Ok("out") } };
        Check(string.Join(",", FightBatch.LedgerEntries(row, "/tmp/x").Select(l => $"{l.Check}={l.Status}")) == "killhost=broken,killclient=ok", "leave: a stuck player makes that kill broken in the ledger");
    }

    private static void Stopping() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-stop-" + Guid.NewGuid().ToString("N")[..8]);
        var bosses = new List<(JsonObject, string?)> { (new JsonObject { ["id"] = "one" }, null), (new JsonObject { ["id"] = "two" }, null) };
        var put = new List<string>();
        var ran = new List<string>();
        using var cancel = new CancellationTokenSource();
        var outer = FlowContext.Ct;
        FlowContext.Ct = cancel.Token;
        try {
            var rows = Batch<FightBatch.Row>.Run(bosses, dir, "summary.json", false, async (b, _) => {
                ran.Add(b["id"]!.ToString());
                cancel.Cancel();
                await Task.Delay(5000, FlowContext.Ct);
            }, b => {
                put.Add(b["id"]!.ToString());
                return Task.FromResult(true);
            }, _ => "").GetAwaiter().GetResult();
            Check(string.Join(",", ran) == "one" && string.Join(",", put) == "one" && rows.Single().Restored && !File.Exists(Path.Combine(dir, Batch<FightBatch.Row>.OpenRestore)),
                "batch: stopped by cancel: the running boss is put back, the next one is not started");
            FlowContext.Ct = outer;
            File.WriteAllText(Path.Combine(dir, Batch<FightBatch.Row>.OpenRestore), """{"id":"gone"}""");
            put.Clear();
            Batch<FightBatch.Row>.Run([], dir, "summary.json", false, (_, _) => Task.CompletedTask, b => {
                put.Add(b["id"]!.ToString());
                return Task.FromResult(true);
            }, _ => "").GetAwaiter().GetResult();
            Check(string.Join(",", put) == "gone" && !File.Exists(Path.Combine(dir, Batch<FightBatch.Row>.OpenRestore)), "batch: a boss left open by a killed run is put back first");
        } finally {
            FlowContext.Ct = outer;
            Directory.Delete(dir, true);
        }
    }

    /// <summary>Fourth Chorus and Gargant Gloom, 2026-12-23: faults of the tool's own placing.</summary>
    private static void Placement() {
        var unframed = C() with { InView = false };
        var moved = unframed with { Displaced = true };
        Check(Death("b", 500, true, true, unframed, H(), None).Status == Fail && Death("b", 500, true, true, moved, H(), None).Status == NotTested &&
              Kill("host", H() with { InView = false, Displaced = true }, C(), [], [], true, true, "") is { Status: not Fail } &&
              Death("b", 500, true, true, moved, H(), ["door"]).Status == Fail, "placement: camera off after the tool's own move to another height is not tested");
        var away = Death("b", 500, true, true, C(), H(), None, null, "Idle", false);
        Check(away is { Status: NotTested } && away.Note == "b could not be put back into the arena" && Death("b", 500, true, true, C(B(1000)), H(B(1000)), None, placed: false).Status == Fail,
            "placement: a hero not back in the arena is not tested; a reset boss still fails");

        var lost = new Leaver("a", false, "", false, 35.3, 44.6, true, [], false, "left1");
        var fine = new Leaver("b", true, "walked out", false, 0, 0, true, [], false);
        Check(Exit(lost, fine) is { Status: Pass, Partial: true } && Exit(lost, lost).Status == NotTested && Exit(lost with { ClosedGates = ["gate"] }, fine).Status == Fail &&
              NextTo(4.5, 4, 5, 6) && !NextTo(35.3, 44.6, 4.5, 4), "placement: a hero not beside the gate is not 'stuck'");

        var hero = new Arena.HeroState("a", "Abyss_02b", 180.4, 20.6, true, new Arena.Rect(160, 200, 10, 30), [], [], true, [
            new Arena.LockArea("arena", new Arena.Rect(144, 184.4, 20, 35.4), 0), new Arena.LockArea("below", new Arena.Rect(184.5, 222.2, 3.6, 16.9), 0)
        ]);
        var box = Arena.ArenaRectOf(new Arena.Data(null, null, null, null), new Arena.BossState(185.1, 22.5, true, false), [hero]);
        Check(box?.Rect.MinY == 20, "arena: a boss just past the edge does not move the arena to the room below: " + box?.Rect);
    }

    /// <summary>Plasmified Zango, Palestag, Trobbio, Grand Mother Silk: 2026-12-23.</summary>
    private static void Floors() {
        var arena = new Arena.ArenaInfo(new Arena.Rect(-11.7, 76.1, -0.8, 23.7), "lock", 20.7, 8, true, "");
        var spots = new List<Arena.Probed> { new(14.7, 8, 0, null, null, []), new(26.7, 8, 6, null, null, []) };
        Check(Arena.Choose(spots, arena, null, 8.6).spot?.X == 26.7 && Arena.Choose(spots, arena, null).spot?.X == 14.7 && Arena.Choose(spots, arena, null, 20).spot?.X == 14.7,
            "floors: the level a hero stands on comes before a lower one; without one the order holds");
        var moved = MovedInHeight("> arena pc-a-5: MOVED from (48.7,8.6) [boss is not in view] to x 14.7 on floor y 0\n arena pc-a-6: MOVED from (48.9,8.6) [x] to x 26.7 on floor y 6");
        Check(moved.SequenceEqual(["pc-a-5"]), "floors: a flow's move to another height is noticed");
        var held = C(Gone) with { Controllable = false };
        var waiting = Kill("host", H(Gone), held, ["gate"], [], true, true, "", true);
        var leaver = new Leaver("a", false, "", false, 71, 14, false, ["gate"], false);
        Check(waiting.Status == NotTested && waiting.Note == "b waits for a prompt (talk or Bind)" && Kill("host", H(Gone), held, [], [], true, true, "").Status == Fail &&
              Exit(leaver, leaver, true).Status == NotTested && Exit(leaver, leaver).Status == Fail && EndsInPrompt.Contains("grandmothersilk"),
            "floors: a fight that ends in a prompt is not 'no control'");
    }

    private sealed class Rooms(string before, string after, Dictionary<string, JsonNode> values) : HarnessCli.Client.IHarnessBackend {
        public readonly List<string> Calls = new();
        private bool _loading;

        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            if (command == "scene/load") {
                _loading = true;
                return new TaskCompletionSource<JsonObject>().Task;
            }

            if (command.EndsWith("/set", StringComparison.Ordinal)) Calls.Add($"{command} {args!["values"]!.ToJsonString()}");
            var result = command == "status"
                ? new JsonObject { ["game"] = new JsonObject { ["scene"] = _loading ? after : before, ["gameState"] = "PLAYING", ["isInSceneTransition"] = false, ["hasFinishedEnteringScene"] = true } }
                : command == "playerdata/get" ? new JsonObject { ["values"] = values["pd"].DeepClone() } : new JsonObject { ["value"] = values["sd"].DeepClone() };
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = result });
        }

        public string Description => "rooms";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
    }

    /// <summary>Crawfather, 2026-12-23: the beaten room was loaded before boss-start and the hero left it at once.</summary>
    private static void Elsewhere() {
        JsonObject Game(string scene, string state = "PLAYING", bool moving = false) => new() { ["scene"] = scene, ["gameState"] = state, ["isInSceneTransition"] = moving };
        var at = DateTime.UtcNow;
        var room = new WrongRoom("Court_02", "Bay_01");
        Check(room.See(Game("Bay_01"), at) == null && room.See(Game("Bay_01"), at.AddSeconds(30)) == null && room.See(Game("Court", "ENTERING_LEVEL"), at.AddSeconds(31)) == null &&
              room.See(Game("Court"), at.AddSeconds(32)) == null && room.See(Game("Court", moving: true), at.AddSeconds(34)) == null && room.See(Game("Court"), at.AddSeconds(36)) == null &&
              room.See(Game("Court"), at.AddSeconds(41)) == "arrived in Court instead of Court_02" && room.See(Game("Court_02"), at.AddSeconds(50)) == null,
            "wrong room: only after 5 s settled elsewhere; a load that has not begun is not one");

        var fake = new Rooms("Bay_01", "Court", new Dictionary<string, JsonNode> {
            ["pd"] = new JsonObject { ["defeatedCrowCourt"] = true, ["encounteredCrowCourt"] = false }, ["sd"] = JsonValue.Create(true)!
        });
        var r = LoadGuard.Load(fake, "a", "Court_02", new JsonObject(), 90000, 1).GetAwaiter().GetResult();
        Check(Hx.Err(r) == "wrong_room: arrived in Court instead of Court_02", "wrong room: the wait for scene/load ends: " + Hx.Err(r));

        var vars = new Dictionary<string, string> {
            ["serverReset"] = "true", ["defeatedFlag"] = "defeatedCrowCourt", ["encounteredFlag"] = "encounteredCrowCourt", ["resetId"] = "Battle Scene", ["dataScene"] = "Court"
        };
        var loadedAfter = -1;
        try {
            LoadGuard.Unbeaten(fake, "a", vars, () => {
                loadedAfter = fake.Calls.Count;
                throw new InvalidOperationException("load failed");
            }).GetAwaiter().GetResult();
        } catch (InvalidOperationException) { }

        Check(loadedAfter == 2 && string.Join("; ", fake.Calls) == "playerdata/set {\"defeatedCrowCourt\":false}; scenedata/set {\"Battle Scene\":false}; " +
              "playerdata/set {\"defeatedCrowCourt\":true}; scenedata/set {\"Battle Scene\":true}",
            "preload: the boss is unbeaten while loading, and the save's values come back even when the load fails: " + string.Join("; ", fake.Calls));
    }

    /// <summary>The runs of 2026-12-23 where a boss that did not fight got PASS.</summary>
    private static void Asleep() {
        var dormant = B(x: 46, state: "Dormant");
        Check(StillState([dormant, dormant, dormant]) == "Dormant" && StillState([dormant with { State = "" }, dormant, dormant]) == "Dormant" &&
              StillState([dormant, dormant, B(x: 47, state: "Dormant")]) == null && StillState([dormant, dormant]) == null &&
              StillState([B(state: "Summon"), B(state: "Summon"), B(state: "Dive")]) == null, "still: same place and state; a resting boss that goes on is not");
        var watch = Enumerable.Range(0, 10).Select(_ => (H(dormant), C(dormant with { State = "" }))).ToList();
        Check(Fight(watch) is { Status: NotTested, Note: "boss never woke (stood in state 'Dormant')" }, "still: a sleeping boss never woke");
        var stuck = Death("a", 500, true, true, H(), C(), None, null, "Hornet Dead");
        Check(stuck.Status == Fail && stuck.Note.Contains("'Hornet Dead'") && Death("a", 500, true, true, H(), C(), None, "Suck", null).Status == Fail &&
              Death("a", 500, true, true, H(), C(), None).Status == Pass, "still: a boss that stands still after a death and return fails that death");

        Check(FightBatch.LedgerNote("pc-a-5's hits count on both; pc-a-6's hits count on both", "pc-a-5", "pc-a-6") == "Host's hits count on both; client's hits count on both" &&
              FightBatch.LedgerNote("pc-a-6 dies and returns, boss health 532 to 532 on both; pc-a-5 dies and returns, boss health 9 to 9 on both", "pc-a-5", "pc-a-6") ==
              "Host and client each die and return; the boss keeps its health on both" && FightBatch.LedgerNote("killed by pc-a-5", "pc-a", "pc-a-2") == "Killed by pc-a-5",
            "ledger notes: host and client in plain words");
        var cut = BossLedger.Plain("Stuck: client could not leave within 60 s; client at (12.5,4), in control, closed gates: Battle Scene/Gate One, Battle Scene/Gate Two");
        Check(cut.Length <= 110 && !cut.EndsWith("...") && cut.EndsWith("in control"), "ledger notes: a long note loses whole parts: " + cut);

        string Line(int second, string label, Boss host, Boss client) =>
            $"00:{second / 60:00}:{second % 60:00} {label}: {System.Text.Json.JsonSerializer.Serialize(new[] { S("pc-a-5", host, true), S("pc-a-6", client) })}";
        Step Seen(Step step, params string[] evidence) {
            step.Evidence = evidence.ToList();
            return step;
        }

        Dictionary<string, Step> Run(bool sleeps, bool stuckAfterDeath) {
            var looks = Enumerable.Range(0, 10).Select(i => Line(i * 2, $"watch {i}", sleeps ? dormant : B(x: 10 + i), sleeps ? dormant : B(x: 10 + i))).ToArray();
            var gone = B(x: 72.7, state: "Hornet Dead");
            var alone = Enumerable.Range(0, 8).Select(i => $"00:01:{10 + i * 3:00} pc-a-5 alone: hp 645, {(stuckAfterDeath ? "Hornet Dead at 72.7,5" : "Charge Antic 2 at 30.8,12.9")}").ToArray();
            var rest = stuckAfterDeath ? gone : B(x: 40);
            return new() {
                ["start"] = Seen(Ok("starts by itself", true), looks[..1]), ["fight"] = Seen(sleeps ? Skip("the boss did nothing") : Ok("position", true), looks),
                ["death"] = Seen(Ok("dies and returns"), Line(30, "before pc-a-6 dies", B(x: 3), B(x: 3)), Line(40, "pc-a-6 back", B(x: 9), B(x: 9)),
                    Line(50, "before pc-a-5 dies", B(x: 20), B(x: 20)), Line(60, "pc-a-5 back", rest, rest)),
                ["takeover"] = Seen(Bad("the boss stands still after the host left"), new[] { Line(64, "before the host change", rest, rest) }.Concat(alone).ToArray()),
                ["killhost"] = Ok("killed by pc-a-5"), ["killclient"] = Ok("killed by pc-a-6")
            };
        }

        var slept = FightRecheck.Apply(Run(true, false));
        Check(FightRecheck.Names(Run(true, false)) is ("pc-a-5", "pc-a-6") && slept.Values.All(x => x.Status == NotTested && x.Note.Contains("'Dormant'")) &&
              FightBatch.LedgerEntries(new FightBatch.Row { Steps = slept }, "/x").Count == 0, "recheck: a boss asleep in the fight watch: nothing of the run counts");
        var groal = FightRecheck.Apply(Run(false, true));
        Check(groal["death"] is { Status: Fail } d && d.Note.Contains("after pc-a-5 died") && d.Note.Contains("Hornet Dead") && groal["takeover"].Status == NotTested &&
              groal["fight"].Status == Pass, "recheck: a boss that stops after a death fails the death, not the takeover");
        var moorwing = FightRecheck.Apply(Run(false, false));
        Check(moorwing["death"].Status == Pass && moorwing["takeover"] is { Status: Fail } t && t.Note.EndsWith("(state 'Charge Antic 2')"),
            "recheck: a boss that stops only when the host leaves stays a takeover fault, with its state");
    }

    private sealed class Failing : HarnessCli.Client.IHarnessBackend {
        public string Description => "fails";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonArray> Instances() => throw new HttpRequestException("An error occurred while sending the request");
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) => throw new HttpRequestException("An error occurred while sending the request");
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => throw new HttpRequestException();
        public Task<long> LatestEventSeq() => throw new HttpRequestException();
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => throw new HttpRequestException();
    }
}
