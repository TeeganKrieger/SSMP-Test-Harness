using System;
using BepInEx.Configuration;
using SSMPTestHarness.Game;
using UnityEngine;

namespace SSMPTestHarness;

/// <summary>Push policy for log lines sent to the daemon without being asked.</summary>
public enum LogPushMode {
    /// <summary>Only [SSMP-TEST] events, harness state changes and harness messages.</summary>
    SsmpTestOnly,

    /// <summary>The above plus every Warning/Error/Fatal log line (default).</summary>
    Warnings,

    /// <summary>Every log line.</summary>
    All
}

public enum TransportMode {
    /// <summary>UnityWebRequest, falling back to HttpClient if the game refuses plain http.</summary>
    Auto,
    UnityWebRequest,
    HttpClient
}

/// <summary>BepInEx configuration of the harness (BepInEx/config/ssmp-test-harness.cfg).</summary>
internal sealed class HarnessSettings {
    public ConfigEntry<bool> Enabled { get; }
    public ConfigEntry<string> ServerUrl { get; }
    public ConfigEntry<string> Token { get; }
    public ConfigEntry<string> InstanceName { get; }
    public ConfigEntry<string> CertificateSha256 { get; }
    public ConfigEntry<TransportMode> Transport { get; }
    public ConfigEntry<bool> ReportCrashes { get; }
    public ConfigEntry<LogPushMode> PushLogs { get; }
    public ConfigEntry<string> DebugLogMatch { get; }
    public ConfigEntry<string> SnapshotDirectory { get; }
    public ConfigEntry<int> EventBufferSize { get; }
    public ConfigEntry<bool> KeepRunningInBackground { get; }
    public ConfigEntry<bool> FreeMouse { get; }
    public ConfigEntry<bool> AllowCheats { get; }
    public ConfigEntry<int> FpsCap { get; }
    public ConfigEntry<bool> ReleaseSingleInstanceLock { get; }
    public ConfigEntry<bool> OverlayEnabled { get; }
    public ConfigEntry<OverlayCorner> OverlayCorner { get; }
    public ConfigEntry<float> OverlayScale { get; }
    public ConfigEntry<KeyCode> OverlayToggleKey { get; }
    public ConfigEntry<KeyCode> CompanionToggleKey { get; }
    public ConfigEntry<string> CompanionPlayer { get; }
    public ConfigEntry<float> CompanionAggressiveness { get; }
    public ConfigEntry<bool> CompanionTeleport { get; }
    public ConfigEntry<bool> CompanionInvulnerable { get; }
    public ConfigEntry<bool> CompanionWander { get; }
    public ConfigEntry<float> CompanionWanderRadius { get; }
    public ConfigEntry<float> CompanionLeash { get; }

    public HarnessSettings(ConfigFile config) {
        Enabled = config.Bind("General", "Enabled", false,
            "Master switch. The harness lets a remote test server control this game (load scenes, inject input, " +
            "damage enemies, run SSMP commands). Leave disabled unless you are running automated tests.");

        ServerUrl = config.Bind("Connection", "ServerUrl", "",
            "Base URL of the harness daemon, e.g. https://ssmp-harness.atlas.internal or http://192.168.1.10:27960. " +
            "The plugin connects OUTBOUND to <ServerUrl>/agent/...; no port is opened on this PC.");

        Token = config.Bind("Connection", "Token", "",
            "Shared secret printed by 'harness token' on the server. Required; the plugin stays idle without it.");

        InstanceName = config.Bind("Connection", "InstanceName", "",
            "Name of this game instance as seen by scenarios (e.g. pc-a). Empty = machine name. " +
            "Override per process with the command line argument --harness-instance=<name> or the environment " +
            "variable SSMP_HARNESS_INSTANCE (needed when two game instances share one BepInEx install).");

        CertificateSha256 = config.Bind("Connection", "CertificateSha256", "",
            "Optional SHA-256 fingerprint (hex, colons allowed) of the server's TLS certificate. When set, exactly " +
            "this certificate is accepted instead of validating against the Windows certificate store.");

        Transport = config.Bind("Connection", "Transport", TransportMode.Auto,
            "HTTP implementation. Auto = UnityWebRequest, switching to HttpClient if the game refuses plain http.");

        ReportCrashes = config.Bind("Events", "ReportCrashes", true,
            "On startup, send new Unity crash folders and the previous session's Player/BepInEx log tails (errors + last " +
            "lines) to the daemon as a crash_report event.");
        PushLogs = config.Bind("Events", "PushLogs", LogPushMode.Warnings,
            "Which log lines are pushed to the daemon automatically. [SSMP-TEST] events and state changes are " +
            "always pushed. Everything is kept in the local buffer and can be fetched with the 'events' command.");

        DebugLogMatch = config.Bind("Events", "DebugLogMatch", "",
            "Regex: SSMP Debug log lines matching it are also pushed to the daemon (they are always in the local buffer). Empty = off (default). " +
            "Switch it at runtime with the 'events/debug-log' command; env SSMP_HARNESS_DEBUG_LOG overrides this value at startup.");

        SnapshotDirectory = config.Bind("Saves", "SnapshotDirectory", "",
            "Folder for save/snapshot and save/restore-snapshot (must be outside the game's save folders). Empty = <LocalApplicationData>/ssmp-harness/save-snapshots. " +
            "Env SSMP_HARNESS_SNAPSHOT_DIR overrides it. Shared by all game instances of this machine so one can snapshot and another restore.");

        EventBufferSize = config.Bind("Events", "EventBufferSize", 20000,
            "Number of events kept in memory for the 'events' command and for resending after reconnects.");

        KeepRunningInBackground = config.Bind("General", "KeepRunningInBackground", true,
            "Keep the game (and the harness) running while the window is unfocused. Required for two instances " +
            "on one PC and for unattended runs.");

        ReleaseSingleInstanceLock = config.Bind("General", "ReleaseSingleInstanceLock", true,
            "Windows: at start, close this game's own single-instance mutex (game 1.1.33502), so that more copies can be started. Only this process, only that handle.");

        FreeMouse = config.Bind("General", "FreeMouse", true,
            "Do not let the game lock the mouse to its window during play, so that the PC can be used next to the test games. false = the game's own behaviour.");

        AllowCheats = config.Bind("General", "AllowCheats", true,
            "Allow state-changing test-setup commands (hero/set, hero/damage, entities/damage, scene/load, time). " +
            "Disable to restrict the harness to observation, input and SSMP commands.");

        FpsCap = config.Bind("General", "FpsCap", 60,
            "Frame-rate cap (fps) applied only while the harness is active (vSync off, Application.targetFrameRate), to free " +
            "GPU/CPU when several test instances share a PC. 0 = off (game settings untouched). Runtime only, never written " +
            "to the game's settings. Override with the environment variable SSMP_HARNESS_FPS_CAP or the 'perf/fps-cap' command.");

        OverlayEnabled = config.Bind("Overlay", "Enabled", true,
            "Show the harness status overlay (scenario title, phase, progress, ETA, last command, 'last command Ns ago') so a human can " +
            "see what the test agent is doing. Only ever drawn while the harness itself is enabled (General.Enabled); normal play never shows it.");
        OverlayCorner = config.Bind("Overlay", "Corner", SSMPTestHarness.Game.OverlayCorner.BottomRight, "Screen corner of the overlay panel.");
        OverlayScale = config.Bind("Overlay", "Scale", 1.0f, "Size multiplier of the overlay (1 = readable at 1080p, scales with the window height).");
        OverlayToggleKey = config.Bind("Overlay", "ToggleKey", KeyCode.F9, "Hotkey that shows/hides the overlay locally (None = no hotkey).");
        CompanionToggleKey = config.Bind("Companion", "ToggleKey", KeyCode.None,
            "Local hotkey that starts/stops the AI companion on this instance (None = no hotkey, the default). Needs a multiplayer save and another player in the session.");
        CompanionPlayer = config.Bind("Companion", "Player", "", "Player to follow (username). Empty = the only other player (or the first one in this scene).");
        CompanionAggressiveness = config.Bind("Companion", "Aggressiveness", 0.5f, "0 = careful (heals early, slower swings, short leash) .. 1 = reckless.");
        CompanionTeleport = config.Bind("Companion", "Teleport", true, "Teleport fallback when stuck or far away (next to the player on safe floor, or /tp across scenes). Logged and counted.");
        CompanionInvulnerable = config.Bind("Companion", "Invulnerable", false, "Run the companion with god mode (CheatManager FullInvincible).");
        CompanionWander = config.Bind("Companion", "Wander", true, "Stroll around near the player while the player is idle.");
        CompanionWanderRadius = config.Bind("Companion", "WanderRadius", 9f, "How far from the player the companion strolls (world units).");
        CompanionLeash = config.Bind("Companion", "Leash", 0f, "How far from the player the companion fights (world units; 0 = from Aggressiveness; bosses: the arena is the limit).");
    }

    /// <summary>Resolves the instance name from command line, environment, config, machine name.</summary>
    public string ResolveInstanceName() {
        try {
            foreach (var arg in Environment.GetCommandLineArgs()) {
                const string prefix = "--harness-instance=";
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && arg.Length > prefix.Length) {
                    return arg.Substring(prefix.Length);
                }
            }
        } catch {
            // ignored
        }

        var env = Environment.GetEnvironmentVariable("SSMP_HARNESS_INSTANCE");
        if (!string.IsNullOrWhiteSpace(env)) return env!.Trim();
        if (!string.IsNullOrWhiteSpace(InstanceName.Value)) return InstanceName.Value.Trim();
        return Environment.MachineName.ToLowerInvariant();
    }
}
