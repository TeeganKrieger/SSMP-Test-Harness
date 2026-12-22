using System;
using BepInEx.Logging;
using HarmonyLib;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using SSMPTestHarness.Ssmp;

namespace SSMPTestHarness.Game;

/// <summary>
/// The hidden multiplayer save slots 5 and 6 (test harness only, no UI). The game's own file names already work for any number (user{N}.dat, Restore_Points{N});
/// only <c>Platform.IsSaveSlotIndexValid</c> stops at 4. It is patched to accept 5 and 6 while SSMP's multiplayer save folder is stably active, asked again at
/// every call. With the default (single-player) folder the game's answer is unchanged.
/// </summary>
internal static class HiddenSlots {
    private static SsmpBridge? _ssmp;

    /// <summary>Why the hidden slots cannot be used (patch failed), null = patched.</summary>
    private static string? _unavailable = "the game is not patched";

    public static void Patch(Harmony harmony, SsmpBridge ssmp, ManualLogSource log) {
        _ssmp = ssmp;
        try {
            harmony.Patch(AccessTools.Method(typeof(Platform), "IsSaveSlotIndexValid"), postfix: new HarmonyMethod(typeof(HiddenSlots), nameof(IsValidPostfix)));
            harmony.Patch(AccessTools.Method(typeof(GameManager), "SetLoadedGameData", new[] { typeof(SaveGameData), typeof(int) }), postfix: new HarmonyMethod(typeof(HiddenSlots), nameof(LoadedPostfix)));
            _unavailable = null;
        } catch (Exception e) {
            _unavailable = "patching the game failed: " + e.Message;
            log.LogError($"Hidden save slots 5/6 unavailable: {e}");
        }
    }

    /// <summary>SSMP's multiplayer save folder is stably active right now (false when that cannot be told).</summary>
    public static bool Active(SsmpBridge ssmp) {
        try {
            return SaveGuard.IsMultiplayerActive(ssmp.SaveInfo());
        } catch (Exception) {
            return false;
        }
    }

    /// <summary>Throws bad_args unless the slot may be loaded / started now: 1..4, or 5/6 with the multiplayer folder active and the game patched.</summary>
    public static void RequireSlot(SsmpBridge ssmp, int slot) {
        var hidden = SaveSnapshotPolicy.IsHiddenSlot(slot);
        if (SaveSnapshotPolicy.CheckSlot(slot, hidden && Active(ssmp)) is { } bad) throw new HarnessException("bad_args", bad);
        if (hidden && _unavailable != null) throw new HarnessException("hidden_slots_unavailable", $"slot {slot} cannot be used: {_unavailable}");
    }

    private static void IsValidPostfix(int __0, ref bool __result) =>
        __result = SaveSnapshotPolicy.GameSlotValid(__0, __result, () => _ssmp != null && Active(_ssmp));

    // A save copied from another slot still carries that slot's PlayerData.profileID until it is saved again.
    private static void LoadedPostfix(SaveGameData __0, int __1) {
        if (SaveSnapshotPolicy.IsHiddenSlot(__1) && __0?.playerData != null) __0.playerData.profileID = __1;
    }
}
