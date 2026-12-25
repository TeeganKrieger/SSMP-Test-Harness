using System;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Unity-free decision logic of the save guard (selftested). The plugin's SaveGuard feeds it the observed state.
///
/// Rule: a command that can load, start, write or overwrite a save may only run when SSMP's multiplayer save folder is
/// STABLY active: the flag says multiplayer, the active save dir is the multiplayer dir, AND SSMP currently wants it
/// (no swap-back to the default folder pending: SSMP swaps the folder asynchronously, once per frame, whenever the
/// multiplayer flow ends, e.g. when the multiplayer menu is closed). This is enforced centrally in the dispatcher for
/// every command in <see cref="IsSaveTouching"/>, independent of args such as via=ui|gm, so no command variant can skip it.
/// </summary>
public static class SaveGuardPolicy {
    /// <summary>Commands that can load/start/write/overwrite a save slot when run (or whose args can request it).</summary>
    private static readonly string[] SaveTouching = [
        "saves/swap-test", "save/load", "ssmp/host", "ssmp/connect", "playerdata/set", "playerdata/restore", "playerdata/undo",
        "scenedata/set", "scenedata/restore", "tools/equip", "tools/unlock", "crest/equip", "quest/set", "quest/restore"
    ];

    // ui/click targets that start/load/clear/overwrite a slot from the menus.
    private static readonly Regex SlotClick = new(@"(slot|continue|start\s*game|new\s*game|clear|delete|restore|overwrite|erase|^\s*(yes|ok)\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsSaveTouching(string command) {
        var c = command.Trim().Trim('/').Replace('.', '/').ToLowerInvariant();
        foreach (var s in SaveTouching) if (c == s) return true;
        return false;
    }

    /// <summary>ui/click and input at the main menu can pick a slot: guarded whenever the multiplayer folder is not stable.</summary>
    public static bool IsMenuSlotRisk(string command, string? clickText, string? clickLabel, bool hasIndexOnly) {
        var c = command.Trim().Trim('/').Replace('.', '/').ToLowerInvariant();
        if (c == "input") return true;
        if (c != "ui/click") return false;
        if (hasIndexOnly) return true;
        return (clickText != null && SlotClick.IsMatch(clickText)) || (clickLabel != null && SlotClick.IsMatch(clickLabel));
    }

    /// <summary>
    /// True only when the multiplayer folder is active and cannot swap back. <paramref name="wantMultiplayer"/> null =
    /// unknown (older SSMP): then the dirs alone decide.
    /// </summary>
    public static bool IsStableMultiplayer(string? saveFolder, bool? separateSaves, string? activeDir, string? multiplayerDir, bool? wantMultiplayer) {
        if (saveFolder != "multiplayer" || separateSaves != true) return false;
        if (wantMultiplayer == false) return false;
        if (activeDir != null && multiplayerDir != null &&
            !string.Equals(Norm(activeDir), Norm(multiplayerDir), StringComparison.Ordinal) &&
            !IsWorldCache(Norm(activeDir), Norm(multiplayerDir))) return false;
        return true;
    }

    /// <summary>
    /// The save folder of a world session (world-bound saves): "worlds-cache" inside the multiplayer folder, directly or
    /// below it (an own folder per instance).
    /// </summary>
    private static bool IsWorldCache(string active, string multiplayer) =>
        active.StartsWith(multiplayer + "/", StringComparison.Ordinal) && !active.Contains("/../") &&
        active.EndsWith("/worlds-cache", StringComparison.Ordinal);

    private static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');

    /// <summary>Whether the plugin process itself was started with the explicit default-saves override (env, not an arg).</summary>
    public static bool EnvOverride(string? env) => env is "1" or "true" or "yes";
}

/// <summary>
/// Which default-folder files count as saves (alert and backup), and which commands stay allowed while a save alert is
/// unacknowledged.
/// </summary>
public static class SaveFilePolicy {
    // userN.dat, userN.dat.bak*, versioned userN_1.2.3.dat and the randomizer's copies.
    private static readonly Regex SlotFile = new(@"^(randomizer_)?user\d+[^/]*\.dat([^/]*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Restore_Points1/..., Randomizer_Restore_Points1/...
    private static readonly Regex SaveDir = new(@"^(Restore_Points|Randomizer_)[^/]*/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Path relative to the default save folder. modsettings*.json, shared.dat*, steam_autocloud.vdf never count.</summary>
    public static bool IsSaveFile(string relativeName) {
        var n = relativeName.Replace('\\', '/').TrimStart('/');
        var file = n.Substring(n.LastIndexOf('/') + 1);
        if (file.StartsWith("modsettings", StringComparison.OrdinalIgnoreCase) && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
        if (file.StartsWith("shared.dat", StringComparison.OrdinalIgnoreCase)) return false;
        if (file.Equals("steam_autocloud.vdf", StringComparison.OrdinalIgnoreCase)) return false;
        return SaveDir.IsMatch(n) || (n.IndexOf('/') < 0 && SlotFile.IsMatch(n));
    }

    /// <summary>
    /// Reads, and the ways out of a session. An allow list, so a new command is refused until it is listed here.
    /// </summary>
    private static readonly string[] Harmless = [
        "status", "help", "ping", "log", "events", "events/debug-log", "screenshot", "perf", "perf/fps-cap", "time",
        "saves/hash", "saves/backups", "save/read", "save/snapshots", "world/list", "world/snapshots", "playerdata/get", "quest/get", "quest/snapshot",
        "scenedata/get", "scenedata/list-candidates", "scenes/list", "scene/map", "arena/state", "arena/probe",
        "companion/status", "companion/stop", "crest/list", "tools/list", "display/state", "display/window", "entities",
        "fsm/dump", "fsm/list", "fsm/state", "fsm/vars", "fsm/full-snapshot", "go/find", "hero/position", "input/actions",
        "input/clear", "reflect/get", "reflect/denylist", "ssmp/status", "ssmp/players", "ssmp/disconnect",
        "ssmp/close-menu", "menu/main", "game/force-menu", "game/quit", "ui/list", "ui/label", "ui/wait", "wait/until",
        "visual/record", "visual/read", "visual/view", "screen/record", "screen/read"
    ];

    public static bool IsHarmless(string command) {
        var c = command.Trim().Trim('/').Replace('.', '/').ToLowerInvariant();
        foreach (var h in Harmless) if (c == h) return true;
        return false;
    }
}
