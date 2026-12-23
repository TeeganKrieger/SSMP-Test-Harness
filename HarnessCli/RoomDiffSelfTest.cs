using System.Text.Json.Nodes;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Selftests of room-diff with made-up snapshots.</summary>
internal static class RoomDiffSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    /// <summary>What one made-up room differs in from the usual one.</summary>
    private sealed class Room {
        public int Darkness;
        public double IntroAlpha;
        public bool GateClosed, ExtraPod, Spark, ClientOnlyCurtain;
        public string Phase = "1";
        public Action<RoomSnapshot>? Edit;
    }

    // A boss room: darkness setting, the intro's dark overlay (a NestedFadeGroup with a sprite), a gate, two pods, and the synced boss.
    // On a client the boss is a switched-off original at its place plus a live copy at the root; its instance ids differ between the games.
    private static RoomSnapshot Snap(bool host, Room r, int take = 1, bool sceneHost = true) {
        var s = new RoomSnapshot { scene = "Abyss_Cocoon", scenes = { "Abyss_Cocoon" }, gameState = "PLAYING", sceneHost = host == sceneHost, heroX = 21, heroY = 6 };
        s.settings["darkness.level"] = r.Darkness.ToString();
        s.settings["ambient.color"] = "0.5,0.5,0.5,1";
        var nextId = host ? 1000 : 5000;
        int Add(string name, int parent, double x, double y, bool self = true, params (string, string)[] props) {
            var hier = self && (parent < 0 || s.objects[parent].hier);
            var up = parent < 0 ? (x: 0.0, y: 0.0) : (s.objects[parent].x, s.objects[parent].y);
            var o = new RoomObject { id = nextId++, p = parent, n = name, self = self, hier = hier, x = x, y = y, lx = x - up.Item1, ly = y - up.Item2 };
            if (props.Length > 0) o.c = props.ToDictionary(p => p.Item1, p => p.Item2);
            s.objects.Add(o);
            return s.objects.Count - 1;
        }

        var control = Add("Boss Control", -1, 20, 5, true, ("fsm:Control.enabled", "true"), ("fsm:Control.state", "Fight"), ("fsm:Control.var:Phase", r.Phase),
            ("fsm:Control.var:Timer", host ? "3.5" : "7.25"));
        var intro = Add("intro_darkness", control, 21, 8, true, ("fade.alpha", r.IntroAlpha.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)));
        Add("Black", intro, 21, 8, true, ("renderer.enabled", "true"), ("renderer.alpha", r.IntroAlpha > 0.5 ? "1" : "0"), ("renderer.sprite", "black"));
        var gate = Add("Gate", -1, 40, 5, true, ("collider0:BoxCollider2D.enabled", r.GateClosed ? "true" : "false"), ("collider0:BoxCollider2D.trigger", "false"));
        Add("Gate Art", gate, 40, 6, r.GateClosed, ("renderer.enabled", "true"));
        // two equal siblings, listed in another order by the client
        foreach (var x in host ? new[] { 10.0, 15.0 } : new[] { 15.0, 10.0 }) Add("Pod", -1, x, 3, true, ("renderer.enabled", "true"), ("renderer.alpha", "1"));
        if (r.ExtraPod) Add("Pod", -1, 30, 3, true, ("renderer.enabled", "true"));
        if (r.ClientOnlyCurtain) {
            var curtain = Add("Curtain", -1, 25, 9);
            Add("left", curtain, 24, 9, true, ("renderer.enabled", "true"));
            Add("right", curtain, 26, 9, true, ("renderer.enabled", "true"));
        }

        void Boss(int parent, string name, double x, bool self, string role) {
            var o = s.objects[Add(name, parent, x, 6, self, ("renderer.enabled", "true"), ("renderer.alpha", "1"), ("fsm:Attack.enabled", role == "host" ? "true" : "false"),
                ("fsm:Attack.state", role == "host" ? "Slash" : ""), ("anim.clip", take == 1 ? "idle" : "slash"))];
            o.e = 7;
            o.role = role;
            o.type = "LostLace";
            Add("Sword", s.objects.Count - 1, x + 1, 6, true, ("collider0:BoxCollider2D.enabled", "true"));
        }

        if (s.sceneHost == true) Boss(control, "Lost Lace Boss", 22, true, "host");
        else {
            Boss(control, "Lost Lace Boss", 3, false, "host");
            Boss(-1, "Lost Lace Boss(Clone)", 22.4, true, "client");
        }

        if (r.Spark && take == 2) Add("Spark(Clone)", -1, 1, 1, true, ("particles", "true"));
        r.Edit?.Invoke(s);
        return s;
    }

    private static RoomResult Run(Room host, Room client, bool sceneHost = true) =>
        RoomCompare.Run(Snap(true, host, 1, sceneHost), Snap(true, host, 2, sceneHost), Snap(false, client, 1, sceneHost), Snap(false, client, 2, sceneHost));

    private static string Show(IEnumerable<RoomFinding> f) =>
        string.Join("; ", f.Select(x => $"{RoomCompare.CategoryNames[x.Category]} {x.Path} x{x.Count} [{string.Join(", ", x.Diffs.Select(d => $"{d.Path} {d.Key} {d.Host}/{d.Client}"))}]"));

    public static int Run() {
        _failures = 0;
        Good();
        Faults();
        Baseline();
        Noise();
        Files();
        Spawned();
        Intro();
        Engaging();
        MovedMidWalk();
        Pooled();
        Batch();
        return _failures;
    }

    private static void Good() {
        var r = Run(new Room(), new Room());
        // the boss copy's disabled FSM and the timer differ by nature
        Check(r.Findings.All(f => f.Category == RoomCompare.Rest), "room-diff: an equal pair (client copy + switched-off original, equal siblings in another order) has nothing above 'rest': " + Show(r.Findings));
        Check(r.Findings is [{ Path: "Boss Control" }], "room-diff: what is left is the timer: " + Show(r.Findings));
        Check(r.Noise.Count == 2 && r.Noise.All(n => n.Note!.StartsWith("synced copy")), "room-diff: the copy's switched-off FSMs are noise, with the reason");
        var swapped = Run(new Room(), new Room(), sceneHost: false);
        Check(swapped.Findings.All(f => f.Category == RoomCompare.Rest), "room-diff: the same when the second game is the scene host: " + Show(swapped.Findings));
    }

    private static void Faults() {
        // Father of the Flame: the intro sets the hero's darkness level
        var r = Run(new Room(), new Room { Darkness = 2 });
        Check(r.Findings[0] is { Path: "settings", Category: RoomCompare.Settings } s && s.Diffs is [{ Key: "darkness.level", Host: "0", Client: "2" }],
            "room-diff: the darkness level of a late player's room is the first finding: " + Show(r.Findings));
        r = Run(new Room { Darkness = 2 }, new Room());
        Check(r.Findings[0].Diffs is [{ Host: "2", Client: "0" }], "room-diff: and the other way round");

        // Lost Lace: intro_darkness is active on both, its NestedFadeGroup alpha is 0 / 1
        r = Run(new Room(), new Room { IntroAlpha = 1 });
        var intro = r.Findings.FirstOrDefault(f => f.Path == "Boss Control/intro_darkness");
        Check(intro is { Category: RoomCompare.Visible } && intro.Diffs[0] is { Key: "fade.alpha", Host: "0", Client: "1" } && intro.Diffs.Count == 2 && intro.Diffs[1].Path.EndsWith("/Black"),
            "room-diff: a NestedFadeGroup alpha is one visible finding with its sprite grouped under it: " + Show(r.Findings));
        r = Run(new Room { IntroAlpha = 1 }, new Room());
        Check(r.Findings.Any(f => f.Path == "Boss Control/intro_darkness" && f.Diffs[0] is { Host: "1", Client: "0" }), "room-diff: and the other way round");

        r = Run(new Room { GateClosed = true }, new Room());
        var gate = r.Findings.Where(f => f.Path.StartsWith("Gate")).ToList();
        Check(gate.Count == 2 && gate[0] is { Path: "Gate/Gate Art", Category: RoomCompare.Visible } && gate[1] is { Path: "Gate", Category: RoomCompare.Colliders },
            "room-diff: a closed gate: the art (visible) before the collider: " + Show(gate));
        r = Run(new Room(), new Room { ExtraPod = true });
        Check(r.Findings.Any(f => f.Path == "Pod[3]" && f.Diffs is [{ Key: "exists", Host: "no", Client: "yes" }]), "room-diff: a third equal sibling on one side: " + Show(r.Findings));
        r = Run(new Room(), new Room { ClientOnlyCurtain = true });
        Check(r.Findings.Any(f => f.Path == "Curtain" && f.Category == RoomCompare.Visible && f.Diffs is [{ Objects: 3 }]), "room-diff: an object with children on one side is one finding");
        r = Run(new Room(), new Room { Spark = true });
        Check(r.Findings.All(f => f.Path != "Spark") && r.Transient == 1, "room-diff: what came between the takes is left out");
        r = Run(new Room(), new Room { Edit = s => s.objects.First(o => o.n == "Lost Lace Boss(Clone)").c!["renderer.alpha"] = "0" });
        Check(r.Findings.Any(f => f.Path == "entity:LostLace" && f.Category == RoomCompare.Visible), "room-diff: the host's original is compared with the client's copy (an invisible copy is found): " + Show(r.Findings));

        // a value that changes by itself between the takes, in one game only
        Room Moved(double by) => new() { Edit = s => s.objects.First(o => o.n == "Pod").ly += by };
        var moving = RoomCompare.Run(Snap(true, new Room()), Snap(true, new Room(), 2), Snap(false, Moved(2)), Snap(false, Moved(4), 2));
        Check(moving.Findings.All(f => !f.Path.StartsWith("Pod")) && moving.Changing == 1, "room-diff: what moves by itself in either game is left out: " + Show(moving.Findings));
        var still = Run(new Room(), Moved(4));
        Check(still.Findings.Any(f => f.Path.StartsWith("Pod") && f.Diffs is [{ Key: "position" }]), "room-diff: the same place in both takes is a finding: " + Show(still.Findings));
        try {
            Run(new Room(), new Room { Edit = s => s.scene = "Belltown_08" });
            Check(false, "room-diff: two different scenes are refused");
        } catch (InvalidDataException) {
            Check(true, "room-diff: two different scenes are refused");
        }
    }

    private static void Baseline() {
        var start = Run(new Room(), new Room());
        var late = Run(new Room(), new Room { Darkness = 2, IntroAlpha = 1, Phase = "2" });
        RoomCompare.ApplyBaseline(late, start);
        Check(late.Findings.Any(f => f.Path == "settings") && late.Findings.Any(f => f.Path == "Boss Control/intro_darkness") &&
              late.Findings.Any(f => f.Path == "Boss Control" && f.Diffs is [{ Key: "fsm:Control.var:Phase" }]),
            "room-diff: with a baseline the late-entry faults stay: " + Show(late.Findings));
        Check(late.WheneverSecond is [{ Path: "Boss Control", Category: RoomCompare.Rest }],
            "room-diff: what differs from the start too is listed apart: " + Show(late.WheneverSecond));
        var usual = Run(new Room(), new Room { Darkness = 1 });
        late = Run(new Room(), new Room { Darkness = 2 });
        RoomCompare.ApplyBaseline(late, usual);
        Check(late.Findings.Any(f => f.Path == "settings" && f.Diffs[0].Note != null), "room-diff: a setting that differs from the start with OTHER values stays a finding: " + Show(late.Findings));
    }

    private static void Noise() {
        // one object more per case, only in the second game's room unless given to both
        static Action<RoomSnapshot> Add(string name, double x, bool self, int parent, params (string, string)[] props) => s =>
            s.objects.Add(new RoomObject { id = 9000 + s.objects.Count, n = name, self = self, hier = self, x = x, y = 2, lx = x, ly = 2, p = parent, c = props.Length > 0 ? props.ToDictionary(p => p.Item1, p => p.Item2) : null });
        static Action<RoomSnapshot> Both(params Action<RoomSnapshot>[] l) => s => { foreach (var a in l) a(s); };
        RoomResult With(Action<RoomSnapshot>? host, Action<RoomSnapshot> client) => Run(new Room { Edit = host }, new Room { Edit = client });
        bool Quiet(RoomResult r, string path) => r.Findings.All(f => !f.Path.StartsWith(path)) && r.Noise.Any(n => n.Path.StartsWith(path));
        bool Found(RoomResult r, string path) => r.Findings.Any(f => f.Path.StartsWith(path));

        Check(Quiet(With(null, Add("Spare", 1, false, -1, ("renderer.enabled", "true"))), "Spare") && Quiet(With(null, Add("Cursor", 1, true, -1)), "Cursor"),
            "room-diff noise: a switched-off spare and an empty helper that only one game has");
        Check(Found(With(null, Add("Tendril", 1, true, -1, ("renderer.enabled", "true"))), "Tendril"), "room-diff: a drawn object that only one game has stays");
        Check(Quiet(With(Add("Silk", 1, true, -1, ("renderer.sprite", "idle0001")), Add("Silk", 1, true, -1, ("renderer.sprite", "idle0004"))), "Silk") &&
              Found(With(Add("Silk", 1, true, -1, ("renderer.sprite", "idle0001")), Add("Silk", 1, true, -1, ("renderer.sprite", "torn0001"))), "Silk"),
            "room-diff noise: another frame of one picture; another picture stays");
        Check(Quiet(With(Add("Dummy", 1, false, -1, ("renderer.enabled", "true")), Add("Dummy", 3, false, -1, ("renderer.enabled", "true"))), "Dummy"), "room-diff noise: the place of an object off in both");
        var holder = With(Both(Add("Holder", 1, true, -1), Add("Dust", 1, true, -1, ("particles", "true"))), Both(Add("Holder", 3, true, -1), Add("Dust", 1, true, -1, ("particles", "true"))));
        Check(Found(holder, "Holder"), "room-diff: a moved empty object with no emitters below stays");
        Action<RoomSnapshot> Emitter(double x) => s => { Add("Holder", x, true, -1)(s); Add("Dust", x, true, s.objects.Count - 1, ("particles", "true"))(s); };
        var moved = With(Emitter(1), Emitter(3));
        Check(moved.Noise.Any(n => n.Path == "Holder" && n.Note!.Contains("emitter")), "room-diff noise: the place of a particle emitter holder");
        // let go of its parent in one game: under the gate on the host, at the root on the client
        Action<RoomSnapshot> Joint(bool under) => s => Add("Joint", 7, true, under ? s.objects.FindIndex(o => o.n == "Gate") : -1, ("renderer.enabled", "true"))(s);
        var hung = With(Joint(true), Joint(false));
        Check(hung.Findings.All(f => !f.Path.Contains("Joint")), "room-diff: the same object hung elsewhere at the same place is one object: " + Show(hung.Findings));
    }

    /// <summary>Palestag's sickles, 2026-12-23: the host's are pooled objects in DontDestroyOnLoad, the client's copies are in the room.</summary>
    private static void Pooled() {
        static Action<RoomSnapshot> Sickle(bool? pooled, int parent = -1, double x = 30) => s => s.objects.Add(new RoomObject {
            id = -9000 - s.objects.Count, n = "White Sickle(Clone)", x = x, y = 12, lx = x, ly = 12, p = parent, pool = pooled, c = new() { ["renderer.enabled"] = "true" }
        });
        static bool Seen(RoomResult r) => r.Findings.Any(f => f.Path.Contains("White Sickle"));
        var same = Run(new Room { Edit = Sickle(true) }, new Room { Edit = Sickle(null) });
        Check(!Seen(same), "room-diff pool: host pooled, client in the room, same place: no difference: " + Show(same.Findings));
        Check(Seen(Run(new Room(), new Room { Edit = Sickle(null) })) && Seen(Run(new Room { Edit = Sickle(true) }, new Room())), "room-diff pool: only one game has it: a difference");
        var nested = Run(new Room { Edit = Sickle(true) }, new Room {
            Edit = s => {
                s.objects.Add(new RoomObject { id = 8000, n = "Holder", x = 0, y = 0 });
                Sickle(null, s.objects.Count - 1)(s);
            }
        });
        Check(!Seen(nested), "room-diff pool: also when the copy hangs inside something only that game has: " + Show(nested.Findings));
        var read = RoomCompare.Read(RoomCompare.Write(Snap(true, new Room { Edit = Sickle(true) })));
        Check(read.objects[^1].pool == true && read.objects[0].pool == null, "room-diff pool: the mark is stored; recordings without it load");
    }

    private static void Spawned() {
        // the fight throws the same short-lived effect again and again: copies made at runtime have falling negative ids
        static Action<RoomSnapshot> Effects(int[] ids, double[] xs, string collider = "false", string name = "Tendrils(Clone)") => s => {
            for (var i = 0; i < ids.Length; i++) {
                s.objects.Add(new RoomObject { id = ids[i], p = -1, n = name, self = true, hier = true, x = xs[i], y = 2, lx = xs[i], ly = 2, c = new() { ["renderer.enabled"] = "true" } });
                s.objects.Add(new RoomObject { id = ids[i] - 1, p = s.objects.Count - 1, n = "damager", self = true, hier = true, x = xs[i], y = 2, c = new() { ["collider0:PolygonCollider2D.enabled"] = collider } });
            }
        };
        RoomResult With(Action<RoomSnapshot> host, Action<RoomSnapshot> client) => Run(new Room { Edit = host }, new Room { Edit = client });

        var newer = Effects(new[] { -300, -400 }, new[] { 30.0, 40.0 });
        var r = With(Effects(new[] { -100, -300, -400 }, new[] { 20.0, 30, 40 }), newer);
        Check(r.Findings.All(f => !f.Path.StartsWith("Tendrils")) && r.Noise.Any(n => n.Path.StartsWith("Tendrils") && n.Note!.Contains("before the client entered")),
            "room-diff noise: a spawned effect older than every one both games have, nothing solid on it: " + Show(r.Findings));
        r = With(Effects(new[] { -300, -400, -500 }, new[] { 30.0, 40, 50 }), newer);
        Check(r.Findings.Any(f => f.Path.StartsWith("Tendrils")), "room-diff: a newer effect that only the host has stays");
        r = With(Effects(new[] { -100, -300, -400 }, new[] { 20.0, 30, 40 }, "true"), Effects(new[] { -300, -400 }, new[] { 30.0, 40 }, "true"));
        Check(r.Findings.Any(f => f.Path.StartsWith("Tendrils")), "room-diff: an older spawned object that can still hit stays: " + Show(r.Findings));
        r = With(Effects(new[] { -100 }, new[] { 20.0 }), _ => { });
        Check(r.Findings.Any(f => f.Path.StartsWith("Tendrils")), "room-diff: a spawned object the client has none of at all stays");
    }

    private static void Intro() {
        static Action<RoomSnapshot> Objects(string state, string antic, string alpha, string solid) => s => {
            void Add(string name, int parent, double x, params (string, string)[] props) =>
                s.objects.Add(new RoomObject { id = 9000 + s.objects.Count, p = parent, n = name, self = true, hier = true, x = x, y = 2, lx = x, ly = 2, c = props.ToDictionary(p => p.Item1, p => p.Item2) });
            Add("Intro Control", -1, 1, ("fsm:Control.enabled", "true"), ("fsm:Control.state", state), ("collider0:BoxCollider2D.enabled", state == "Wait" ? "true" : "false"),
                ("collider0:BoxCollider2D.trigger", "true"));
            Add("Lost_Lace_appear_emerge", -1, 5);
            Add("splash", s.objects.Count - 1, 5, ("particles", antic), ("renderer.enabled", "true"));
            Add("Boss Title", -1, 9, ("renderer.enabled", "true"), ("renderer.alpha", alpha), ("anim.state", alpha == "0" ? "1" : "2"));
            Add("Title Wall", -1, 13, ("collider0:BoxCollider2D.enabled", solid), ("collider0:BoxCollider2D.trigger", "false"));
        };
        var r = Run(new Room { Edit = Objects("Done", "false", "0", "false") }, new Room { Edit = Objects("Wait", "false", "0", "false") });
        Check(r.Findings.Count(f => f.Path == RoomCompare.IntroLeftovers) == 1 && r.Findings.All(f => !f.Path.StartsWith("Intro") && !f.Path.StartsWith("Lost_Lace_appear")),
            "room-diff: what an intro left behind and nobody can see, hear or bump into is one line: " + Show(r.Findings));
        r = Run(new Room { Edit = Objects("Done", "false", "0", "false") }, new Room { Edit = Objects("Done", "true", "1", "true") });
        Check(r.Findings.All(f => f.Path != RoomCompare.IntroLeftovers) && new[] { "Lost_Lace_appear_emerge", "Boss Title", "Title Wall" }.All(p => r.Findings.Any(f => f.Path.StartsWith(p))),
            "room-diff: an intro object that is visible or solid on one side keeps its own line: " + Show(r.Findings));
    }

    private static void Engaging() {
        static JsonArray Fsms(string state) => new(new JsonObject { ["path"] = "Boss Scene/Wisp Pyre Effigy", ["fsmName"] = "Summon Control", ["activeState"] = state, ["active"] = true, ["enabled"] = true });
        Check(Engage.RunningControl(Fsms("Close Gates"), "Wisp Pyre Effigy") != null && Engage.RunningControl(Fsms("Dormant"), "Wisp Pyre Effigy") == null &&
              Engage.RunningControl(Fsms("Close Gates"), "Lace Boss1") == null, "engage: a boss without a health object of its name is judged by its own Control FSM");
        Check(EntityLive.IsEntityNamed("Wisp Pyre Effigy(Clone)", "FatherOfTheFlame", "Wisp Pyre Effigy") && EntityLive.IsEntityNamed("Effigy", "FatherOfTheFlame", "Father Of The Flame") &&
              !EntityLive.IsEntityNamed("Core", "WispPyreLantern", "Wisp Pyre Effigy"), "entities: a synced entity is found by its object name or type");
    }

    private static void Batch() {
        // the shipped table, not a driver's override of it
        var overrides = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", Path.Combine(Path.GetTempPath(), "harness-none"));
        var known = RoomDiff.AllBosses();
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", overrides);
        var father = LateBatch.Select(known, "fatheroftheflame", new())[0];
        var vars = RoomDiff.BossVars(father.boss);
        Check(father.skip == null && vars["scene"] == "Belltown_08" && vars["gate"] == "right1" && vars["enterX"] == "85" && vars["enterY"] == "12" && vars["enterWalk"] == "-25" &&
              vars["serverReset"] == "true" && vars["defeatedFlag"] == "defeatedWispPyreEffigy", "late-batch: Father of the Flame is a known boss");
        var all = LateBatch.Select(known, "all", new());
        Check(all.Count == known.Count && all.Any(x => x.skip != null) && all.Count(x => x.skip == null) > 30, "late-batch: 'all' is every boss, those that cannot run with the reason");
        var undo = LateBatch.RestoreVars(vars, "b");
        Check(undo["otherInstance"] == "b" && undo["defeatedFlag"] == "defeatedWispPyreEffigy" && undo["restoreFromSnapshot"] == "true", "late-batch: boss-restore gets the other game and the flag");

        var dir = Path.Combine(Path.GetTempPath(), "harness-latebatch-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var bosses = new[] { "a", "b", "c", "d" }.Select(id => (new JsonObject { ["id"] = id }, id == "d" ? "no scene" : null)).ToList();
            var calls = new List<string>();
            var restoreWorks = false;
            Task<RoomDiff.LateOutcome> One(JsonObject b) {
                var id = b["id"]!.ToString();
                calls.Add("run " + id);
                if (id == "a") throw new CliError("no start");
                return Task.FromResult(new RoomDiff.LateOutcome(id == "c" ? "fight not started (run 1)" : "ok", 1, 2));
            }

            Task<bool> Back(JsonObject b) {
                calls.Add("restore " + b["id"]);
                return Task.FromResult(b["id"]!.ToString() != "b" || restoreWorks);
            }

            List<LateBatch.Row> Go(bool retry = false) {
                calls.Clear();
                return LateBatch.Run(bosses, dir, retry, One, Back).GetAwaiter().GetResult();
            }

            var rows = Go();
            Check(string.Join(",", calls) == "run a,restore a,run b,restore b" && rows.Count == 2 && rows[0].Result.StartsWith("error") && !rows[1].Restored,
                "late-batch: goes on after a failed start and stops at a boss that cannot be put back: " + string.Join(",", calls));
            restoreWorks = true;
            rows = Go();
            Check(string.Join(",", calls) == "restore b,run a,restore a,run c,restore c" && rows.Count == 4 && rows.All(r => r.Restored) && rows.Single(r => r.Boss == "d").Result.StartsWith("skipped"),
                "late-batch resume: first puts back, then the errors and the rest: " + string.Join(",", calls));
            Go(retry: true);
            Check(string.Join(",", calls) == "run a,restore a,run c,restore c", "late-batch --retry-failed: " + string.Join(",", calls));
            Check(File.ReadAllText(Path.Combine(dir, "summary.md")).Contains("| b | 1 | 2 | ok |"), "late-batch: the summary table");
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void MovedMidWalk() {
        // gurr, skulltyrant-bt: a trap that lets go while the scene is walked is listed again, as a root, under the same instance id
        var objects = new List<RoomObject> {
            new() { id = 1, n = "Traps" }, new() { id = 2, n = "Trap", p = 0 }, new() { id = 3, n = "Collider", p = 1 },
            new() { id = 2, n = "Trap", x = 5 }, new() { id = 3, n = "Collider", p = 3 }
        };
        var once = RoomCompare.Once(objects);
        Check(once.Count == 3 && once.Single(o => o.id == 2) is { p: -1, x: 5 } && once[once.Single(o => o.id == 3).p].id == 2 && objects.Count == 5 && objects[2].p == 1,
            "room-diff: an object listed twice (moved during the walk) is taken once, where it is now, with its children");
    }

    private static void Files() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-roomdiff-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            void Save(string where, Room client) {
                Directory.CreateDirectory(where);
                for (var take = 1; take <= 2; take++) {
                    File.WriteAllBytes(Path.Combine(where, $"host-{take}.room.gz"), RoomCompare.Write(Snap(true, new Room(), take)));
                    File.WriteAllBytes(Path.Combine(where, $"client-{take}.room.gz"), RoomCompare.Write(Snap(false, client, take)));
                }
            }

            Save(Path.Combine(dir, "start"), new Room());
            Save(Path.Combine(dir, "late"), new Room { IntroAlpha = 1 });
            var rc = RoomDiff.Command(new Args(["--replay", Path.Combine(dir, "late"), "--baseline", Path.Combine(dir, "start"), "--out", Path.Combine(dir, "out")])).GetAwaiter().GetResult();
            var md = File.ReadAllText(Path.Combine(dir, "out", "summary.md"));
            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "out", "summary.json")))!;
            Check(rc == 0 && md.Contains("Boss Control/intro_darkness") && md.Contains("## Different whenever a player enters second") &&
                  (string?) json["findings"]![0]!["object"] == "Boss Control/intro_darkness", "room-diff: --replay with --baseline reads the snapshots and writes the summaries");

            // the second player's darkness differs also when he was there from the start: a finding of its own, settings on top
            Save(Path.Combine(dir, "start2"), new Room { Darkness = 1 });
            Save(Path.Combine(dir, "late2"), new Room { Darkness = 1 });
            RoomDiff.Command(new Args(["--replay", Path.Combine(dir, "late2"), "--baseline", Path.Combine(dir, "start2")])).GetAwaiter().GetResult();
            md = File.ReadAllText(Path.Combine(dir, "late2", "summary.md"));
            Check(md.Contains("| darkness.level | 0 | 1 | whenever a player enters second |") && md.IndexOf("darkness.level", StringComparison.Ordinal) < md.IndexOf("## Only with late entry", StringComparison.Ordinal),
                "room-diff: a setting that differs whenever a player enters second is at the top with both values");
            var vars = RoomDiff.BossVars(new JsonObject {
                ["id"] = "x", ["scene"] = "Tut_03", ["bossEntityName"] = "Mossbone Mother", ["enterX"] = 40, ["battleSceneIds"] = new JsonArray("Battle Scene")
            });
            Check(vars["gate"] == "left1" && vars["enterX"] == "40" && vars["serverReset"] == "true" && vars["dataScene"] == "Tut_03" && !vars.ContainsKey("enterY"),
                "late-entry: boss-start vars from a bosses.json entry");
            var all = new[] { "scene", "gate", "bossName", "bossId", "world", "god", "waitMs", "serverReset", "resetId", "defeatedFlag", "dataScene", "controllableTimeoutMs",
                "enterX", "enterY", "enterWalk", "arenaX", "arenaY", "arenaMinX", "arenaMaxX", "arenaRef", "quests", "otherInstance", "admin" };
            var father = RoomDiff.BossVars(RoomDiff.Entry("fatheroftheflame", "Belltown_08", "right1"));
            var unlisted = RoomDiff.BossVars(RoomDiff.Entry("Some Boss", "Bone_04", null));
            Check(father["scene"] == "Belltown_08" && father["gate"] == "right1" && father["bossName"] == "Wisp Pyre Effigy" && unlisted["bossName"] == "Some Boss" && unlisted["bossId"] == "someboss" && unlisted["gate"] == "left1",
                "late-entry: a boss without a scene in bosses.json, or not listed, runs with --scene");
            var unknown = Program.UnusedFlowVars("boss-start", all);
            Check(unknown.Count == 0, "late-entry: boss-start knows every var it is given: " + string.Join(",", unknown));
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
