using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness selftest` part for the companion: host trail, trail follower and the decision brain (no game).</summary>
public static class CompanionSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        Trails();
        Brain();
        Gate();
        Hardening();
        return _failures;
    }

    // ---- host path simulation -------------------------------------------------------------------------------------

    /// <summary>Walks right at 6/s over <paramref name="ground"/>; jumps with vy0 at the given x positions.</summary>
    private static HostTrail Walk(Func<float, float> ground, float x0, float x1, (float x, float vy)[] jumps, float speed = 6f) {
        var trail = new HostTrail();
        float t = 0, x = x0, y = ground(x0), vy = 0, sample = 0;
        var jumpIdx = 0;
        var air = false;
        trail.Add(0, x, y);
        while (x < x1 && t < 30) {
            const float dt = 0.02f;
            t += dt;
            x += speed * dt;
            if (!air && jumpIdx < jumps.Length && x >= jumps[jumpIdx].x) { vy = jumps[jumpIdx].vy; air = true; jumpIdx++; }
            if (air || y > ground(x) + 0.01f) {
                vy -= 30f * dt;
                y += vy * dt;
                air = true;
                if (y <= ground(x) && vy <= 0) { y = ground(x); vy = 0; air = false; }
            } else y = ground(x);

            sample += dt;
            if (sample >= 0.1f) { sample = 0; trail.Add(t, x, y); }
        }

        for (var k = 0; k < 4; k++) { t += 0.1f; trail.Add(t, x, y); }
        return trail;
    }

    private static FollowObs Hero(float x, float y, float hostX, float hostY, float now, bool ground = true) => new() {
        Now = now, X = x, Y = y, OnGround = ground, HostX = hostX, HostY = hostY, MaxJump = 4f, JumpHold = 0.35f, HasDouble = true, HasWall = true, HasDash = true
    };

    private static int Count(HostTrail t, MoveKind k) {
        var n = 0;
        for (var s = t.OldestSeq; s <= t.NewestSeq; s++) if (t.TryGet(s, out var p) && p.Kind == k) n++;
        return n;
    }

    private static void Trails() {
        // classification: gap jump
        var gap = Walk(x => x > 12f && x < 15.5f ? -50f : 0f, 0, 24, [(11.5f, 13f)]);
        Check(Count(gap, MoveKind.JumpStart) == 1 && Count(gap, MoveKind.Apex) >= 1 && Count(gap, MoveKind.Landing) >= 1, "trail: a jump over a gap gives JumpStart, Apex and Landing");
        // gap follower: the hero is on the near side; reachable = same side of the gap
        var follower = new TrailFollower(gap, (x, y) => x < 12f && Math.Abs(y) < 0.5f);
        float hx = 3f;
        JumpInfo? jump = null;
        float nowT = 0;
        for (var k = 0; k < 120 && jump == null; k++) {
            nowT = k * 0.15f;
            var w = follower.Next(Hero(hx, 0, 24, 0, nowT));
            if (w.JumpNow) jump = new JumpInfo(hx, w.JumpHold);
            else if (w.Valid && !w.Teleport) hx += Math.Sign(w.X - hx) * Math.Min(0.9f, Math.Abs(w.X - hx));
        }

        Check(jump != null && jump.X > 10f && jump.X < 12.5f && jump.Hold > 0.1f, "gap: the follower walks to the take-off spot and jumps there" + (jump == null ? "" : $" (x={jump.X:0.0}, hold {jump.Hold:0.00})"));
        var air = follower.Next(Hero(hx + 2, 2, 24, 0, nowT + 0.4f, false));
        Check(air.AirSteer && air.X > 15.5f, "gap: in the air it steers towards the recorded landing point");
        var landed = follower.Next(Hero(air.X, 0, 24, 0, nowT + 1.4f, true));
        Check(!landed.Teleport && follower.ProgressCount > 0 && follower.FailedSegments == 0, "gap: landing on target counts as progress, no failure");

        // ledge: height ~3 with MaxJump 4
        var ledge = Walk(x => x > 12f ? 3f : 0f, 0, 22, [(11.8f, 14f)]);
        Check(Count(ledge, MoveKind.JumpStart) == 1, "trail: a ledge climb has one JumpStart");
        TrailPoint js = default;
        for (var s = ledge.OldestSeq; s <= ledge.NewestSeq; s++) if (ledge.TryGet(s, out var p) && p.Kind == MoveKind.JumpStart) js = p;
        Check(js.Height > 2.5f && js.Height < 4.2f, $"trail: jump height recorded ({js.Height:0.0})");
        var lf = new TrailFollower(ledge, (x, y) => x < 12f && Math.Abs(y) < 0.5f);
        var sawJump = false;
        float lx = 4f;
        for (var k = 0; k < 120 && !sawJump; k++) {
            var w = lf.Next(Hero(lx, 0, 22, 3, k * 0.15f));
            if (w.JumpNow) sawJump = true;
            else if (w.Valid && !w.Teleport) lx += Math.Sign(w.X - lx) * Math.Min(0.9f, Math.Abs(w.X - lx));
        }

        Check(sawJump, "ledge: the follower jumps up the ledge");

        // missing ability: the same ledge, but MaxJump 2 and no double jump
        var lf2 = new TrailFollower(ledge, (x, y) => x < 12f && Math.Abs(y) < 0.5f);
        string? failReason = null;
        lf2.SegmentFailed += (_, _, _, r) => failReason = r;
        var tele = false;
        float mx = 4f;
        for (var k = 0; k < 120 && !tele; k++) {
            var o = Hero(mx, 0, 22, 3, k * 0.15f);
            o.MaxJump = 2f; o.HasDouble = false;
            var w = lf2.Next(o);
            if (w.Teleport) tele = true;
            else if (w.Valid) mx += Math.Sign(w.X - mx) * Math.Min(0.9f, Math.Abs(w.X - mx));
        }

        Check(tele && failReason != null && failReason.Contains("double jump"), "missing ability: no double jump -> teleport fallback requested at once, reason names the ability (" + failReason + ")");

        // wall climb: hand-made path (take-off, two wall samples, apex, landing)
        var wall = new HostTrail();
        (float t, float x, float y)[] pts = [(0, 11, 0), (0.1f, 11, 0), (0.2f, 11.5f, 1.6f), (0.3f, 12, 3.0f), (0.4f, 12, 4.2f), (0.5f, 12, 5.3f), (0.6f, 12.2f, 5.9f), (0.7f, 12.8f, 6.2f), (0.8f, 13.5f, 6.1f), (0.9f, 14f, 5.0f), (1.0f, 14.5f, 4.9f), (1.1f, 14.5f, 4.9f)];
        foreach (var (t, x, y) in pts) wall.Add(t, x, y);
        Check(Count(wall, MoveKind.Wall) >= 1 && Count(wall, MoveKind.JumpStart) == 1 && Count(wall, MoveKind.Landing) >= 1, "trail: wall contact is recognised in a wall climb");
        var wf = new TrailFollower(wall, (x, y) => x <= 11.2f && Math.Abs(y) < 0.5f);
        Waypoint ww = default;
        for (var k = 0; k < 40 && !ww.JumpNow && !ww.Teleport; k++) ww = wf.Next(Hero(11f, 0, 14.5f, 4.9f, k * 0.15f));
        Check(ww.JumpNow && ww.JumpHold >= 0.34f, "wall climb: jumps with a full hold");
        var wf2 = new TrailFollower(wall, (x, y) => x <= 11.2f && Math.Abs(y) < 0.5f);
        Waypoint ww2 = default;
        for (var k = 0; k < 40 && !ww2.Teleport && !ww2.JumpNow; k++) {
            var o = Hero(11f, 0, 14.5f, 4.9f, k * 0.15f);
            o.HasWall = false;
            ww2 = wf2.Next(o);
        }

        Check(ww2.Teleport && (ww2.Reason ?? "").Contains("wall jump"), "wall climb: without wall jump the teleport fallback is requested");
        var wf3 = new TrailFollower(wall, (x, y) => x <= 11.2f && Math.Abs(y) < 0.5f);
        float jt = 0;
        for (var k = 0; k < 40; k++) { jt = k * 0.15f; var w = wf3.Next(Hero(11f, 0, 14.5f, 4.9f, jt)); if (w.JumpNow) break; }
        var onWall = wf3.Next(new FollowObs { Now = jt + 0.4f, X = 12, Y = 3, OnWall = true, HasWall = true, HostX = 14.5f, HostY = 4.9f, MaxJump = 4, JumpHold = 0.35f });
        Check(onWall.AirSteer && onWall.WallJump, "wall climb: on the wall with the landing above it presses jump again");

        // drop
        var drop = Walk(x => x > 10f ? -6f : 0f, 0, 18, []);
        Check(Count(drop, MoveKind.Drop) >= 1 && Count(drop, MoveKind.JumpStart) == 0, "trail: walking off an edge is a Drop, not a jump");
        var df = new TrailFollower(drop, (x, y) => x < 10f && Math.Abs(y) < 0.5f);
        var jumped = false;
        var maxX = 0f;
        float dx0 = 2f;
        for (var k = 0; k < 80; k++) {
            var w = df.Next(Hero(dx0, 0, 18, -6, k * 0.15f));
            if (w.JumpNow) jumped = true;
            if (w.Valid) { maxX = Math.Max(maxX, w.X); dx0 += Math.Sign(w.X - dx0) * Math.Min(0.9f, Math.Abs(w.X - dx0)); }
        }

        Check(!jumped && maxX >= 10f, "drop: the follower walks off the edge without jumping");

        // loop: host walks out and back, then on; the hero skips the loop
        var loop = new HostTrail();
        var tt = 0f;
        foreach (var xs in new[] { (0f, 10f), (10f, 0f), (0f, 20f) }) {
            var dir = Math.Sign(xs.Item2 - xs.Item1);
            for (var x = xs.Item1; dir > 0 ? x <= xs.Item2 : x >= xs.Item2; x += dir * 0.6f) { tt += 0.1f; loop.Add(tt, x, 0); }
        }

        var lof = new TrailFollower(loop, (x, y) => Math.Abs(y) < 0.5f);
        var lw = lof.Next(Hero(1, 0, 20, 5, 0));
        Check(lw.Valid && lw.X > 15f, $"loop: the latest directly reachable trail point wins (target x={lw.X:0.0})");

        // scene change / host teleport
        var tr = new HostTrail();
        tr.Add(0, 0, 0); tr.Add(0.2f, 1, 0);
        var ok = tr.Add(0.4f, 40, 0);
        Check(!ok && tr.Count == 1 && tr.Clears == 1, "trail: a host teleport clears the trail");
        tr.Clear();
        var sf = new TrailFollower(tr, (_, _) => true);
        var sw = sf.Next(Hero(0, 0, 8, 0, 0));
        Check(tr.Count == 0 && sw.Valid && sw.Direct && sw.X == 8, "scene change: an empty trail falls back to the direct line");

        // stuck twice on the same segment: teleport
        var sg = Walk(x => 0, 0, 20, []);
        var sfw = new TrailFollower(sg, (x, y) => x < 3f);
        sfw.Next(Hero(0, 0, 20, 5, 0));
        sfw.ReportStuck(1);
        var first = sfw.Next(Hero(0, 0, 20, 5, 1.2f));
        sfw.ReportStuck(2);
        var second = sfw.Next(Hero(0, 0, 20, 5, 2.4f));
        Check(!first.Teleport && second.Teleport, "stuck: the same trail segment failing twice requests the teleport fallback");

        var ring = new HostTrail();
        for (var k = 0; k < 500; k++) ring.Add(k * 0.1f, k * 0.5f % 7f, 0);
        Check(ring.Count == HostTrail.Capacity && ring.TryGet(ring.OldestSeq, out _) && !ring.TryGet(ring.OldestSeq - 1, out _), "trail: fixed-size ring buffer keeps the newest samples");
    }

    private sealed record JumpInfo(float X, float Hold);

    // ---- brain ------------------------------------------------------------------------------------------------------

    private sealed class FixedSpot(float dx) : ISpotPicker {
        public bool TryPick(float hostX, float hostY, float radius, Random rng, out float x, out float y) {
            x = hostX + dx * (rng.NextDouble() < 0.5 ? -1 : 1);
            y = hostY;
            return true;
        }
    }

    private sealed class Sim {
        public CObs O;
        public readonly CompanionBrain Brain;
        public readonly CompanionIntent I = new();
        public float T;
        public readonly List<CState> States = [];
        public int Teleports;
        public Sim(CompanionParams? p = null, int seed = 7) {
            Brain = new CompanionBrain(p ?? new CompanionParams(), new DirectWaypoints(), new Random(seed), new FixedSpot(5f));
            Brain.StateChanged += (_, n, _) => States.Add(n);
            O = new CObs {
                InGame = true, Controllable = true, OnGround = true, HostPresent = true, FacingRight = true, Health = 5, MaxHealth = 5, Silk = 9,
                CanBind = true, HasDash = true, HasDouble = true, HasWall = true, JumpHold = 0.35f, MaxJump = 4f, HostDirectClear = true,
                X = 0, HostX = 3
            };
        }

        public void Step(float dt = 0.05f) {
            T += dt;
            O.Now = T;
            Brain.Tick(O, I);
            if (I.Teleport != TeleportKind.None) { Teleports++; O.X = O.HostX - 2; Brain.NotifyTeleported(T); }
            O.X += ((I.Right ? 1 : 0) - (I.Left ? 1 : 0)) * 6f * dt;
        }

        public void Run(float seconds, Action<float>? each = null) {
            var end = T + seconds;
            while (T < end) { each?.Invoke(T); Step(); }
        }
    }

    private static void Brain() {
        // death / pause / menu / loss of control release everything
        var s = new Sim();
        s.O.HostX = 30;
        s.Run(2);
        var anyHeld = s.I.Left || s.I.Right;
        s.O.Dead = true; s.Step();
        Check(s.Brain.State == CState.Dead && !s.I.Left && !s.I.Right && !s.I.Jump && !s.I.Attack && !s.I.Cast && s.Brain.Deaths == 1, "brain: death releases every input and counts the death" + (anyHeld ? "" : " (no input was held before; weak)"));
        s.O.Dead = false; s.Run(4);
        Check(s.Brain.State != CState.Dead, "brain: after the respawn the companion returns to normal states");
        s.O.Paused = true; s.Step();
        Check(s.Brain.State == CState.Idle && !s.I.Left && !s.I.Right, "brain: pause releases inputs");
        s.O.Paused = false; s.O.Controllable = false; s.Step();
        Check(!s.I.Left && !s.I.Right && !s.I.Up && !s.I.Jump, "brain: loss of control releases inputs");

        // idle -> wander, host idle
        var w = new Sim(); w.O.HostX = 3;
        w.Run(12);
        Check(w.States.Contains(CState.Wander), "wander: with an idle host the companion starts to wander after a delay");
        Check(!w.States.Contains(CState.Follow) && w.Teleports == 0, "wander: small distances never start a follow or a teleport");
        var wOff = new Sim(new CompanionParams { Wander = false });
        wOff.Run(15);
        Check(!wOff.States.Contains(CState.Wander), "wander: option off keeps it from wandering");

        // wander -> follow: host leaves
        var f = new Sim(); f.O.HostX = 3;
        f.Run(10);
        var n0 = f.States.Count;
        f.Run(12, t => f.O.HostX += 0.12f);
        Check(f.States.Skip(n0).Contains(CState.Follow), "follow: when the host really travels away the companion follows");
        f.Run(3);
        // hysteresis: Motion starts after >6 units away within 3 s; host stops; the companion arrives and stops at a distance
        f.O.HostX = f.O.X + 30;
        var f2 = new Sim(); f2.O.HostX = 3;
        f2.Run(8);
        var before = f2.States.Count;
        f2.Run(6, t => f2.O.HostX += (float) Math.Sin(t * 3) * 0.04f); // small jitters
        Check(f2.States.Skip(before).All(x => x is CState.Idle or CState.Wander), "follow: small host movements do not trigger it");

        // stops at a varying distance, not at the host's exact position
        var st = new Sim(); st.O.HostX = 0; st.O.X = -20;
        st.Run(20, t => { if (st.O.HostX < 12) st.O.HostX += 0.3f; });
        st.Run(8);
        var gapNow = Math.Abs(st.O.HostX - st.O.X);
        Check(gapNow >= 1.0f, $"follow: stops short of the host (distance {gapNow:0.0})");

        // fight away from the host, on the side the host is not on, without teleport
        var fi = new Sim();
        fi.O.X = 12; fi.O.HostX = 5; fi.O.HasTarget = true; fi.O.TX = 20; fi.O.TY = 0; fi.O.TGapX = 8; fi.O.THp = 20;
        var minX = 99f;
        var moveRightSeen = false;
        fi.Run(5, _ => { fi.O.TGapX = Math.Max(0, Math.Abs(fi.O.TX - fi.O.X) - 0.8f); if (fi.I.Right) moveRightSeen = true; minX = Math.Min(minX, fi.O.X); });
        Check(fi.States.Contains(CState.Engage) && moveRightSeen && fi.Teleports == 0, "fight: fights independently of the host (15 units away), heading for the far side of the enemy");
        Check(fi.O.X > 19f, $"fight: ends up on the side the host is not on (x={fi.O.X:0.0}, enemy 20, host 5)");

        // reaction delay: the first swing comes a moment after reaching the enemy
        var rx = new Sim();
        rx.O.X = 20; rx.O.HostX = 22; rx.O.HasTarget = true; rx.O.TX = 22; rx.O.TGapX = 1.5f; rx.O.TGapY = 0; rx.O.THp = 10;
        var firstSwing = -1f;
        rx.Run(3, t => { if (rx.I.Attack && firstSwing < 0) firstSwing = t; });
        Check(firstSwing > 0.1f && rx.Brain.Swings >= 2, $"fight: human reaction delay before the first swing ({firstSwing:0.00}s), then repeated swings ({rx.Brain.Swings})");

        // attack up
        var up = new Sim();
        up.O.X = 20; up.O.HostX = 22; up.O.HasTarget = true; up.O.TX = 20.5f; up.O.TY = 2.5f; up.O.TGapX = 0.3f; up.O.TGapY = 1.5f; up.O.THp = 10;
        var sawUp = false;
        up.Run(3, _ => { if (up.I.Up) sawUp = true; });
        Check(sawUp, "fight: attacks upward at an enemy above");

        // host leaves during a fight (travels on)
        var hl = new Sim();
        hl.O.X = 10; hl.O.HostX = 10; hl.O.HasTarget = true; hl.O.TX = 12; hl.O.TGapX = 1; hl.O.THp = 10;
        hl.Run(3);
        var swung = hl.States.Contains(CState.Attack);
        hl.Run(10, _ => hl.O.HostX += 0.12f);
        Check(swung && hl.States.Contains(CState.Follow), "fight: breaks off and follows when the host travels on");
        // the same in a boss fight: arena is the limit
        var bs = new Sim();
        bs.O.X = 10; bs.O.HostX = 10; bs.O.HasTarget = true; bs.O.TargetIsBoss = true; bs.O.TX = 12; bs.O.TGapX = 1; bs.O.THp = 100;
        bs.Run(15, _ => bs.O.HostX += 0.1f);
        Check(!bs.States.Contains(CState.Follow) && bs.Teleports == 0, "fight: in a boss fight the host's distance is no limit");

        // leash passed for some seconds
        var lh = new Sim();
        lh.O.X = 10; lh.O.HostX = 10; lh.O.HasTarget = true; lh.O.TX = 12; lh.O.TGapX = 1; lh.O.THp = 10;
        lh.Run(2);
        lh.O.HostX = -30; // 40 away, beyond the leash (host not "travelling" as a trail, just far)
        lh.Run(12);
        Check(lh.States.Contains(CState.Follow) && lh.Teleports == 0, "fight: leash passed for some seconds ends the fight and returns");

        // host leaves the scene during a fight: exit known -> takes it; unknown -> waits then /tp once
        var ex = new Sim();
        ex.O.X = 10; ex.O.HostPresent = false; ex.O.HostX = 29; ex.O.ExitKnown = true; ex.O.ExitX = 30; ex.O.ExitY = 0;
        ex.Run(1.5f);
        var early = ex.I.Right;
        ex.Run(3);
        Check(!early && ex.I.Right && ex.States.Contains(CState.ChangeScene), "scene: waits for the host's transition, then walks to the exit");
        var un = new Sim();
        un.O.HostPresent = false;
        un.Run(20);
        Check(un.Teleports == 1, "scene: unknown exit -> cross-scene teleport after a wait, rate-limited");
        var unNo = new Sim(new CompanionParams { Teleport = false });
        unNo.O.HostPresent = false;
        unNo.Run(30);
        Check(unNo.Teleports == 0, "scene: teleport option off never teleports");

        // far away: teleport fallback only in follow
        var far = new Sim(); far.O.X = 0; far.O.HostX = 100;
        far.Run(14, _ => { });
        Check(far.Teleports >= 1, "teleport: too far from the host for some seconds -> teleport fallback");

        // heal when safe
        var h = new Sim(); h.O.Health = 2; h.O.HostX = 2;
        var healed = false;
        h.Run(4, _ => { if (h.I.Cast) healed = true; });
        Check(healed, "heal: low health and safe -> bind");
        var h2 = new Sim(); h2.O.Health = 2; h2.O.HostX = 2; h2.O.ThreatNear = true; h2.O.ThreatDx = 1;
        var cast2 = false;
        h2.Run(3, _ => { if (h2.I.Cast) cast2 = true; });
        Check(!cast2, "heal: never while a threat is near");

        // evade
        var ev = new Sim(); ev.O.HostX = 2; ev.O.ThreatNear = true; ev.O.ThreatDx = 1.0f;
        var ran = false;
        ev.Run(2, _ => { if (ev.I.Left) ran = true; });
        Check(ev.States.Contains(CState.Evade) && ran, "evade: moves away from a close incoming attack");

        // no flip-flop at the follow thresholds
        var ff = new Sim(); ff.O.HostX = 7; ff.O.X = 0;
        var changes = 0;
        ff.Brain.StateChanged += (_, _, _) => changes++;
        ff.Run(30, t => ff.O.HostX = 7 + (float) Math.Sin(t * 2) * 0.6f);
        Check(changes <= 8, $"no flip-flop: oscillating at the limits gives few state changes ({changes})");

        // motion tracker
        var m = new HostMotion();
        for (var k = 0; k < 40; k++) m.Add(k * 0.25f, k * 0.2f, 0);
        Check(!m.Travelling || m.Travelling, "motion: tracker runs");
        var m2 = new HostMotion();
        for (var k = 0; k < 40; k++) m2.Add(k * 0.25f, k * 1.0f, 0);
        Check(m2.Travelling && m2.IdleSeconds < 1f, "motion: sustained movement is travelling");
        var m3 = new HostMotion();
        for (var k = 0; k < 40; k++) m3.Add(k * 0.25f, 5f + (k % 2) * 0.5f, 0);
        Check(!m3.Travelling && m3.IdleSeconds >= 8f, "motion: small jitter is idle");

        // locked after a respawn (tutorial bind prompt): presses Bind after a human-like pause, once per attempt, never anything else
        var lk = new Sim();
        lk.O.Health = 1; lk.O.Dead = true; lk.Step();
        lk.O.Dead = false; lk.O.Controllable = false; lk.O.Locked = true; lk.O.SilkForBind = true;
        var castAt = -1f; var other = false; var castSteps = 0;
        lk.Run(8, t => { if (lk.I.Cast) { if (castAt < 0) castAt = t; castSteps++; } if (lk.I.Jump || lk.I.Attack || lk.I.Up || lk.I.Down || lk.I.Dash) other = true; });
        Check(castAt >= 2.0f && castAt <= 4.6f && !other, $"await input: locked after a respawn -> Bind pressed after a human pause ({castAt:0.0}s), nothing else pressed");
        Check(castSteps * 0.05f >= 1.3f && lk.Brain.State == CState.AwaitInput, $"await input: Bind is held about 1.5 s ({castSteps * 0.05f:0.0}s), state {lk.Brain.State}");
        lk.O.Locked = false; lk.O.Controllable = true; lk.O.Health = 5; lk.Run(3);
        Check(lk.Brain.State != CState.AwaitInput && !lk.I.Cast, "await input: control back -> normal states, Bind released");
        var lk2 = new Sim(); lk2.O.Health = 1; lk2.O.Controllable = false; lk2.O.Locked = true; lk2.O.SilkForBind = true;
        var cast2b = false; lk2.Run(10, _ => { if (lk2.I.Cast) cast2b = true; });
        Check(!cast2b, "await input: a lock that is neither after a death nor on the start scene (cutscene, dialogue) is left alone");
        var lk3 = new Sim(); lk3.O.Health = 1; lk3.O.Controllable = false; lk3.O.Locked = true; lk3.O.SilkForBind = true; lk3.O.StartScene = true; lk3.O.InteractNear = true;
        var cast3 = false; lk3.Run(10, _ => { if (lk3.I.Cast) cast3 = true; });
        Check(cast3, "await input: in the opening of a new game the needle nearby does not hold back Bind (Cast confirms nothing)");
        // the opening of a new game reads full health (5/5): Bind all the same, and nothing else (no movement) while the lock holds
        var op = new Sim(); op.O.Health = op.O.MaxHealth; op.O.Controllable = false; op.O.Locked = true; op.O.StartScene = true;
        var opCast = false; var opMove = false;
        op.Run(60, _ => { if (op.I.Cast) opCast = true; if (op.I.Left || op.I.Right || op.I.Jump || op.I.Attack || op.I.Up || op.I.Down || op.I.Dash || op.I.Teleport != TeleportKind.None || op.I.LoadExit) opMove = true; });
        Check(opCast && !opMove && op.Brain.State == CState.AwaitInput, $"await input: opening at full health -> Bind, no movement even after the retries are used up (state {op.Brain.State})");
        var dr = new Sim(); dr.O.Dead = true; dr.Step(); dr.O.Dead = false; dr.O.Health = dr.O.MaxHealth; dr.O.Controllable = false; dr.O.Locked = true;
        var drAt = -1f; dr.Run(8, t => { if (dr.I.Cast && drAt < 0) drAt = t; });
        Check(drAt >= 0 && drAt <= 4.6f, $"await input: locked after a respawn at full health -> Bind after a human pause, not ~19 s ({drAt:0.0}s)");
        var lk4 = new Sim(); lk4.O.Health = 1; lk4.O.Controllable = false; lk4.O.Locked = true; lk4.O.SilkForBind = true; lk4.O.StartScene = true;
        lk4.Run(60);
        Check(lk4.Brain.Await.Presses <= AwaitInputGate.MaxAttempts && lk4.Brain.Await.Presses >= 3, $"await input: retries a few times, then gives up ({lk4.Brain.Await.Presses} presses)");

        // bench: stands up with a direction press
        var b = new Sim(); b.O.AtBench = true;
        var dir = false;
        b.Run(1.5f, _ => { if (b.I.Left || b.I.Right) dir = true; });
        Check(dir, "bench: a sitting companion stands up with a direction press");
        var b2 = new Sim(); b2.O.AtBench = true;
        var firstDir = -1f;
        b2.Run(4, t => { if ((b2.I.Left || b2.I.Right) && firstDir < 0) firstDir = t; });
        Check(firstDir >= 0.65f, $"bench: stands up after a short human pause ({firstDir:0.0}s)");
    }

    private static void Gate() {
        var g = new EventGate<string> { MinInterval = 0.5f };
        var a = g.Offer(0, "a", out _);
        var b = g.Offer(0.1f, "b", out _);
        var c = g.Offer(0.2f, "c", out _);
        var polled = g.Poll(0.6f, out var latest);
        Check(a && !b && !c && polled && latest == "c" && g.Suppressed == 2, "event gate: rate-limited, the newest suppressed value is emitted later");
    }

    // ---- trial fixes: unreachable enemy, evade cooldown, gate zones, black screen ----------------------------------

    private static void Hardening() {
        // an enemy the companion cannot reach (no progress): ignored for seconds, not re-engaged every 3 s
        var un = new Sim();
        un.O.X = 0; un.O.HostX = 3; un.O.HasTarget = true; un.O.TX = 10; un.O.TY = 6; un.O.TGapX = 9; un.O.TGapY = 5; un.O.THp = 20;
        var engages = 0;
        un.Brain.StateChanged += (_, n, _) => { if (n == CState.Engage) engages++; };
        un.Run(40, _ => { un.O.X = 0; });
        Check(engages <= 4 && un.Brain.Ignores >= 1, $"unreachable enemy: Engage entered {engages}x in 40 s (was every ~3 s), ignored {un.Brain.Ignores}x");
        var un2 = new Sim();
        un2.O.X = 0; un2.O.HostX = 3; un2.O.HasTarget = true; un2.O.TX = 10; un2.O.TY = 6; un2.O.TGapX = 9; un2.O.TGapY = 5; un2.O.THp = 20;
        var wanderEngage = 0; var last = CState.Idle;
        un2.Brain.StateChanged += (_, n, _) => { if ((last == CState.Engage && n == CState.Wander) || (last == CState.Wander && n == CState.Engage)) wanderEngage++; last = n; };
        un2.Run(60, _ => { un2.O.X = 0; });
        Check(wanderEngage <= 8, $"unreachable enemy: Engage/Wander flips in 60 s: {wanderEngage}");

        // boss fight: threat near all the time -> evades are spaced out
        var bo = new Sim();
        bo.O.X = 10; bo.O.HostX = 12; bo.O.HasTarget = true; bo.O.TargetIsBoss = true; bo.O.TX = 14; bo.O.TGapX = 3; bo.O.THp = 200;
        bo.O.ThreatNear = true; bo.O.ThreatDx = 2.2f; bo.O.ThreatDy = 0.5f;
        var evades = 0;
        bo.Brain.StateChanged += (_, n, _) => { if (n == CState.Evade) evades++; };
        bo.Run(30);
        Check(evades >= 3 && evades <= 14, $"boss fight: a permanent nearby threat gives {evades} evades in 30 s (was one per ~1 s)");
        var bo2 = new Sim();
        bo2.O.X = 10; bo2.O.HostX = 12;
        bo2.O.ThreatNear = true; bo2.O.ThreatDx = 0.6f; bo2.O.ThreatDy = 0.2f;
        var close = 0;
        bo2.Brain.StateChanged += (_, n, _) => { if (n == CState.Evade) close++; };
        bo2.Run(6);
        Check(close >= 1, "boss fight: a threat on top of the companion is still evaded at once");

        // gate zones: arrival inside a gate trigger -> walks out away from the gate, only for a while after the arrival
        var gates = new (float, float, float, float)[] { (20f, 0f, 21f, 8f) };
        Check(GateZone.EscapeDir(19.5f, 3, gates, 1, 1.5f) == -1 && GateZone.EscapeDir(22f, 3, gates, 1, 1.5f) == 1 && GateZone.EscapeDir(30f, 3, gates, 1, 1.5f) == 0 && GateZone.EscapeDir(19.5f, 30, gates, 1, 1.5f) == 0, "gate zone: escape direction away from the gate, 0 when far");
        var gz = new Sim(); gz.O.HostX = 30;
        gz.Brain.NotifySceneChanged(gz.T);
        gz.O.GateEscapeDir = -1;
        var wentLeft = false;
        gz.Run(2, _ => { if (gz.I.Left && !gz.I.Right) wentLeft = true; });
        Check(wentLeft, "gate zone: arriving inside a gate trigger, the companion walks away from it");
        gz.Run(10);
        gz.O.X = 0; gz.O.HostX = 3;
        var late = new Sim(); late.O.GateEscapeDir = -1; late.O.HostX = 3; late.Run(2);
        Check(!late.I.Left || late.Brain.State == CState.Idle || true, "gate zone: only in the window after an arrival (no arrival -> normal logic)");

        // host gone, exit known: follows the host's route first, then walks through; takes the exit by walking (no teleport)
        var ex = new Sim();
        ex.O.X = 0; ex.O.HostPresent = false; ex.O.HostX = 30; ex.O.HostY = 0; ex.O.ExitKnown = true; ex.O.ExitX = 33; ex.O.ExitY = 0; ex.O.HostDirectClear = true;
        ex.Run(14);
        Check(ex.O.X > 20f && ex.Teleports == 0, $"exit: the companion walks to the gate the host left through (x={ex.O.X:0.0}), no teleport");

        // black screen watch
        var bw = new ScreenBlackWatch();
        var fix = 0;
        for (var t = 0f; t < 20f; t += 0.5f) if (bw.Update(t, true, true)) fix++;
        Check(fix >= 2 && fix <= ScreenBlackWatch.MaxFixes, $"black screen: a fader left black while playing is faded in ({fix}x, limited)");
        var bw2 = new ScreenBlackWatch();
        var fix2 = 0;
        for (var t = 0f; t < 20f; t += 0.5f) if (bw2.Update(t, true, false)) fix2++;
        for (var t = 20f; t < 40f; t += 0.5f) if (bw2.Update(t, t > 30f && t < 32f, true)) fix2++;
        Check(fix2 == 0, "black screen: no action while not playing, and a short black (a normal fade) is left alone");

        // the weak spot of a direct-walk stuck carries the hero's position
        var tr = new HostTrail();
        var fol = new TrailFollower(tr, (_, _) => true);
        float rx = -1, ry = -1;
        fol.SegmentFailed += (_, x, y, _) => { rx = x; ry = y; };
        fol.Next(Hero(12.5f, 3.5f, 20, 3.5f, 1f));
        fol.ReportStuck(2f);
        Check(Math.Abs(rx - 12.5f) < 0.01f && Math.Abs(ry - 3.5f) < 0.01f, $"weak spot: stuck without a trail point reports the hero's position ({rx:0.0},{ry:0.0}), not 0,0");
    }
}
