using Newtonsoft.Json.Linq;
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

    public static bool IsMultiplayerActive(JObject info) =>
        (string?) info["saveFolder"] == "multiplayer" && (bool?) info["separateSaves"] == true;

    /// <summary>True when the multiplayer folder is active, or (also pass-through) the override was given.</summary>
    public static bool Allowed(SsmpBridge ssmp, CommandRequest req, out JObject info) {
        info = ssmp.SaveInfo();
        return IsMultiplayerActive(info) || req.Bool("allowDefaultSaves") == true;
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
}
