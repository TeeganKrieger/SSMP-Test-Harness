using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness selftest`: checks of the Unity-free logic shared with the plugin (no game needed).</summary>
public static class SelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        RowLabels();
        Simplify();
        Grid();
        Goto();
        AssertionOps();
        Climb();
        Console.WriteLine(_failures == 0 ? "all selftests passed" : $"{_failures} selftest(s) failed");
        return _failures == 0 ? 0 : 1;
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
}
