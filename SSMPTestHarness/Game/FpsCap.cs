using System;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SSMPTestHarness.Game;

/// <summary>
/// Runtime-only frame-rate cap for harness-controlled games (several instances share one PC). Only active once the
/// harness plugin is enabled and running (plugin _active); regular play never reaches this code. Sets vSyncCount = 0
/// and Application.targetFrameRate = cap, remembers the values in effect before, and restores them when turned off.
/// The game's own settings (and the settings file) are never written. The game may re-apply its frame-cap / vsync
/// options (settings apply, resolution change, scene load), so the cap is re-applied on sceneLoaded and by a cheap
/// periodic check (every 2 s) when the values differ.
/// </summary>
internal static class FpsCap {
    public const int DefaultCap = 60;
    private const float CheckInterval = 2f;
    private const string EnvVar = "SSMP_HARNESS_FPS_CAP";

    private static EventLog? _events;
    private static int _cap;                 // 0 = uncapped (harness does not interfere)
    private static bool _applied;
    private static int _origVSync;
    private static int _origTarget;
    private static float _nextCheck;
    private static int _reapplyCount;
    private static float _lastReapplyEvent = -100f;

    public static int Cap => _cap;
    public static bool Applied => _applied;

    /// <summary>Config value, overridden by SSMP_HARNESS_FPS_CAP when set to an integer.</summary>
    public static int Resolve(int configValue, out string source) {
        var env = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(env) && int.TryParse(env!.Trim(), out var e)) { source = "env"; return Math.Max(0, e); }
        source = "config";
        return Math.Max(0, configValue);
    }

    public static void Start(EventLog events, int configValue) {
        _events = events;
        SceneManager.sceneLoaded += (_, _) => Enforce("sceneLoaded");
        var cap = Resolve(configValue, out var source);
        Set(cap, source);
    }

    /// <summary>Called every frame from the plugin Update; only does work every CheckInterval seconds.</summary>
    public static void Tick() {
        if (Time.realtimeSinceStartup < _nextCheck) return;
        _nextCheck = Time.realtimeSinceStartup + CheckInterval;
        Enforce("periodic");
    }

    public static JObject Set(int cap, string source) {
        cap = Math.Max(0, cap);
        var previous = _cap;
        _cap = cap;
        if (cap > 0) {
            if (!_applied) {
                _origVSync = QualitySettings.vSyncCount;
                _origTarget = Application.targetFrameRate;
                _applied = true;
            }

            Apply();
        } else if (_applied) {
            QualitySettings.vSyncCount = _origVSync;
            Application.targetFrameRate = _origTarget;
            _applied = false;
        }

        _events?.AddState("fps_cap", new JObject {
            ["cap"] = cap, ["previousCap"] = previous, ["source"] = source,
            ["vSyncCount"] = QualitySettings.vSyncCount, ["targetFrameRate"] = Application.targetFrameRate,
            ["restored"] = cap == 0 && previous > 0
        });
        return Status();
    }

    private static void Apply() {
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = _cap;
    }

    private static void Enforce(string reason) {
        if (_cap <= 0 || !_applied) return;
        if (QualitySettings.vSyncCount == 0 && Application.targetFrameRate == _cap) return;
        var was = new JObject { ["vSyncCount"] = QualitySettings.vSyncCount, ["targetFrameRate"] = Application.targetFrameRate };
        Apply();
        _reapplyCount++;
        // The game may reset every few seconds; do not flood the event log.
        if (Time.realtimeSinceStartup - _lastReapplyEvent < 30f) return;
        _lastReapplyEvent = Time.realtimeSinceStartup;
        _events?.AddState("fps_cap_reapplied", new JObject { ["cap"] = _cap, ["reason"] = reason, ["was"] = was, ["totalReapplies"] = _reapplyCount });
    }

    public static JObject Status() => new() {
        ["fpsCap"] = _cap,
        ["applied"] = _applied,
        ["vSyncCount"] = QualitySettings.vSyncCount,
        ["targetFrameRate"] = Application.targetFrameRate,
        ["originalVSyncCount"] = _applied ? _origVSync : null,
        ["originalTargetFrameRate"] = _applied ? _origTarget : null,
        ["reapplies"] = _reapplyCount
    };
}
