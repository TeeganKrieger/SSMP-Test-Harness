using System.Linq;
using System;
using BepInEx;
using BepInEx.Logging;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.AnimationWindow;
using SSMPTestHarness.Core;
using SSMPTestHarness.Companion;
using SSMPTestHarness.Game;
using SSMPTestHarness.Net;
using SSMPTestHarness.Ssmp;
using UnityEngine;

namespace SSMPTestHarness;

/// <summary>
/// BepInEx entry point. When enabled, connects outbound to the harness daemon and executes test commands on the
/// Unity main thread. SSMP is a soft dependency: generic game control works without it.
/// </summary>
[BepInAutoPlugin(id: "ssmp-test-harness")]
[BepInDependency(SsmpBridge.NewGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(SsmpBridge.OldGuid, BepInDependency.DependencyFlags.SoftDependency)]
public partial class HarnessPlugin : BaseUnityPlugin {
    internal HarnessSettings Settings { get; private set; } = null!;
    internal EventLog Events { get; private set; } = null!;
    internal SsmpBridge Ssmp { get; } = new();
    internal AgentLink? Link { get; private set; }
    internal StatusOverlay? Overlay { get; private set; }
    internal CompanionController? Companion { get; private set; }
    internal ManualLogSource Log => Logger;

    private bool _active;
    private float _nextStateCheck;
    private string? _lastScene;
    private bool? _lastDead;
    private bool? _lastSsmpConnected;
    private bool? _lastSceneHost;
    private string? _lastGameState;

    private void Awake() {
        Settings = new HarnessSettings(Config);
        if (!Settings.Enabled.Value) {
            Logger.LogInfo($"{Name} {Version} loaded but disabled (set General.Enabled = true in {Config.ConfigFilePath})");
            return;
        }

        // before anything else: another copy of the game may be started any moment
        ReleaseSingleInstanceLock();

        // Also without a server: somebody at the game uses it by hand
        _animations = gameObject.AddComponent<AnimationPanel>();
        _animations.Player = new AnimationPlayer((name, data) => Events?.AddState(name, data));

        if (string.IsNullOrWhiteSpace(Settings.ServerUrl.Value) || string.IsNullOrWhiteSpace(Settings.Token.Value)) {
            Logger.LogWarning($"{Name}: Connection.ServerUrl and Connection.Token must be set in " +
                              $"{Config.ConfigFilePath}; harness stays idle");
            return;
        }

        try {
            Events = new EventLog(Settings.EventBufferSize.Value);
            foreach (var data in _lockEvents) Events.AddState("single_instance_lock", data);
            _lockEvents.Clear();
            BepInEx.Logging.Logger.Listeners.Add(new EventLogListener(Events, Logger.SourceName));
            try {
                var dbg = Environment.GetEnvironmentVariable("SSMP_HARNESS_DEBUG_LOG");
                if (string.IsNullOrWhiteSpace(dbg)) dbg = Settings.DebugLogMatch.Value;
                if (!string.IsNullOrWhiteSpace(dbg)) {
                    Events.DebugLog.Set(dbg!);
                    Logger.LogInfo($"events: forwarding SSMP Debug log lines matching /{dbg}/ (config Events.DebugLogMatch / SSMP_HARNESS_DEBUG_LOG)");
                }
            } catch (Exception e) {
                Logger.LogWarning($"Events.DebugLogMatch ignored: {e.Message}");
            }

            try {
                InputInjector.Patch(Id);
            } catch (Exception e) {
                Logger.LogError($"Input injection unavailable: {e}");
            }

            GodMode.Patch(new HarmonyLib.Harmony(Id + ".god"), Events);
            try {
                FreeMouse.Patch(new HarmonyLib.Harmony(Id + ".mouse"), Settings);
            } catch (Exception e) {
                Logger.LogWarning($"FreeMouse unavailable: {e.Message}");
            }
            HiddenSlots.Patch(new HarmonyLib.Harmony(Id + ".slots"), Ssmp, Logger);
            try {
                if (Settings.ReportCrashes.Value) CrashCollector.CollectAsync(Events, BepInEx.Paths.ConfigPath);
            } catch (Exception e) {
                Logger.LogWarning($"Crash/log collection failed: {e.Message}");
            }

            var dispatcher = new CommandDispatcher(this, Logger);
            dispatcher.PreGuard = req => SaveGuard.Central(Ssmp, req,
                GlobalEnums.GameState.MAIN_MENU == (GameManager.SilentInstance?.GameState ?? GlobalEnums.GameState.MAIN_MENU), Logger);
            try {
                Overlay = new StatusOverlay(Settings, () => Link?.InstanceName, OverlayRole);
                dispatcher.OnExecute = Overlay.OnCommand;
            } catch (Exception e) {
                Logger.LogWarning($"Status overlay unavailable: {e.Message}");
            }

            new GameCommands(this).Register(dispatcher);
            new EntityCommands(this).Register(dispatcher);
            new MiscCommands(this).Register(dispatcher);
            new VisualCommands(this).Register(dispatcher);
            _screenRecorder = new ScreenRecordCommands(this);
            _screenRecorder.Register(dispatcher);
            new SoundCommands(this).Register(dispatcher);
            new RoomCommands(this).Register(dispatcher);
            new UiCommands().Register(dispatcher);
            new SceneMapCommands(this).Register(dispatcher);
            new ArenaCommands(this).Register(dispatcher);
        ArenaState.Register(dispatcher);
            new NavigationCommands(this).Register(dispatcher);
            new SsmpCommands(this).Register(dispatcher);
            new PersistenceCommands(this).Register(dispatcher);
            new SaveSnapshotCommands(this).Register(dispatcher);
            new WorldCommands(this).Register(dispatcher);
            DisplayMode.Start(Events, () => Link?.InstanceName);
            new DisplayCommands(this).Register(dispatcher);
            var fsmCommands = new FsmCommands(this);
            fsmCommands.Register(dispatcher);
            new ReflectCommands(this, fsmCommands).Register(dispatcher);
            new CutsceneCommands().Register(dispatcher);
            new SceneListCommands(this).Register(dispatcher);
            new FlagRefCommands(this).Register(dispatcher);
            new SessionCommands(this).Register(dispatcher);
            MemoryCommands.Register(this, dispatcher);
            MeshCensus.Register(dispatcher);
            OfflinePlay.Register(this, dispatcher);
            new ActCommands().Register(dispatcher);
            new ToolCommands().Register(dispatcher);
            new QuestCommands().Register(dispatcher);
            if (_animations != null) AnimationCommands.Register(_animations, dispatcher);
            Companion = new CompanionController(this);
            new CompanionCommands(Companion).Register(dispatcher);
            if (Overlay != null) Overlay.ExtraLine = () => Companion?.StatusLine;
            Perf.Attach(Events);
            FpsCap.Start(Events, Settings.FpsCap.Value);
            dispatcher.RegisterSync("hero/godmode",
                "God mode via the game's own CheatManager.Invincibility = FullInvincible (not saved). Args: on (bool; aliases enabled/enable/god; omit to " +
                "read; any other args are rejected). Hits it swallows are logged as harness events 'damage_prevented'. Default off.",
                req => {
                    var want = req.Bool("on") ?? req.Bool("enabled") ?? req.Bool("enable") ?? req.Bool("god");
                    if (want == null) {
                        var stray = req.Args.Properties().Select(p => p.Name).Where(n => n != "allowDefaultSaves").ToList();
                        if (stray.Count > 0) throw new HarnessException("bad_args", $"hero/godmode takes 'on' (bool); unknown arg(s): {string.Join(", ", stray)}");
                        return GodMode.Status();
                    }

                    var st = GodMode.Set(want.Value);
                    st["requested"] = want.Value;
                    if ((bool?) st["god"] != want.Value) throw new HarnessException("godmode_failed", "CheatManager.Invincibility did not change", st);
                    return st;
                });

            Application.quitting += OnApplicationQuitting;
            Link = new AgentLink(this, Settings, dispatcher, Events, Logger, HelloInfo);
            Link.Start();
            _active = true;
            ApplyBackgroundSettings();
            Logger.LogInfo($"{Name} {Version} enabled; instance '{Link.InstanceName}', daemon {Settings.ServerUrl.Value}, " +
                           $"SSMP {(Ssmp.Present ? "present" : "not present")}");
        } catch (Exception e) {
            Logger.LogError($"{Name} failed to start: {e}");
        }
    }

    // results from before the event log existed
    private readonly System.Collections.Generic.List<JObject> _lockEvents = new();

    private void ReleaseSingleInstanceLock() {
        try {
            if (!Settings.ReleaseSingleInstanceLock.Value) return;
            void Report(JObject data) {
                if (Events != null) Events.AddState("single_instance_lock", data);
                else _lockEvents.Add(data);
            }

            var first = SingleInstanceLock.Release(Logger, 1);
            Report(first);
            if ((bool?) first["found"] != true) StartCoroutine(SingleInstanceLock.Again(Logger, Report));
        } catch (Exception e) {
            Logger.LogWarning($"single_instance_lock: {e.Message}");
        }
    }

    private ScreenRecordCommands? _screenRecorder;
    private AnimationPanel? _animations;

    /// <summary>Role shown in the overlay when the agent did not set one: SSMP scene host / client, else null.</summary>
    private string? OverlayRole() {
        if (_lastSsmpConnected != true) return null;
        return _lastSceneHost == true ? "scene host" : "client";
    }

    /// <summary>IMGUI hook for the status overlay (draws on Repaint only, never consumes events; exceptions swallowed in the overlay).</summary>
    private void OnGUI() {
        if (_active) Overlay?.OnGUI();
        if (_active) _screenRecorder?.OnGUI();
        if (_active && Event.current is { type: EventType.KeyDown } e && e.keyCode != KeyCode.None && e.keyCode == Settings.CompanionToggleKey.Value) ToggleCompanion();
    }

    /// <summary>Local hotkey (Companion.ToggleKey, off by default): start with the config defaults, or stop.</summary>
    private void ToggleCompanion() {
        try {
            if (Companion == null) return;
            if (Companion.Active) Companion.Stop("hotkey");
            else Companion.Start(new JObject());
        } catch (Exception ex) {
            Logger.LogWarning("Companion hotkey: " + ex.Message);
            Overlay?.Apply(new JObject { ["toast"] = "Companion: " + ex.Message });
        }
    }

    private JObject HelloInfo() => new() {
        ["harnessVersion"] = Version,
        ["harnessCommit"] = SSMPTestHarness.Shared.BuildInfo.Commit,
        ["gameVersion"] = Application.version,
        ["unityVersion"] = Application.unityVersion,
        ["ssmpPresent"] = Ssmp.Present,
        ["ssmpVersion"] = Ssmp.Version,
        ["ssmpInformationalVersion"] = Ssmp.InformationalVersion,
        ["machine"] = Environment.MachineName,
        ["pid"] = SafePid()
    };

    private static int SafePid() {
        try {
            return System.Diagnostics.Process.GetCurrentProcess().Id;
        } catch {
            return 0;
        }
    }

    private void ApplyBackgroundSettings() {
        if (!Settings.KeepRunningInBackground.Value) return;
        try {
            if (!Application.runInBackground) Application.runInBackground = true;
            if (InControl.InputManager.SuspendInBackground) InControl.InputManager.SuspendInBackground = false;
        } catch {
            // best effort
        }
    }

    private void Update() {
        if (!_active) return;
        try {
            Companion?.Tick(); // before InputInjector.Update: its held buttons are merged there
            InputInjector.Update();
            GodMode.Tick();
            Perf.Sample();
            FpsCap.Tick();
            DisplayMode.Tick();
            if (Time.realtimeSinceStartup >= _nextStateCheck) {
                _nextStateCheck = Time.realtimeSinceStartup + 0.25f;
                ApplyBackgroundSettings();
                DetectStateChanges();
            }
        } catch (Exception e) {
            // Never throw into the game loop; report once per distinct message.
            Logger.LogDebug($"Harness update error: {e.Message}");
        }
    }

    /// <summary>Emits "state" events (pushed to the daemon) when key game/SSMP state changes.</summary>
    private void DetectStateChanges() {
        var gm = GameManager.UnsafeInstance;
        var gameState = gm != null ? gm.GameState.ToString() : null;
        // A return to the main menu in flight ends at the main menu; leaving it starts a new session (see MenuReturnTracker).
        Events.MenuReturn.GameState(gameState, DateTime.UtcNow);
        if (gameState != _lastGameState) {
            Events.AddState("game.state", new JObject { ["from"] = _lastGameState, ["to"] = gameState });
            _lastGameState = gameState;
        }

        var scene = GameCommands.CurrentScene();
        if (scene != _lastScene) {
            Events.AddState("scene.changed", new JObject { ["from"] = _lastScene, ["to"] = scene });
            EntityCommands.ForgetDestroyed();
            _lastScene = scene;
        }

        var hc = HeroController.UnsafeInstance;
        bool? dead = hc != null && hc.cState != null ? hc.cState.dead : null;
        if (dead != _lastDead) {
            if (dead == true) Events.AddState("hero.died", new JObject { ["scene"] = scene });
            _lastDead = dead;
        }

        CheckDefaultSaveLoaded(gameState);

        if (!Ssmp.Present) return;
        bool? connected = null;
        bool? sceneHost = null;
        try {
            connected = Ssmp.IsConnected();
            sceneHost = connected == true ? Ssmp.IsSceneHost() : null;
        } catch (HarnessException) {
            // SSMP not initialised yet
        }

        if (connected != _lastSsmpConnected) {
            Events.AddState(connected == true ? "ssmp.connected" : "ssmp.disconnected",
                new JObject { ["connected"] = connected });
            _lastSsmpConnected = connected;
        }

        if (sceneHost != _lastSceneHost) {
            Events.AddState("ssmp.sceneHost", new JObject { ["isSceneHost"] = sceneHost, ["scene"] = scene });
            _lastSceneHost = sceneHost;
        }
    }

    private bool _defaultSaveWarned;

    /// <summary>A gameplay state with the default (single-player) save folder active: log default_save_loaded loudly, once per occurrence.</summary>
    private void CheckDefaultSaveLoaded(string? gameState) {
        var inGame = gameState is "PLAYING" or "PAUSED" or "CUTSCENE" or "ENTERING_LEVEL" or "EXITING_LEVEL";
        if (!inGame || !Ssmp.Present) { _defaultSaveWarned = false; return; }
        if (SaveGuard.IsMultiplayerActive(Ssmp.SaveInfo()) || _defaultSaveWarned) return;
        _defaultSaveWarned = true;
        Logger.LogError("default_save_loaded: a game is running with the DEFAULT (single-player) save folder; the harness will not save it (menu/main save=false)");
        Events.AddState("default_save_loaded", new JObject { ["scene"] = GameCommands.CurrentScene(), ["gameState"] = gameState });
    }

    private void OnApplicationQuitting() {
        DisplayMode.OnQuit();
        Link?.SendGoodbyeBlocking(1.5f);
    }

    /// <summary>Quit the game once the command result that requested it has been delivered (max ~3 s).</summary>
    internal void QuitSoon() {
        StartCoroutine(QuitRoutine());
    }

    private System.Collections.IEnumerator QuitRoutine() {
        yield return null; // let the dispatcher hand the result to the link first
        var start = Time.realtimeSinceStartup;
        while (Link != null && Link.PendingResults > 0 && Time.realtimeSinceStartup - start < 3f) yield return null;
        // A final event, flushed to the daemon before quitting (a crash on quit then shows after it).
        var marker = Events.AddState("quit_requested", new Newtonsoft.Json.Linq.JObject {
            ["scene"] = Game.GameCommands.CurrentScene(), ["realtime"] = Time.realtimeSinceStartup
        });
        var seq = marker.Value<long>("seq");
        var flushStart = Time.realtimeSinceStartup;
        while (Link != null && Link.SentEventSeq < seq && Time.realtimeSinceStartup - flushStart < 2f) yield return null;
        yield return new WaitForSecondsRealtime(0.2f);
        Link?.SendGoodbyeBlocking(1.5f);
        Logger.LogInfo("Quitting the game (game/quit)");
        Application.Quit();
    }

    private void OnDestroy() {
        Application.quitting -= OnApplicationQuitting;
        Companion?.Stop("plugin destroyed");
        InputInjector.Clear();
    }
}
