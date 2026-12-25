using System;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>Screen corner of the status overlay.</summary>
public enum OverlayCorner {
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

/// <summary>
/// In-game status panel (Unity IMGUI, drawn on Repaint events only so it never consumes input) that tells a human
/// looking at the game what the test agent is doing: title, description, phase, progress, ETA, last executed command and a
/// "last command Ns ago" heartbeat. State is set by the <c>ui/label</c> command. Every entry point swallows exceptions:
/// a bug here must never reach the game loop.
/// </summary>
internal sealed class StatusOverlay {
    private const int MaxRows = 8;
    private const float PanelWidth = 460f, Pad = 10f, Margin = 12f, BarHeight = 8f;

    private readonly HarnessSettings _settings;
    private readonly Func<string?> _instance;
    private readonly Func<string?> _autoRole;

    // State (main thread only).
    private string? _title, _desc, _phase, _role, _toast;
    private int _cur = -1, _total = -1;
    private float _etaAt = -1;
    private float _toastUntil, _toastFadeStart;
    private string? _lastAction;
    private float _lastCommandAt = -1;
    private bool _visible = true;
    private bool _userHidden;
    private bool _captureHidden;
    private bool _dirty = true;

    // Cached layout / rendering resources (rebuilt at most once a second or when the state changes).
    private readonly string?[] _rowText = new string?[MaxRows];
    private readonly byte[] _rowStyle = new byte[MaxRows];
    private readonly float[] _rowY = new float[MaxRows];
    private readonly float[] _rowH = new float[MaxRows];
    private int _rowCount;
    private float _contentHeight, _barY = -1, _barFrac;
    private int _lastBuildSecond = -1;
    private int _builtForHeight = -1;
    private float _builtScaleCfg = -1;
    private bool _hadToast;

    private GUIStyle? _sTitle, _sBody, _sDim, _sOk, _sWarn, _sBad, _sToast;
    private Texture2D? _white;
    private readonly StringBuilder _sb = new();
    private int _fontForHeight = -1;
    private bool _failedOnce;

    private static readonly Regex EtaPart = new(@"(\d+(?:\.\d+)?)\s*([hms])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public StatusOverlay(HarnessSettings settings, Func<string?> instance, Func<string?> autoRole) {
        _settings = settings;
        _instance = instance;
        _autoRole = autoRole;
    }

    /// <summary>Extra line shown below the instance header (the companion's state); null = none.</summary>
    public Func<string?>? ExtraLine { get; set; }

    /// <summary>Rebuild the panel at the next draw (state shown in an extra line changed).</summary>
    public void Touch() => _dirty = true;

    public bool Hidden => !_settings.OverlayEnabled.Value || !_visible || _userHidden;

    /// <summary>While true nothing is drawn (screenshot capture).</summary>
    public bool CaptureHidden { get => _captureHidden; set => _captureHidden = value; }

    /// <summary>The same for as long as screen/record runs (a screenshot in between must not end it).</summary>
    public bool RecordHidden { get; set; }

    // --- state input --------------------------------------------------------------------------------------------------

    /// <summary>Called for every command the plugin executes (heartbeat + last action).</summary>
    public void OnCommand(string command, JObject args) {
        try {
            _lastCommandAt = Time.realtimeSinceStartup;
            var name = CommandDispatcher.Normalize(command);
            if (name is "ui/label" or "ping" or "status" or "events" or "help" or "log") return;
            _lastAction = Summarize(name, args);
            _dirty = true;
        } catch {
            // never throw into the dispatcher
        }
    }

    private static string Summarize(string name, JObject args) {
        foreach (var p in args.Properties()) {
            if (p.Value.Type is JTokenType.String or JTokenType.Integer or JTokenType.Float or JTokenType.Boolean) {
                var v = p.Value.ToString();
                if (v.Length > 40) v = v.Substring(0, 39) + "...";
                return name + " " + v;
            }
        }

        return name;
    }

    /// <summary>Implements ui/label. Merge semantics: a given field replaces the old value, null/"" clears it, absent fields stay.</summary>
    public JObject Apply(JObject a) {
        var now = Time.realtimeSinceStartup;
        if (a["clear"] is { } clear) {
            if (clear.Type == JTokenType.Array) {
                foreach (var f in clear) Clear(f.ToString());
            } else if (clear.Type == JTokenType.String) {
                Clear(clear.ToString());
            } else if (clear.Type == JTokenType.Boolean && clear.Value<bool>()) {
                Clear("all");
            }
        }

        if (Has(a, "title")) _title = Text(a["title"]);
        if (a["description"] != null || a["desc"] != null) _desc = Text(a["description"] ?? a["desc"]);
        if (Has(a, "phase")) _phase = Text(a["phase"]);
        if (Has(a, "role")) _role = Text(a["role"]);
        if (a["progress"] is { } pr) ApplyProgress(pr);
        if (a["current"] != null && a["current"]!.Type != JTokenType.Null) _cur = a["current"]!.Value<int>();
        if (a["total"] != null && a["total"]!.Type != JTokenType.Null) _total = a["total"]!.Value<int>();
        var eta = a["eta"] ?? a["etaSeconds"];
        if (eta != null) {
            if (eta.Type == JTokenType.Null || (eta.Type == JTokenType.String && eta.ToString().Trim().Length == 0)) _etaAt = -1;
            else _etaAt = now + ParseEtaSeconds(eta);
        }

        if (a["toast"] is { } toast) {
            var secs = a["toastSeconds"] != null ? a["toastSeconds"]!.Value<float>() : 5f;
            if (toast.Type == JTokenType.Null || toast.ToString().Length == 0) {
                _toast = null;
            } else {
                _toast = Clip(toast.ToString(), 160);
                secs = Mathf.Clamp(secs, 0.5f, 600f);
                _toastUntil = now + secs;
                _toastFadeStart = now + Mathf.Max(0f, secs - 1f);
            }
        }

        if (a["visible"] != null && a["visible"]!.Type != JTokenType.Null) _visible = a["visible"]!.Value<bool>();
        _dirty = true;
        return State();
    }

    private static bool Has(JObject a, string key) => a[key] != null;

    private static string? Text(JToken? t) {
        if (t == null || t.Type == JTokenType.Null) return null;
        var s = t.ToString();
        return s.Trim().Length == 0 ? null : Clip(s, 400);
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 3) + "...";

    private void Clear(string field) {
        switch (field.ToLowerInvariant()) {
            case "all": _title = _desc = _phase = _role = _toast = null; _cur = _total = -1; _etaAt = -1; break;
            case "title": _title = null; break;
            case "desc": case "description": _desc = null; break;
            case "phase": _phase = null; break;
            case "role": _role = null; break;
            case "progress": _cur = _total = -1; break;
            case "eta": _etaAt = -1; break;
            case "toast": _toast = null; break;
            default: throw new HarnessException("bad_args", $"ui/label clear: unknown field '{field}' (all, title, desc, phase, role, progress, eta, toast)");
        }
    }

    private void ApplyProgress(JToken pr) {
        if (pr.Type == JTokenType.Null) { _cur = _total = -1; return; }
        if (pr is JObject o) {
            if (o["current"] != null) _cur = o["current"]!.Value<int>();
            if (o["total"] != null) _total = o["total"]!.Value<int>();
            return;
        }

        var m = Regex.Match(pr.ToString(), @"^\s*(\d+)\s*(?:/\s*(\d+))?\s*$");
        if (!m.Success) throw new HarnessException("bad_args", "ui/label progress must be 'cur/total', 'cur', null or {current,total}");
        _cur = int.Parse(m.Groups[1].Value);
        _total = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : -1;
    }

    /// <summary>Number = seconds; string "90", "12m", "1h30m", "2m30s", "mm:ss".</summary>
    internal static float ParseEtaSeconds(JToken t) {
        if (t.Type is JTokenType.Integer or JTokenType.Float) return Mathf.Max(0f, t.Value<float>());
        var s = t.ToString().Trim();
        if (float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var plain)) return Mathf.Max(0f, plain);
        var colon = Regex.Match(s, @"^(\d+):(\d{2})$");
        if (colon.Success) return int.Parse(colon.Groups[1].Value) * 60 + int.Parse(colon.Groups[2].Value);
        float total = 0;
        var any = false;
        foreach (Match m in EtaPart.Matches(s)) {
            any = true;
            var v = float.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            total += char.ToLowerInvariant(m.Groups[2].Value[0]) switch { 'h' => v * 3600, 'm' => v * 60, _ => v };
        }

        if (!any) throw new HarnessException("bad_args", "ui/label eta must be seconds or like '12m', '1h30m', '2m30s', '5:30'");
        return total;
    }

    public JObject State() {
        var now = Time.realtimeSinceStartup;
        return new JObject {
            ["visible"] = _visible, ["userHidden"] = _userHidden, ["enabled"] = _settings.OverlayEnabled.Value,
            ["title"] = _title, ["description"] = _desc, ["phase"] = _phase, ["role"] = _role,
            ["current"] = _cur >= 0 ? _cur : null, ["total"] = _total >= 0 ? _total : null,
            ["etaSeconds"] = _etaAt >= 0 ? Math.Max(0f, _etaAt - now) : null,
            ["toast"] = _toast != null && now < _toastUntil ? _toast : null,
            ["lastAction"] = _lastAction,
            ["secondsSinceLastCommand"] = _lastCommandAt >= 0 ? now - _lastCommandAt : null
        };
    }

    // --- drawing -----------------------------------------------------------------------------------------------------

    /// <summary>Called from the plugin's OnGUI (every event, we only act on KeyDown and Repaint).</summary>
    public void OnGUI() {
        try {
            if (!_settings.OverlayEnabled.Value) return;
            var e = Event.current;
            if (e == null) return;
            if (e.type == EventType.KeyDown) {
                if (e.keyCode != KeyCode.None && e.keyCode == _settings.OverlayToggleKey.Value) {
                    _userHidden = !_userHidden;
                    _dirty = true;
                }

                return;
            }

            if (e.type != EventType.Repaint || Hidden || _captureHidden || RecordHidden) return;
            Draw();
        } catch (Exception ex) {
            if (!_failedOnce) {
                _failedOnce = true;
                Debug.LogWarning("[SSMP-Test-Harness] overlay draw failed (further errors suppressed): " + ex.Message);
            }
        }
    }

    private void EnsureStyles(int fontBase) {
        if (_sBody != null && _fontForHeight == fontBase) return;
        _fontForHeight = fontBase;
        _white ??= MakeTex(Color.white);
        GUIStyle Make(int size, FontStyle fs, Color c, bool wrap) {
            var s = new GUIStyle(GUI.skin.label) {
                fontSize = size, fontStyle = fs, wordWrap = wrap, clipping = TextClipping.Clip,
                alignment = TextAnchor.UpperLeft, richText = false
            };
            s.normal.textColor = c;
            s.padding = new RectOffset(0, 0, 0, 0);
            s.margin = new RectOffset(0, 0, 0, 0);
            return s;
        }

        _sTitle = Make(fontBase + 4, FontStyle.Bold, Color.white, true);
        _sBody = Make(fontBase, FontStyle.Normal, new Color(0.92f, 0.92f, 0.92f), true);
        _sDim = Make(fontBase - 2, FontStyle.Normal, new Color(0.65f, 0.7f, 0.75f), false);
        _sOk = Make(fontBase - 2, FontStyle.Normal, new Color(0.45f, 0.9f, 0.5f), false);
        _sWarn = Make(fontBase - 2, FontStyle.Bold, new Color(1f, 0.75f, 0.2f), false);
        _sBad = Make(fontBase - 2, FontStyle.Bold, new Color(1f, 0.35f, 0.3f), false);
        _sToast = Make(fontBase, FontStyle.Bold, new Color(0.1f, 0.1f, 0.1f), true);
        _dirty = true;
    }

    private static Texture2D MakeTex(Color c) {
        var t = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
        t.SetPixel(0, 0, c);
        t.Apply();
        return t;
    }

    private GUIStyle StyleOf(byte k) => k switch {
        0 => _sTitle!, 1 => _sBody!, 2 => _sDim!, 3 => _sOk!, 4 => _sWarn!, 5 => _sBad!, _ => _sToast!
    };

    private void Draw() {
        var now = Time.realtimeSinceStartup;
        // Readable at 1080p: 1 virtual px == 1 real px there; scales with the window height and Overlay.Scale.
        var scale = Mathf.Max(0.3f, Screen.height / 1080f) * Mathf.Clamp(_settings.OverlayScale.Value, 0.3f, 4f);
        var sec = (int) now;
        var toastActive = _toast != null && now < _toastUntil;
        if (toastActive != _hadToast) { _hadToast = toastActive; _dirty = true; }
        EnsureStyles(15);
        if (_dirty || sec != _lastBuildSecond || _builtForHeight != Screen.height || !Mathf.Approximately(_builtScaleCfg, _settings.OverlayScale.Value)) {
            Rebuild(now, sec, toastActive);
        }

        var vw = Screen.width / scale;
        var vh = Screen.height / scale;
        var w = PanelWidth;
        var h = _contentHeight + Pad * 2;
        var corner = _settings.OverlayCorner.Value;
        var x = corner is OverlayCorner.TopLeft or OverlayCorner.BottomLeft ? Margin : vw - w - Margin;
        var y = corner is OverlayCorner.TopLeft or OverlayCorner.TopRight ? Margin : vh - h - Margin;

        var oldMatrix = GUI.matrix;
        var oldColor = GUI.color;
        var oldDepth = GUI.depth;
        try {
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            GUI.depth = -10000;
            GUI.color = new Color(0.04f, 0.06f, 0.09f, 0.78f);
            GUI.DrawTexture(new Rect(x, y, w, h), _white!);
            for (var i = 0; i < _rowCount; i++) {
                var text = _rowText[i];
                if (text == null) continue;
                var r = new Rect(x + Pad, y + Pad + _rowY[i], w - Pad * 2, _rowH[i]);
                if (_rowStyle[i] == 6) {
                    var a = toastActive ? Mathf.Clamp01((_toastUntil - now) / Mathf.Max(0.01f, _toastUntil - _toastFadeStart)) : 0f;
                    GUI.color = new Color(1f, 0.85f, 0.3f, 0.95f * a);
                    GUI.DrawTexture(new Rect(x + 4, r.y - 4, w - 8, r.height + 8), _white!);
                    GUI.color = new Color(1f, 1f, 1f, a);
                } else {
                    GUI.color = Color.white;
                }

                GUI.Label(r, text, StyleOf(_rowStyle[i]));
            }

            if (_barY >= 0) {
                var bx = x + Pad;
                var bw = w - Pad * 2;
                GUI.color = new Color(1f, 1f, 1f, 0.18f);
                GUI.DrawTexture(new Rect(bx, y + Pad + _barY, bw, BarHeight), _white!);
                GUI.color = new Color(0.35f, 0.7f, 1f, 0.95f);
                GUI.DrawTexture(new Rect(bx, y + Pad + _barY, bw * _barFrac, BarHeight), _white!);
            }
        } finally {
            GUI.matrix = oldMatrix;
            GUI.color = oldColor;
            GUI.depth = oldDepth;
        }
    }

    private void Rebuild(float now, int sec, bool toastActive) {
        _dirty = false;
        _lastBuildSecond = sec;
        _builtForHeight = Screen.height;
        _builtScaleCfg = _settings.OverlayScale.Value;
        _rowCount = 0;
        _barY = -1;
        var y = 0f;
        var innerW = PanelWidth - Pad * 2;

        void Add(string text, byte style, bool wrap) {
            if (_rowCount >= MaxRows) return;
            var st = StyleOf(style);
            var h = wrap ? st.CalcHeight(new GUIContent(text), innerW) : st.lineHeight + 2f;
            _rowText[_rowCount] = text;
            _rowStyle[_rowCount] = style;
            _rowY[_rowCount] = y;
            _rowH[_rowCount] = h;
            _rowCount++;
            y += h + 3f;
        }

        var inst = _instance();
        var role = _role ?? _autoRole();
        var head = inst != null && role != null ? inst + "  |  " + role : inst ?? role;
        if (!string.IsNullOrEmpty(head)) Add(head!, 2, false);
        if (ExtraLine?.Invoke() is { Length: > 0 } extra) Add(extra, 3, false);
        if (_title != null) Add(_title, 0, true);
        if (_desc != null) Add(LimitLines(_desc, 2, 90), 1, true);
        if (_phase != null) Add("Phase: " + _phase, 1, true);
        if (_cur >= 0) {
            _sb.Length = 0;
            _sb.Append(_cur);
            if (_total > 0) _sb.Append('/').Append(_total).Append("  (").Append(Mathf.Clamp(Mathf.RoundToInt(100f * _cur / _total), 0, 100)).Append("%)");
            if (_etaAt >= 0) _sb.Append("   ETA ").Append(FormatEta(_etaAt - now));
            Add(_sb.ToString(), 1, false);
            if (_total > 0 && _rowCount < MaxRows) {
                _barY = y;
                _barFrac = Mathf.Clamp01((float) _cur / _total);
                y += BarHeight + 5f;
            }
        } else if (_etaAt >= 0) {
            Add("ETA " + FormatEta(_etaAt - now), 1, false);
        }

        if (_lastAction != null) Add("Last: " + _lastAction, 2, false);
        if (_lastCommandAt >= 0) {
            var ago = Mathf.Max(0, (int) (now - _lastCommandAt));
            Add("last command " + FormatAgo(ago) + " ago", ago > 300 ? (byte) 5 : ago > 60 ? (byte) 4 : (byte) 3, false);
        } else {
            Add("no command yet", 2, false);
        }

        if (toastActive && _toast != null) {
            y += 4f;
            Add(_toast, 6, true);
        }

        _contentHeight = Mathf.Max(0f, y - 3f);
    }

    private static string FormatEta(float secs) {
        if (secs <= 1) return "now";
        var s = (int) secs;
        if (s < 90) return s + "s";
        if (s < 3600) return (s + 30) / 60 + "m";
        return s / 3600 + "h" + (s % 3600) / 60 + "m";
    }

    private static string FormatAgo(int s) {
        if (s < 120) return s + "s";
        if (s < 7200) return s / 60 + "m" + (s % 60) + "s";
        return s / 3600 + "h" + (s % 3600) / 60 + "m";
    }

    /// <summary>Keeps the description to roughly <paramref name="lines"/> wrapped lines (about <paramref name="perLine"/> chars each).</summary>
    private static string LimitLines(string s, int lines, int perLine) {
        var max = lines * perLine;
        return s.Length <= max ? s : s.Substring(0, max - 3) + "...";
    }
}
