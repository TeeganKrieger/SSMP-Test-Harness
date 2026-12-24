using GlobalEnums;
using HarmonyLib;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// Keeps the mouse out of the game's hands: during play the game locks the cursor to its window, every frame, as soon as that window has the focus. On a PC
/// that is in use next to the test games the mouse was caught by whichever window came to the front while switching. The game reads no mouse during play.
/// </summary>
internal static class FreeMouse {
    private static HarnessSettings? _settings;

    public static void Patch(Harmony harmony, HarnessSettings settings) {
        _settings = settings;
        harmony.Patch(AccessTools.Method(typeof(InputHandler), "SetCursorEnabled"), new HarmonyMethod(typeof(FreeMouse), nameof(Instead)));
    }

    // Shown during play only: in menus the game takes a visible cursor for mouse input, and it would select whatever lies under it.
    private static bool Instead(bool isEnabled) {
        if (isEnabled || _settings?.FreeMouse.Value != true) return true;
        Cursor.lockState = CursorLockMode.None;
        var playing = GameManager.SilentInstance is { } gm && gm && gm.GameState == GameState.PLAYING;
        if (Cursor.visible != playing) Cursor.visible = playing;
        return false;
    }
}
