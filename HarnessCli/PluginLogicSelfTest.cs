using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness selftest` part for Unity-free plugin logic: the menu-return tracker (V7) and the runtime Debug log filter.</summary>
public static class PluginLogicSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        MenuReturn();
        DebugFilter();
        return _failures;
    }

    private static void MenuReturn() {
        var t0 = new DateTime(2026, 12, 21, 3, 0, 0, DateTimeKind.Utc);
        DateTime At(double s) => t0.AddSeconds(s);

        // V7: the harness' own return fires gm_return_hook but never main_menu_reached; once the menu is reached the mark is gone.
        var t = new MenuReturnTracker();
        t.Stage("gm_return_hook", At(0));
        t.GameState("EXITING_LEVEL", At(0.3));
        Check(t.InFlight(At(1), 45, false, out var stage, out _) && stage == "gm_return_hook", "menu-return: a gm_return_hook stage is in flight while the game leaves the level");
        t.GameState("MAIN_MENU", At(5));
        Check(!t.InFlight(At(5.1), 45, false, out stage, out _) && stage == "gm_return_hook" && t.ClearedBy == "menu_reached", "menu-return: reaching the main menu ends the return (lastStage kept for display)");
        t.GameState("MAIN_MENU", At(6));
        t.GameState("PLAYING", At(20));
        Check(!t.InFlight(At(21), 45, false, out _, out _), "menu-return: after a re-join (PLAYING) no return is in flight (was: stuck 30-45 s)");

        // a return started by the harness is visible at once (before its first yield), so a second concurrent menu/main joins it
        t = new MenuReturnTracker();
        t.GameState("PLAYING", At(0));
        t.OwnStart(At(1));
        Check(t.InFlight(At(1.01), 45, true, out stage, out _) && stage == "harness_start", "menu-return: an own return is in flight immediately (concurrent callers join it)");
        t.Stage("gm_return_hook", At(1.2));
        Check(t.InFlight(At(2), 45, false, out _, out _), "menu-return: still in flight after SSMP's hook for it");
        t.GameState("MAIN_MENU", At(6));
        Check(!t.InFlight(At(6.2), 45, false, out _, out _), "menu-return: own return ends at the main menu");

        // SSMP's own return: finished stages end it
        t = new MenuReturnTracker();
        t.Stage("start", At(0));
        t.Stage("skipped_already_returning", At(1));
        Check(t.InFlight(At(2), 45, false, out stage, out _) && stage == "start", "menu-return: skipped_already_returning says nothing about the running return");
        t.Stage("main_menu_reached", At(5));
        Check(!t.InFlight(At(5.1), 45, false, out stage, out _) && stage == "main_menu_reached", "menu-return: main_menu_reached ends it");
        t.Stage("start", At(10));
        t.Stage("main_menu_timeout", At(40));
        Check(!t.InFlight(At(40.1), 45, false, out _, out _), "menu-return: main_menu_timeout ends it");

        // stale mark while the game sits in settled gameplay: cleared after 8 s (a real return leaves PLAYING within moments); not before
        t = new MenuReturnTracker();
        t.GameState("PLAYING", At(0));
        t.Stage("gm_return_hook", At(1));
        Check(t.InFlight(At(4), 45, true, out _, out _), "menu-return: a young mark in PLAYING (the return saves first) still counts");
        Check(!t.InFlight(At(10), 45, true, out _, out _) && t.ClearedBy == "settled_gameplay", "menu-return: a mark older than 8 s while the game sits in PLAYING is stale");
        t.Stage("gm_return_hook", At(11));
        Check(t.InFlight(At(12), 45, false, out _, out _), "menu-return: a new hook marks again");
        Check(!t.InFlight(At(60), 45, false, out _, out _) && t.ClearedBy == "max_age", "menu-return: max age still ends a mark");
        t.OwnStart(At(70));
        t.Clear("test");
        Check(!t.InFlight(At(70.1), 45, false, out _, out _), "menu-return: Clear forgets the mark");

        // a session starting from the main menu: a mark that predates it is stale even without having seen MAIN_MENU again
        t = new MenuReturnTracker();
        t.GameState("MAIN_MENU", At(0));
        t.Stage("gm_return_hook", At(1)); // e.g. a force-menu reload from the menu
        t.GameState("ENTERING_LEVEL", At(2));
        Check(!t.InFlight(At(3), 45, false, out _, out _) && t.ClearedBy == "new_session", "menu-return: leaving the main menu is a new session, the older mark is dropped");
    }

    private static void DebugFilter() {
        var f = new DebugLogFilter();
        Check(!f.Enabled && !f.Matches("SSMP", "Debug", "Tool 'Straight Pin' FSM path (x) => 1 spawn(s)", 0), "debug-log: off by default, nothing matches");
        f.Set("Tool '.*' FSM path");
        Check(f.Enabled && f.Matches("SSMP", "Debug", "[SSMP.Animation.Effects.Tools.FsmToolReplica] Tool 'Straight Pin' FSM path (Throw): a => 1 spawn(s)", 1), "debug-log: matches an SSMP Debug line (regex, case-insensitive)");
        Check(!f.Matches("SSMP", "Info", "Tool 'x' FSM path", 1.1), "debug-log: Info lines are not touched (PushLogs handles those) unless anyLevel");
        Check(!f.Matches("BepInEx", "Debug", "Tool 'x' FSM path", 1.2), "debug-log: other log sources are ignored by default (source ^SSMP)");
        Check(!f.Matches("SSMP", "Debug", "unrelated line", 1.3), "debug-log: non-matching lines are ignored");
        f.Set("fsm path", "^BepInEx$", true);
        Check(f.Matches("BepInEx", "Info", "Tool 'x' FSM path", 2), "debug-log: source and anyLevel are adjustable");
        f.Set("*FSM path*"); // a glob is accepted like for every `match`
        Check(f.Matches("SSMP", "Debug", "Tool 'x' FSM path", 3), "debug-log: a glob with * is read as a glob when it is no valid regex");
        var bad = false;
        try { f.Set("([unclosed"); } catch (ArgumentException) { bad = true; }
        Check(bad && f.Enabled, "debug-log: an invalid regex is refused and keeps the previous setting");
        f.Set("x");
        var passed = 0;
        for (var i = 0; i < 500; i++) if (f.Matches("SSMP", "Debug", "x " + i, 10 + i * 0.001)) passed++;
        Check(passed == DebugLogFilter.MaxPerSecond && f.Status().capped == 500 - DebugLogFilter.MaxPerSecond, "debug-log: forwarding is capped per second and the rest is counted");
        Check(f.Matches("SSMP", "Debug", "x again", 12), "debug-log: the cap is per one-second window");
        f.Off();
        Check(!f.Enabled && !f.Matches("SSMP", "Debug", "x", 13), "debug-log: off again at runtime");
    }
}
