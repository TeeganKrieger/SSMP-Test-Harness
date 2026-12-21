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
        "save/load", "ssmp/host", "ssmp/connect", "playerdata/set", "playerdata/restore", "playerdata/undo",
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
            !string.Equals(Norm(activeDir), Norm(multiplayerDir), StringComparison.Ordinal)) return false;
        return true;
    }

    private static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');

    /// <summary>Whether the plugin process itself was started with the explicit default-saves override (env, not an arg).</summary>
    public static bool EnvOverride(string? env) => env is "1" or "true" or "yes";
}
