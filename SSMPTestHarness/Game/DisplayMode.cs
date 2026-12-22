using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// display/window and display/state: window mode (windowed with a normal title bar / borderless / exclusive fullscreen) and size at runtime, held while active.
///
/// What the game does (decompiled, see <see cref="DisplayPolicy"/>): Screen.SetResolution(w, h, true) in GameSettings.LoadVideoSettings (-resetres only), CinematicPlayer.SetScreenToMatchVideo
/// and CinematicSequence (every video that is not already Native resolution): that flips a windowed game to exclusive fullscreen. So while a mode is held, <see cref="Tick"/> (every frame, cheap)
/// compares Screen.fullScreenMode with the held mode and applies it again (with the last size seen while the mode was right). The size itself is not enforced: the window can be dragged and resized by hand.
///
/// What is saved: the game's own setting is gs.fullScreen ("VidFullscreen"), written only by the video options menu; nothing here touches it. Unity's own "Screenmanager ..." player prefs
/// (written by the Windows player when mode or size change, NOT verifiable from the code) are saved before the first change, into a journal file (first writer wins, so an instance that
/// starts later does not take the already changed values as original) and put back on mode=release and on game quit. A crash leaves the changed prefs; mode=release on any instance puts them back from the journal.
/// Unverified: whether Unity rewrites those prefs after Application.quitting (then the restore at quit can be overwritten, release before quitting is certain).
/// </summary>
internal static class DisplayMode {
    private static EventLog? _events;
    private static Func<string?>? _instance;
    private static bool _active;
    private static int _wantMode;
    private static int _w, _h;                    // last size seen while the mode was right
    private static int _graceUntilFrame;
    private static int _reapplies;
    private static float _lastEvent = -100f;

    // originals (this process)
    private static bool _haveOriginal;
    private static int _origMode, _origW, _origH;
    private static string? _origTitle;
    private static string? _titleSet;
    private static Dictionary<string, int?>? _origPrefs;

    public static bool Active => _active;

    public static void Start(EventLog events, Func<string?> instanceName) {
        _events = events;
        _instance = instanceName;
    }

    // Journal -----------------------------------------------------------------------------------------------------------------------

    internal static string JournalPath() {
        var env = Environment.GetEnvironmentVariable("SSMP_HARNESS_DISPLAY_JOURNAL");
        if (!string.IsNullOrWhiteSpace(env)) return env!.Trim();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? "" : Path.Combine(local, "ssmp-harness", "display-originals.json");
    }

    private static Dictionary<string, int?> ReadPrefs() {
        var d = new Dictionary<string, int?>();
        foreach (var k in DisplayPolicy.PlayerPrefKeys) d[k] = PlayerPrefs.HasKey(k) ? PlayerPrefs.GetInt(k) : (int?) null;
        return d;
    }

    private static JObject? ReadJournal() {
        try {
            var path = JournalPath();
            return path.Length > 0 && File.Exists(path) ? JObject.Parse(File.ReadAllText(path, Encoding.UTF8)) : null;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>A journal of an earlier run that was never put back (restoredUtc null) and is younger than a day holds the true originals; otherwise the current values are captured.</summary>
    private static Dictionary<string, int?> CaptureOriginalPrefs() {
        var j = ReadJournal();
        if (j != null && j["restoredUtc"] == null && j["capturedUtc"] != null && DateTime.TryParse((string?) j["capturedUtc"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) &&
            DateTime.UtcNow - at.ToUniversalTime() < TimeSpan.FromHours(24) && j["prefs"] is JObject kept) {
            var d = new Dictionary<string, int?>();
            foreach (var p in kept.Properties()) d[p.Name] = p.Value.Type == JTokenType.Null ? null : p.Value.Value<int>();
            return d;
        }

        var cur = ReadPrefs();
        try {
            var path = JournalPath();
            if (path.Length > 0) {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var o = new JObject {
                    ["capturedUtc"] = DateTime.UtcNow.ToString("o"), ["instance"] = _instance?.Invoke(), ["restoredUtc"] = null,
                    ["fullScreenMode"] = (int) Screen.fullScreenMode, ["width"] = Screen.width, ["height"] = Screen.height,
                    ["prefs"] = new JObject(cur.ConvertToJObject())
                };
                File.WriteAllText(path + ".tmp", o.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
                else File.Move(path + ".tmp", path);
            }
        } catch (Exception) {
            // the journal is a safety net; the in-memory originals still work
        }

        return cur;
    }

    private static IEnumerable<JProperty> ConvertToJObject(this Dictionary<string, int?> d) {
        foreach (var kv in d) yield return new JProperty(kv.Key, kv.Value == null ? JValue.CreateNull() : new JValue(kv.Value.Value));
    }

    private static int RestorePrefs(Dictionary<string, int?> original) {
        var ops = DisplayPolicy.RestoreOps(original, ReadPrefs());
        foreach (var (key, delete, value) in ops) {
            if (delete) PlayerPrefs.DeleteKey(key);
            else PlayerPrefs.SetInt(key, value);
        }

        if (ops.Count > 0) PlayerPrefs.Save();
        try {
            var j = ReadJournal();
            var path = JournalPath();
            if (j != null && path.Length > 0) {
                j["restoredUtc"] = DateTime.UtcNow.ToString("o");
                File.WriteAllText(path, j.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
            }
        } catch (Exception) {
            // best effort
        }

        return ops.Count;
    }

    // Window ------------------------------------------------------------------------------------------------------------------------

    public static JObject Set(string mode, int? width, int? height, bool setTitle, string? title) {
        var unityMode = DisplayPolicy.UnityMode(mode);
        if (!_haveOriginal) {
            _origMode = (int) Screen.fullScreenMode;
            _origW = Screen.width;
            _origH = Screen.height;
            _origPrefs = CaptureOriginalPrefs();
            _haveOriginal = true;
        }

        int w, h;
        if (unityMode == DisplayPolicy.Windowed) {
            w = width ?? (Screen.fullScreenMode == FullScreenMode.Windowed ? Screen.width : DisplayPolicy.DefaultWidth);
            h = height ?? (Screen.fullScreenMode == FullScreenMode.Windowed ? Screen.height : DisplayPolicy.DefaultHeight);
        } else {
            var desktop = Screen.currentResolution;
            w = desktop.width;
            h = desktop.height;
        }

        _wantMode = unityMode;
        _w = w;
        _h = h;
        _active = true;
        Screen.SetResolution(w, h, (FullScreenMode) unityMode);
        _graceUntilFrame = Time.frameCount + 3;
        if (setTitle) SetTitle(title);
        _events?.AddState("display_window", new JObject { ["mode"] = mode, ["width"] = w, ["height"] = h, ["title"] = _titleSet });
        return State();
    }

    public static JObject Release(string reason) {
        var wasActive = _active;
        _active = false;
        var restoredPrefs = 0;
        if (_haveOriginal) {
            try {
                Screen.SetResolution(_origW, _origH, (FullScreenMode) _origMode);
            } catch (Exception) {
                // best effort
            }

            if (_origTitle != null && _titleSet != null) WinTitle.Set(_origTitle);
            _titleSet = null;
            if (_origPrefs != null) restoredPrefs = RestorePrefs(_origPrefs);
            _haveOriginal = false;
            _origPrefs = null;
        } else {
            // not active in this process: a journal of an earlier run (crash) may still be waiting to be put back
            var j = ReadJournal();
            if (j != null && j["restoredUtc"] == null && j["prefs"] is JObject kept) {
                var d = new Dictionary<string, int?>();
                foreach (var p in kept.Properties()) d[p.Name] = p.Value.Type == JTokenType.Null ? null : p.Value.Value<int>();
                restoredPrefs = RestorePrefs(d);
            }
        }

        _events?.AddState("display_released", new JObject { ["reason"] = reason, ["wasActive"] = wasActive, ["restoredPrefs"] = restoredPrefs });
        var st = State();
        st["restoredPrefs"] = restoredPrefs;
        st["wasActive"] = wasActive;
        return st;
    }

    /// <summary>Game quit: put the player prefs back (the window itself is going away).</summary>
    public static void OnQuit() {
        try {
            if (_active || _haveOriginal) Release("quit");
        } catch (Exception) {
            // never block the quit
        }
    }

    private static void SetTitle(string? custom) {
        var orig = WinTitle.Get();
        if (_origTitle == null) _origTitle = orig;
        var title = string.IsNullOrWhiteSpace(custom) ? DisplayPolicy.Title(_instance?.Invoke(), _origTitle) : DisplayPolicy.Title(custom, null);
        if (title.Length > 0 && WinTitle.Set(title)) _titleSet = title;
    }

    /// <summary>Every frame (plugin Update): the held mode differs (the game's video code set exclusive fullscreen) -> apply it again.</summary>
    public static void Tick() {
        if (!_active || Time.frameCount < _graceUntilFrame) return;
        var cur = (int) Screen.fullScreenMode;
        if (!DisplayPolicy.NeedsReapply(_wantMode, cur)) {
            if (_wantMode == DisplayPolicy.Windowed && Screen.width > 0 && Screen.height > 0) { _w = Screen.width; _h = Screen.height; }
            return;
        }

        Screen.SetResolution(_w, _h, (FullScreenMode) _wantMode);
        _graceUntilFrame = Time.frameCount + 3;
        _reapplies++;
        if (_titleSet != null) WinTitle.Set(_titleSet);
        if (Time.realtimeSinceStartup - _lastEvent < 10f) return;
        _lastEvent = Time.realtimeSinceStartup;
        _events?.AddState("display_reapplied", new JObject { ["held"] = DisplayPolicy.ModeName(_wantMode), ["was"] = DisplayPolicy.ModeName(cur), ["width"] = _w, ["height"] = _h, ["totalReapplies"] = _reapplies });
    }

    // Monitor -----------------------------------------------------------------------------------------------------------------------

    /// <summary>The monitors in Unity's order, and which one the window is on. <paramref name="move"/> = the index to move the window to.</summary>
    public static JObject Monitor(int? move, bool next, string? corner = null) {
        var displays = new List<DisplayInfo>();
        Screen.GetDisplayLayout(displays);
        var here = Screen.mainWindowDisplayInfo;
        var current = displays.FindIndex(d => d.Equals(here));
        if (next && displays.Count > 0) move = (Math.Max(current, 0) + 1) % displays.Count;
        if (move != null) {
            if (move < 0 || move >= displays.Count) throw new HarnessException("bad_args", $"monitor {move} does not exist (0..{displays.Count - 1})");
        }

        if (corner != null) {
            if (Screen.fullScreenMode != FullScreenMode.Windowed) throw new HarnessException("bad_state", "corner needs a windowed game (display/window mode=windowed first)");
            move ??= Math.Max(current, 0);
        }

        if (move != null) {
            if (move != current || corner != null) {
                Screen.MoveMainWindowTo(displays[move.Value], corner == null ? Vector2Int.zero : CornerPosition(displays[move.Value], corner));
                _graceUntilFrame = Time.frameCount + 30;
                _events?.AddState("display_monitor", new JObject { ["from"] = current, ["to"] = move });
            }
        }

        var list = new JArray();
        for (var i = 0; i < displays.Count; i++) {
            list.Add(new JObject { ["monitor"] = i, ["name"] = displays[i].name, ["width"] = displays[i].width, ["height"] = displays[i].height, ["current"] = i == current });
        }

        return new JObject { ["was"] = current, ["movingTo"] = move == current ? null : move, ["monitors"] = list };
    }

    /// <summary>Where the window (with its frame) has to stand on the monitor, so that it is in that corner of the area without the taskbar.</summary>
    private static Vector2Int CornerPosition(DisplayInfo display, string corner) {
        var c = corner.ToLowerInvariant();
        if (c is not ("top-left" or "top-right" or "bottom-left" or "bottom-right")) throw new HarnessException("bad_args", $"unknown corner '{corner}' (top-left | top-right | bottom-left | bottom-right)");
        var size = WinTitle.OuterSize() ?? new Vector2Int(Screen.width, Screen.height);
        var area = display.workArea; // relative to the desktop, like the monitors themselves; only its size counts here
        var width = area.width > 0 ? area.width : display.width;
        var height = area.height > 0 ? area.height : display.height;
        return new Vector2Int(c.EndsWith("right") ? Math.Max(0, width - size.x) : 0, c.StartsWith("bottom") ? Math.Max(0, height - size.y) : 0);
    }

    public static JObject State() {
        var cur = Screen.currentResolution;
        var o = new JObject {
            ["held"] = _active, ["heldMode"] = _active ? DisplayPolicy.ModeName(_wantMode) : null,
            ["mode"] = DisplayPolicy.ModeName((int) Screen.fullScreenMode), ["width"] = Screen.width, ["height"] = Screen.height,
            ["desktopWidth"] = cur.width, ["desktopHeight"] = cur.height, ["fullScreen"] = Screen.fullScreen,
            ["reapplies"] = _reapplies, ["title"] = WinTitle.Get(), ["titleSet"] = _titleSet,
            ["original"] = _haveOriginal ? new JObject { ["mode"] = DisplayPolicy.ModeName(_origMode), ["width"] = _origW, ["height"] = _origH, ["title"] = _origTitle } : null,
            ["journal"] = JournalPath(), ["platform"] = Application.platform.ToString()
        };
        var style = WinTitle.Style();
        if (style != null) { o["windowStyle"] = "0x" + style.Value.ToString("X8"); o["hasTitleBar"] = (style.Value & 0x00C00000) == 0x00C00000; o["resizable"] = (style.Value & 0x00040000) != 0; }
        var prefs = new JObject();
        foreach (var kv in ReadPrefs()) if (kv.Value != null) prefs[kv.Key] = kv.Value;
        o["screenmanagerPrefs"] = prefs;
        return o;
    }
}

/// <summary>Window title of the game window (Windows only; every call fails harmlessly elsewhere or when the window is not found).</summary>
internal static class WinTitle {
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetWindowTextW")] private static extern bool SetWindowText(IntPtr hWnd, string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect4 rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect4 { public int Left, Top, Right, Bottom; }

    /// <summary>Size of the window with its frame and title bar, null when unknown.</summary>
    public static Vector2Int? OuterSize() {
        try {
            var h = Find();
            return h != IntPtr.Zero && GetWindowRect(h, out var r) ? new Vector2Int(r.Right - r.Left, r.Bottom - r.Top) : null;
        } catch (Exception) {
            return null;
        }
    }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private static bool Supported => Application.platform == RuntimePlatform.WindowsPlayer;

    private static IntPtr Find() {
        if (!Supported) return IntPtr.Zero;
        try {
            var found = IntPtr.Zero;
            var fallback = IntPtr.Zero;
            EnumThreadWindows(GetCurrentThreadId(), (h, _) => {
                if (!IsWindowVisible(h)) return true;
                var cls = new StringBuilder(64);
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() == "UnityWndClass") { found = h; return false; }
                if (fallback == IntPtr.Zero) fallback = h;
                return true;
            }, IntPtr.Zero);
            return found != IntPtr.Zero ? found : fallback;
        } catch (Exception) {
            return IntPtr.Zero; // DllNotFound / EntryPointNotFound (not Windows, Wine without user32 exports): nothing happens
        }
    }

    public static string? Get() {
        try {
            var h = Find();
            if (h == IntPtr.Zero) return null;
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        } catch (Exception) {
            return null;
        }
    }

    public static bool Set(string title) {
        try {
            var h = Find();
            return h != IntPtr.Zero && SetWindowText(h, title);
        } catch (Exception) {
            return false;
        }
    }

    public static int? Style() {
        try {
            var h = Find();
            return h == IntPtr.Zero ? null : GetWindowLong(h, -16);
        } catch (Exception) {
            return null;
        }
    }
}

internal sealed class DisplayCommands {
    private readonly HarnessPlugin _plugin;

    public DisplayCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("display/state",
            "Read the window state: mode (windowed|borderless|fullscreen), width/height, desktop size, whether a mode is held (display/window), window title, hasTitleBar / resizable (Windows), " +
            "the original values to put back and Unity's Screenmanager player prefs now. Read-only.",
            _ => DisplayMode.State());
        d.RegisterSync("display/window",
            "Set the window mode at runtime and HOLD it (the game's own Screen.SetResolution(..., true) in videos/cutscenes is undone every frame). Args: mode=windowed|borderless|fullscreen|release " +
            "(omit = read, like display/state), width + height (windowed: default 1280x720 when the window was not windowed; both or neither; 640x360..7680x4320; the window can still be dragged and resized by hand), " +
            "title=true (Windows: window title '<instance> - <original>', so two windows can be told apart; false = leave it; a string = that title). windowed is FullScreenMode.Windowed: a normal title bar, draggable to another monitor. " +
            "mode=release stops holding and puts back the original mode/size/title and Unity's Screenmanager player prefs (saved before the first change in a journal file, also restored when the game quits; " +
            "gs.fullScreen / VidFullscreen of the game's options is never touched). Not saved in any setting: a restart of the game starts as before.",
            Window);
        d.RegisterSync("display/monitor",
            "Move the game window to another monitor, in any window mode. Args: monitor=index (0-based, Unity's order, which can differ from the numbers in the Windows settings) or next=true; " +
            "omit both = list the monitors and which one the window is on. corner=top-left|top-right|bottom-left|bottom-right (windowed only): put the window into that corner. The move finishes a few frames later: call again without args to check. A restart may open the game on the old monitor again.",
            req => DisplayMode.Monitor(req.Int("monitor"), req.Bool("next") ?? false, req.Str("corner")));
    }

    private JToken Window(CommandRequest req) {
        var modeText = req.Str("mode");
        if (string.IsNullOrWhiteSpace(modeText)) return DisplayMode.State();
        if (DisplayPolicy.IsRelease(modeText)) return DisplayMode.Release("command");
        var err = DisplayPolicy.CheckMode(modeText, out var mode);
        if (err != null) throw new HarnessException("bad_args", err);
        err = DisplayPolicy.CheckSize(req.Int("width"), req.Int("height"), out _, out _);
        if (err != null) throw new HarnessException("bad_args", err);
        var titleArg = req.Args["title"];
        var setTitle = true;
        string? title = null;
        if (titleArg != null && titleArg.Type == JTokenType.Boolean) setTitle = titleArg.Value<bool>();
        else if (titleArg != null && titleArg.Type == JTokenType.String && titleArg.ToString() is { Length: > 0 } t) {
            if (t.Equals("false", StringComparison.OrdinalIgnoreCase)) setTitle = false;
            else if (!t.Equals("true", StringComparison.OrdinalIgnoreCase)) title = t;
        }

        return DisplayMode.Set(mode, req.Int("width"), req.Int("height"), setTitle, title);
    }
}
