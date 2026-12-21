using System;
using System.Collections.Generic;
using System.Linq;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Unity-free rules of display/window (selftested): mode names and their UnityEngine.FullScreenMode values, size limits, the window title, which Unity player prefs
/// ("Screenmanager ...") the harness saves before it changes the window and puts back afterwards, and when the held mode must be re-applied.
///
/// From the game's code (decompiled): the game's OWN display setting is gs.fullScreen, saved as "VidFullscreen" in its player prefs (GameSettings.SaveVideoSettings, only called
/// from the video options menu: UIManager lines ~2087/2091) and applied only by MenuSetting.UpdateSetting (menu click). display/window never touches gs.fullScreen. What it can change
/// are Unity's own "Screenmanager ..." player prefs, which the Windows player writes when the screen mode or size changes (not verifiable here, see <see cref="PlayerPrefKeys"/>);
/// those are saved before the first change and put back on display/window mode=release and when the game quits.
/// The game itself calls Screen.SetResolution(w, h, true) (= exclusive fullscreen) in GameSettings.LoadVideoSettings (-resetres), CinematicPlayer.SetScreenToMatchVideo and
/// CinematicSequence (video start): the held mode is re-applied every frame it differs.
/// </summary>
public static class DisplayPolicy {
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;
    public const int MinWidth = 640;
    public const int MinHeight = 360;
    public const int MaxWidth = 7680;
    public const int MaxHeight = 4320;
    public const int MaxTitleLength = 80;

    // UnityEngine.FullScreenMode values
    public const int ExclusiveFullScreen = 0;
    public const int FullScreenWindow = 1;
    public const int MaximizedWindow = 2;
    public const int Windowed = 3;

    /// <summary>Unity's screen manager prefs (ints in the registry on Windows). Unity-version dependent: the keys that exist at capture time are saved, the others are ignored.</summary>
    public static readonly string[] PlayerPrefKeys = {
        "Screenmanager Resolution Width", "Screenmanager Resolution Height", "Screenmanager Resolution Window Width", "Screenmanager Resolution Window Height",
        "Screenmanager Fullscreen mode", "Screenmanager Is Fullscreen mode", "Screenmanager Resolution Use Native",
        "Screenmanager Window Position X", "Screenmanager Window Position Y"
    };

    /// <summary>Null = valid; <paramref name="mode"/> = windowed | borderless | fullscreen (aliases accepted). Release / restore are not modes (see <see cref="IsRelease"/>).</summary>
    public static string? CheckMode(string? text, out string mode) {
        mode = "";
        var t = (text ?? "").Trim().ToLowerInvariant();
        switch (t) {
            case "windowed": case "window": mode = "windowed"; return null;
            case "borderless": case "fullscreenwindow": case "fullscreen-window": case "borderless-window": mode = "borderless"; return null;
            case "fullscreen": case "exclusive": case "exclusivefullscreen": mode = "fullscreen"; return null;
            case "": return "mode is empty (windowed | borderless | fullscreen | release)";
            default: return $"unknown mode '{text}' (windowed | borderless | fullscreen | release)";
        }
    }

    public static bool IsRelease(string? text) => (text ?? "").Trim().ToLowerInvariant() is "release" or "restore" or "off" or "original";

    public static int UnityMode(string mode) => mode switch { "windowed" => Windowed, "borderless" => FullScreenWindow, "fullscreen" => ExclusiveFullScreen, _ => -1 };

    public static string ModeName(int unityMode) => unityMode switch {
        Windowed => "windowed", FullScreenWindow => "borderless", ExclusiveFullScreen => "fullscreen", MaximizedWindow => "maximized", _ => "unknown"
    };

    /// <summary>Null = valid. Both or neither of width/height; neither = the current size is kept (the default size when the window was not windowed before).</summary>
    public static string? CheckSize(int? width, int? height, out int w, out int h) {
        w = h = 0;
        if (width == null && height == null) return null;
        if (width == null || height == null) return "give width and height together";
        if (width < MinWidth || width > MaxWidth) return $"width must be {MinWidth}..{MaxWidth}";
        if (height < MinHeight || height > MaxHeight) return $"height must be {MinHeight}..{MaxHeight}";
        w = width.Value;
        h = height.Value;
        return null;
    }

    /// <summary>Window title for an instance: "pc-a-2 - original title"; control characters dropped, length capped, empty instance = the original title unchanged.</summary>
    public static string Title(string? instance, string? original) {
        var name = new string((instance ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        var orig = new string((original ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length == 0) return orig;
        var t = orig.StartsWith(name + " - ", StringComparison.Ordinal) ? orig : orig.Length == 0 ? name : name + " - " + orig;
        return t.Length <= MaxTitleLength ? t : t.Substring(0, MaxTitleLength);
    }

    /// <summary>
    /// True when the held mode has to be applied again: the mode differs from the wanted one (the game's video code flipped it to exclusive fullscreen, ...).
    /// The size is NOT compared (the user may resize or drag the window); a re-apply uses the last size seen while the mode was right.
    /// </summary>
    public static bool NeedsReapply(int wantedMode, int currentMode) => wantedMode != currentMode;

    /// <summary>
    /// What to write back to the player prefs: for every key whose current value differs from the saved original, set it back (original present) or delete it
    /// (it did not exist when the original was captured). Keys that already match need nothing. <paramref name="original"/> null value = the key was absent.
    /// </summary>
    public static List<(string Key, bool Delete, int Value)> RestoreOps(IReadOnlyDictionary<string, int?> original, IReadOnlyDictionary<string, int?> current) {
        var ops = new List<(string, bool, int)>();
        foreach (var kv in original.OrderBy(k => k.Key, StringComparer.Ordinal)) {
            current.TryGetValue(kv.Key, out var now);
            if (now == kv.Value) continue;
            if (kv.Value == null) ops.Add((kv.Key, true, 0));
            else ops.Add((kv.Key, false, kv.Value.Value));
        }

        return ops;
    }
}
