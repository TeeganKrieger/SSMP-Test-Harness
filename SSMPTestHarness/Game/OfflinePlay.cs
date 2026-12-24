using System;
using GlobalEnums;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using SSMPTestHarness.Ssmp;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// offline/allow: play on without a connection, for measuring the game without the mod's sync (`harness memory-loop --offline`). SSMP's "Playing without a
/// connection" check is skipped only while <see cref="OfflinePlayPolicy"/> holds; it is asked for, and ends with the next return to the main menu.
/// </summary>
internal static class OfflinePlay {
    private static SsmpBridge? _ssmp;
    private static bool _patched, _asked, _used, _folder, _connected;
    private static float _nextLook;

    public static void Register(HarnessPlugin plugin, CommandDispatcher d) => d.RegisterSync("offline/allow",
        "Let this game stay in gameplay without a connection (SSMP would return it to the main menu). Only holds in a hidden slot 5..8 of the multiplayer " +
        "save folder; ends by itself at the next main menu. Args: on=true.", req => {
            _ssmp = plugin.Ssmp;
            var on = req.Bool("on") ?? true;
            if (on && !_patched) {
                var check = AccessTools.Method(AccessTools.TypeByName("SSMP.Ui.UiManager"), "CheckSessionLost");
                if (check == null) throw new HarnessException("offline_unavailable", "SSMP's connection check (UiManager.CheckSessionLost) was not found");
                new Harmony(HarnessPlugin.Id + ".offline").Patch(check, prefix: new HarmonyMethod(typeof(OfflinePlay), nameof(CheckPrefix)));
                _patched = true;
            }

            (_asked, _used, _nextLook) = (on, false, 0);
            return new JObject { ["allowed"] = _asked };
        });

    private static bool CheckPrefix() {
        if (!_asked) return true;
        var gm = GameManager.SilentInstance;
        if (gm == null || _ssmp == null) return true;
        if (gm.GameState == GameState.MAIN_MENU) {
            if (_used) _asked = false;
            return true;
        }

        // the folder cannot change during gameplay; asking every frame would only make garbage in what is being measured
        if (Time.unscaledTime >= _nextLook) {
            _nextLook = Time.unscaledTime + 1f;
            _folder = HiddenSlots.Active(_ssmp);
            _connected = (bool?) _ssmp.Status()["connected"] == true;
        }

        if (!OfflinePlayPolicy.Stays(_asked, gm.GameState.ToString(), gm.profileID, _folder, _connected)) return true;
        _used = true;
        return false;
    }
}
