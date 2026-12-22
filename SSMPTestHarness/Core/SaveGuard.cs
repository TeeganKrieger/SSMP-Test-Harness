using Newtonsoft.Json.Linq;
using System;
using System.IO;
using SSMPTestHarness.Game;
using SSMPTestHarness.Shared;
using SSMPTestHarness.Ssmp;

namespace SSMPTestHarness.Core;

/// <summary>
/// Protects the user's single-player (default folder) saves. Every command that can load, start, save or write a save
/// calls <see cref="Require"/> first and is refused (default_saves_protected) unless SSMP reports that its separate
/// multiplayer save folder is active. The only override is the explicit arg allowDefaultSaves=true; the daemon removes
/// that arg from every command unless it was started with HARNESS_ALLOW_DEFAULT_SAVES=1, so an agent cannot just pass it.
/// </summary>
internal static class SaveGuard {
    public const string Code = "default_saves_protected";

    /// <summary>Stable multiplayer folder: flag + active dir + SSMP still wants it (no swap-back pending). See SaveGuardPolicy.</summary>
    public static bool IsMultiplayerActive(JObject info) =>
        SaveGuardPolicy.IsStableMultiplayer((string?) info["saveFolder"], (bool?) info["separateSaves"],
            (string?) info["saveDir"], (string?) info["multiplayerSaveDir"], (bool?) info["wantMultiplayer"]);

    /// <summary>The override is honoured only if the GAME process was started with HARNESS_ALLOW_DEFAULT_SAVES (an arg alone is never enough).</summary>
    private static readonly bool EnvAllowsDefault =
        SaveGuardPolicy.EnvOverride(Environment.GetEnvironmentVariable("HARNESS_ALLOW_DEFAULT_SAVES"));

    /// <summary>True when the multiplayer folder is active, or (also pass-through) the override was given.</summary>
    public static bool Allowed(SsmpBridge ssmp, CommandRequest req, out JObject info) {
        info = ssmp.SaveInfo();
        return IsMultiplayerActive(info) || (EnvAllowsDefault && req.Bool("allowDefaultSaves") == true);
    }

    public static JObject Require(SsmpBridge ssmp, CommandRequest req, BepInEx.Logging.ManualLogSource? log = null) {
        if (Allowed(ssmp, req, out var info)) {
            if (!IsMultiplayerActive(info)) log?.LogWarning($"[{req.Command}] allowDefaultSaves=true: touching the DEFAULT save folder");
            return info;
        }

        throw new HarnessException(Code,
            $"{req.Command} refused: SSMP's multiplayer save folder is not active (saveFolder={info["saveFolder"] ?? "unknown"}, " +
            $"separateSaves={info["separateSaves"] ?? "unknown"}); this would read/write the user's single-player saves. " +
            "Use the open-multiplayer / host / join flows (or save/load ensureMultiplayer=true).", info);
    }

    public static string BackupRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssmp-harness", "default-save-backups");

    private static bool _backedUp;

    /// <summary>
    /// Before the first command of this game process that is not harmless: back up the default folder's saves (read
    /// only there). Refuses the command while that fails.
    /// </summary>
    private static void RequireBackup(SsmpBridge ssmp, BepInEx.Logging.ManualLogSource? log) {
        if (_backedUp) return;
        try {
            var (def, mp) = SessionCommands.Folders(ssmp);
            if (def == null) throw new IOException("the default save folder is unknown");
            var result = SaveBackup.Run(def, mp, BackupRoot, DateTime.UtcNow);
            _backedUp = true;
            log?.LogInfo(result.Created
                ? $"default saves backed up: {result.Files} file(s) to {result.Path}"
                : $"default saves backup up to date ({result.Files} file(s) {result.Path})");
        } catch (Exception e) {
            throw new HarnessException("default_backup_failed",
                $"refused: the default (single-player) saves could not be backed up: {e.Message}");
        }
    }

    /// <summary>
    /// Central command-level enforcement, run by the dispatcher before ANY handler: every command that can load, start or
    /// write a save (<see cref="SaveGuardPolicy.IsSaveTouching"/>) needs the stable multiplayer folder regardless of its
    /// args (via=ui|gm, ensureMultiplayer, ...). save/load with ensureMultiplayer=true is let through here so its handler
    /// can first open the multiplayer menu; the handler then re-checks (Require) right before loading.
    /// At the main menu, ui/click on slot/continue/new game/clear buttons and raw input are refused too.
    /// </summary>
    public static void Central(SsmpBridge ssmp, CommandRequest req, bool atMainMenu, BepInEx.Logging.ManualLogSource? log) {
        var cmd = req.Command;
        if (!SaveFilePolicy.IsHarmless(cmd)) RequireBackup(ssmp, log);
        if (SaveGuardPolicy.IsSaveTouching(cmd)) {
            var ensure = CommandDispatcher.Normalize(cmd) == "save/load" && (req.Bool("ensureMultiplayer") ?? true);
            if (!ensure) Require(ssmp, req, log);
            return;
        }

        if (atMainMenu && SaveGuardPolicy.IsMenuSlotRisk(cmd, req.Str("text"), req.Str("label"),
                string.IsNullOrEmpty(req.Str("text")) && string.IsNullOrEmpty(req.Str("label")))) {
            Require(ssmp, req, log);
        }
    }
}
