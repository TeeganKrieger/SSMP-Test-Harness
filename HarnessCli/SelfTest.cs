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
}
