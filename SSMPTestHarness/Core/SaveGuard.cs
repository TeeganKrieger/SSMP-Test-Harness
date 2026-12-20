using Newtonsoft.Json.Linq;
using System;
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

    /// <summary>
    /// Central command-level enforcement, run by the dispatcher before ANY handler: every command that can load, start or
    /// write a save (<see cref="SaveGuardPolicy.IsSaveTouching"/>) needs the stable multiplayer folder regardless of its
    /// args (via=ui|gm, ensureMultiplayer, ...). save/load with ensureMultiplayer=true is let through here so its handler
    /// can first open the multiplayer menu; the handler then re-checks (Require) right before loading.
    /// At the main menu, ui/click on slot/continue/new game/clear buttons and raw input are refused too.
    /// </summary>
    public static void Central(SsmpBridge ssmp, CommandRequest req, bool atMainMenu, BepInEx.Logging.ManualLogSource? log) {
        var cmd = req.Command;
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
