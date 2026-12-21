using System;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Pure logic (selftested) behind "a return to the main menu is in flight". Inputs: SSMP's menu_return stages (start, gm_return_hook,
/// ui_return_hook, game_manager_returned, main_menu_reached, main_menu_timeout, skipped_already_returning), a return started by the
/// harness itself (menu/main, game/force-menu) and the observed game state.
///
/// Session 22 (V7): the harness' own `gm.ReturnToMainMenu` fires SSMP's gm_return_hook but never SSMP's main_menu_reached, so the last
/// stage stayed "gm_return_hook" for 45 s and every later menu/main (after a re-join the game was PLAYING again) counted as a duplicate of a
/// return that had long finished. Now the mark is cleared as soon as the main menu (Menu_Title) is reached, when a new game session starts
/// (the state leaves MAIN_MENU), by a finished stage, or when the game sits in settled gameplay for a while (a real return leaves it at once).
/// </summary>
internal sealed class MenuReturnTracker {
    private readonly object _lock = new();
    private string? _lastStage;
    private DateTime _lastStageAt;
    private bool _active;
    private DateTime _activeAt;
    private string? _lastGameState;
    private string? _clearedBy;

    /// <summary>A menu_return stage of SSMP (the plugin passes the event's data.stage).</summary>
    public void Stage(string? stage, DateTime now) {
        if (string.IsNullOrEmpty(stage) || stage == "skipped_already_returning") return; // says nothing about the running one
        lock (_lock) {
            _lastStage = stage;
            _lastStageAt = now;
            if (stage is "main_menu_reached" or "main_menu_timeout") {
                _active = false;
                _clearedBy = stage;
                return;
            }

            _active = true;
            _activeAt = now;
            _clearedBy = null;
        }
    }

    /// <summary>A return started by the harness itself (before its first yield, so a concurrent caller sees it).</summary>
    public void OwnStart(DateTime now) {
        lock (_lock) {
            _lastStage = "harness_start";
            _lastStageAt = now;
            _active = true;
            _activeAt = now;
            _clearedBy = null;
        }
    }

    /// <summary>The observed game state (polled every 0.25 s). The main menu ends a return; leaving the main menu is a new session.</summary>
    public void GameState(string? state, DateTime now) {
        lock (_lock) {
            var prev = _lastGameState;
            _lastGameState = state;
            if (!_active || state == null) return;
            if (state == "MAIN_MENU") {
                _active = false;
                _clearedBy = "menu_reached";
            } else if (prev == "MAIN_MENU") {
                // A return that is still marked while the game left the main menu started before this session: stale.
                _active = false;
                _clearedBy = "new_session";
            }
        }
    }

    /// <summary>Forgets the mark (stale / hung return that was given up).</summary>
    public void Clear(string reason) {
        lock (_lock) {
            _active = false;
            _clearedBy = reason;
        }
    }

    /// <summary>
    /// True while a return is marked and younger than <paramref name="maxAgeSec"/>. <paramref name="settledGameplay"/> = the game sits in
    /// PLAYING/PAUSED/CUTSCENE outside a scene transition: a real return leaves that state within moments (it saves first, at most a few seconds),
    /// so a mark older than <paramref name="settledAfterSec"/> there is stale and is cleared here.
    /// </summary>
    public bool InFlight(DateTime now, double maxAgeSec, bool settledGameplay, out string? stage, out double ageSec, double settledAfterSec = 8) {
        lock (_lock) {
            stage = _lastStage;
            ageSec = stage == null ? 0 : (now - _lastStageAt).TotalSeconds;
            if (!_active) return false;
            var activeAge = (now - _activeAt).TotalSeconds;
            if (activeAge >= maxAgeSec) { _active = false; _clearedBy = "max_age"; return false; }
            if (settledGameplay && activeAge >= settledAfterSec) { _active = false; _clearedBy = "settled_gameplay"; return false; }
            return true;
        }
    }

    /// <summary>Why the last mark was cleared (null while active or never set): for logs and status.</summary>
    public string? ClearedBy {
        get { lock (_lock) return _clearedBy; }
    }
}
