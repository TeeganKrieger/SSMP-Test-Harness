using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Shared.PlayTest;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

namespace SSMPTestRecorder;

/// <summary>
/// Play test recorder. RECORD ONLY: it reads game state and the log and writes a local file; optionally it uploads the
/// same lines. It has no command channel and never reads what a server answers. The one thing it does to the game: while
/// its feedback window is open, keys and controller are held back from it (<see cref="InputHold"/>).
/// </summary>
[BepInPlugin(Guid, "SSMP Test Recorder", "0.2.0")]
[BepInDependency("ssmp_resynced", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("ssmp", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class RecorderPlugin : BaseUnityPlugin, ILogListener {
    public const string Guid = "ssmp-test-recorder";
    private const int MaxQueued = 4000;
    private const int PerNameAndSecond = 30;
    private const int MaxEntities = 120;

    private readonly ConcurrentQueue<(DateTime time, string source, LogLevel level, string message)> _log = new();
    private readonly Dictionary<string, int> _rate = new();
    private readonly SsmpReader _ssmp = new();
    private Scrubber _scrubber = null!;
    private RecordFile? _file;
    private Uploader? _uploader;
    private ConfigEntry<KeyCode> _markKey = null!;
    private KeyCode? _testKey;
    private KeyCode MarkKey => _testKey ?? _markKey.Value;
    private string _scene = "";
    private string? _player;
    private float _nextSample, _nextEntities, _nextPerf, _nextSlow;
    private int _frames, _dropped, _marks;
    private float _frameTime, _frameMax;
    private bool _wasDead, _closed, _markPressed;
    private GUIStyle? _style;
    private readonly FeedbackWindow _window = new();
    private readonly InputHold _hold = new();
    private readonly HashSet<KeyCode> _held = new();
    private float _releaseSince = -1, _fps, _fpsTime;
    private int _fpsFrames, _undrawn;
    private static RecorderPlugin? _instance;

    private void Awake() {
        var enabled = Config.Bind("Recording", "Enabled", true, "Record this game for the play test.");
        _markKey = Config.Bind("Recording", "MarkKey", KeyCode.F8, "Press when something looks wrong: the moment is noted and a feedback window opens.");
        var maxMb = Config.Bind("Recording", "MaxMegabytes", 300, "Size limit of one session before compression; the oldest part is dropped. Old sessions are limited to the same size in total.");
        var url = Config.Bind("Live", "Url", "", "Optional: address the recording is also sent to while you play. Empty (default) = nothing is sent.");
        var token = Config.Bind("Live", "Token", "", "Record-only token that belongs to the address. Empty (default) = nothing is sent.");
        if (!enabled.Value) return;

        _scrubber = new Scrubber(Environment.UserName, Environment.MachineName,
            Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        var dir = Path.Combine(Paths.BepInExRootPath, "playtest-records");
        var bytes = Math.Max(5, Math.Min(1000, maxMb.Value)) * 1048576L;
        var session = System.Guid.NewGuid().ToString("N");
        var name = "playtest-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + session.Substring(0, 6);
        try {
            RecordFile.PackLeftovers(dir);
            RecordFile.Prune(dir, bytes);
            _file = new RecordFile(dir, name, bytes);
            if (url.Value.Trim().Length > 0 && token.Value.Trim().Length > 0) _uploader = new Uploader(url.Value.Trim(), token.Value.Trim(), session);
            Write("header", new JObject {
                ["format"] = 1, ["session"] = session, ["recorder"] = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(RecorderPlugin).Assembly)?.InformationalVersion, ["game"] = Application.version,
                ["ssmp"] = _ssmp.Version, ["live"] = _uploader != null
            }, keep: true);
            BepInEx.Logging.Logger.Listeners.Add(this);
            _instance = this;
            try {
                _hold.Install();
            } catch (Exception e) {
                Logger.LogWarning("Keys are only held back from the next frame on: " + e.GetType().Name);
            }

            Logger.LogInfo($"Recording for the play test into BepInEx/playtest-records/{name}.jsonl.gz");
        } catch (Exception e) {
            _file = null;
            Logger.LogWarning("Could not start recording: " + e.GetType().Name);
        }
    }

    // ILogListener ----------------------------------------------------------------------------------------------------

    public void LogEvent(object sender, LogEventArgs args) {
        if (ReferenceEquals(args.Source, Logger) || _log.Count >= MaxQueued) return;
        var message = args.Data?.ToString() ?? "";
        var error = (args.Level & (LogLevel.Error | LogLevel.Fatal)) != 0 ||
                    ((args.Level & LogLevel.Warning) != 0 && message.IndexOf("Exception", StringComparison.Ordinal) >= 0);
        if (!error && !Scrubber.IsTestLine(message)) return;
        _log.Enqueue((DateTime.UtcNow, args.Source.SourceName, args.Level, message));
    }

    public void Dispose() { }

    // Loop --------------------------------------------------------------------------------------------------------------

    private void Update() {
        if (_file == null || _closed) return;
        // First and on its own: whatever else fails, the input comes back
        Feedback();
        try {
            var now = Time.realtimeSinceStartup;
            var dt = Time.unscaledDeltaTime;
            _frames++;
            _frameTime += dt;
            if (dt > _frameMax) _frameMax = dt;

            _fpsFrames++;
            _fpsTime += dt;
            if (_fpsTime >= 1f) {
                _fps = _fpsFrames / _fpsTime;
                _fpsFrames = 0;
                _fpsTime = 0;
            }

            var scene = SceneManager.GetActiveScene().name;
            if (scene != _scene) {
                _scene = scene;
                Write("scene", new JObject());
            }

            if (_markPressed) {
                _markPressed = false;
                MarkAndAsk();
            }
            DrainLog();
            var hero = HeroController.UnsafeInstance;
            var dead = hero != null && hero.cState.dead;
            if (dead && !_wasDead) Write("death", new JObject());
            _wasDead = dead;

            if (now >= _nextSample) {
                _nextSample = now + 0.5f;
                Sample();
            }

            if (now >= _nextEntities) {
                _nextEntities = now + 1f;
                Entities();
            }

            if (now >= _nextPerf) {
                _nextPerf = now + 10f;
                Perf();
            }

            if (now >= _nextSlow) {
                _nextSlow = now + 1f;
                _rate.Clear();
                _file.Flush();
                _uploader?.Send();
            }
        } catch (Exception e) {
            // Never disturb the game; say so once a minute at most.
            _nextSample = _nextEntities = _nextPerf = _nextSlow = Time.realtimeSinceStartup + 60f;
            Logger.LogWarning("Recording problem: " + e.GetType().Name);
        }
    }

    private void DrainLog() {
        for (var i = 0; i < 500 && _log.TryDequeue(out var entry); i++) {
            var (time, source, level, message) = entry;
            if (Scrubber.IsTestLine(message)) {
                var data = _scrubber.Event(message);
                if (data == null || Limited((string?) data["event"] ?? "")) continue;
                Write("event", new JObject { ["data"] = data }, time);
            } else {
                var text = _scrubber.LogLine(source, message);
                if (text == null || Limited(text)) continue;
                Write("error", new JObject { ["source"] = _scrubber.Text(source), ["level"] = level.ToString(), ["text"] = text }, time);
            }
        }
    }

    /// <summary>At most a few dozen lines of the same kind per second; the rest is only counted.</summary>
    private bool Limited(string kind) {
        _rate.TryGetValue(kind, out var n);
        _rate[kind] = n + 1;
        if (n < PerNameAndSecond) return false;
        _dropped++;
        return true;
    }

    private static double R(float v) => Math.Round(v, 2);

    private JObject? Hero() {
        var hero = HeroController.UnsafeInstance;
        if (hero == null) return null; // main menu: leave the player data alone
        var pd = PlayerData.instance;
        if (pd == null) return null;
        var p = hero.transform.position;
        return new JObject { ["x"] = R(p.x), ["y"] = R(p.y), ["health"] = pd.health, ["maxHealth"] = pd.maxHealth, ["silk"] = pd.silk };
    }

    private void Sample() {
        var name = _ssmp.Username();
        if (!string.IsNullOrEmpty(name) && name != _player) {
            _player = name;
            _scrubber.AllowPlayerName(name);
            Write("player", new JObject(), keep: true);
        }

        var players = Players();
        var hero = Hero();
        if (hero == null && players.Count == 0) return;
        Write("sample", new JObject { ["hero"] = hero, ["sceneHost"] = _ssmp.IsSceneHost(), ["players"] = players });
    }

    private JObject Enemy(HealthManager hm, ushort? id) {
        var p = hm.transform.position;
        return new JObject {
            ["id"] = id, ["name"] = _scrubber.Text(hm.gameObject.name), ["x"] = R(p.x), ["y"] = R(p.y), ["hp"] = hm.hp,
            ["dead"] = hm.isDead, ["active"] = hm.gameObject.activeInHierarchy
        };
    }

    private void Entities() {
        var map = _ssmp.EntityMap();
        if (map.Count == 0) return;
        var list = new JArray();
        foreach (var pair in map.OrderBy(p => p.Value)) {
            if (list.Count >= MaxEntities) break;
            var go = pair.Key;
            if (go == null || !go.activeInHierarchy) continue;
            var hm = go.GetComponent<HealthManager>();
            var p = go.transform.position;
            list.Add(hm != null ? Enemy(hm, pair.Value) : new JObject {
                ["id"] = pair.Value, ["name"] = _scrubber.Text(go.name), ["x"] = R(p.x), ["y"] = R(p.y), ["active"] = true
            });
        }

        Write("entities", new JObject { ["list"] = list });
    }

    private JArray Players() {
        var players = new JArray();
        foreach (var p in _ssmp.Players()) {
            _scrubber.AllowPlayerName(p.Name);
            var o = new JObject { ["name"] = _scrubber.Text(p.Name), ["inScene"] = p.InScene };
            if (p.Position is { } pos) {
                o["x"] = R(pos.x);
                o["y"] = R(pos.y);
            }

            players.Add(o);
        }

        return players;
    }

    /// <summary>Everything about the moment the key was pressed; a part that cannot be read is left out.</summary>
    private void Mark() {
        var body = new JObject { ["number"] = ++_marks };

        void Part(string name, Func<JToken?> read) {
            try {
                body[name] = read();
            } catch (Exception e) {
                Logger.LogWarning($"Mark without {name}: {e.GetType().Name}");
            }
        }

        var hero = HeroController.UnsafeInstance;
        Part("hero", () => Hero());
        Part("facing", () => hero == null ? null : hero.cState.facingRight ? "right" : "left");
        Part("heroState", () => hero == null ? null : new JArray(hero.cState.GetType().GetFields()
            .Where(f => f.FieldType == typeof(bool) && f.Name != "facingRight" && (bool) f.GetValue(hero.cState))
            .Select(f => f.Name).Cast<object>().ToArray()));
        Part("control", () => hero == null ? null : !hero.controlReqlinquished);
        Part("gameState", () => GameManager.UnsafeInstance == null ? null : GameManager.UnsafeInstance.GameState.ToString());
        Part("enemies", () => {
            var enemies = new JArray();
            if (hero == null) return enemies;
            var map = _ssmp.EntityMap();
            var at = hero.transform.position;
            foreach (var hm in FindObjectsByType<HealthManager>(FindObjectsSortMode.None)
                         .Where(h => (h.transform.position - at).sqrMagnitude < 30f * 30f)
                         .OrderBy(h => (h.transform.position - at).sqrMagnitude).Take(20)) {
                enemies.Add(Enemy(hm, map.TryGetValue(hm.gameObject, out var id) ? id : null));
            }

            return enemies;
        });
        Part("players", Players);
        Part("sceneHost", () => _ssmp.IsSceneHost());
        Part("bossFight", () => _ssmp.InBossFight());
        Part("downed", () => _ssmp.IsDown());
        Part("watching", () => _ssmp.IsWatching());
        Part("ssmp", () => _ssmp.Version);
        Part("rttMs", () => _ssmp.Rtt());
        Part("fps", () => _fps > 0 ? Math.Round(_fps, 1) : null);

        Write("mark", body, keep: true);
        Logger.LogInfo($"Mark {_marks} noted");
    }

    // Feedback window ---------------------------------------------------------------------------------------------------

    /// <summary>The mark is written first; the window only adds to it.</summary>
    private void MarkAndAsk() {
        if (_window.Open || _releaseSince >= 0) return;
        var openedAt = DateTime.UtcNow;
        Mark();
        try {
            // In the pause menu the lower edge is the free one
            var paused = GameManager.UnsafeInstance != null && GameManager.UnsafeInstance.isPaused;
            _window.Show(_marks, openedAt, _scene, !paused && HeroIsLow());
            _undrawn = 0;
            _hold.Begin();
        } catch (Exception e) {
            Abandon("open", e);
        }
    }

    private static bool HeroIsLow() {
        var hero = HeroController.UnsafeInstance;
        var camera = Camera.main;
        return hero != null && camera != null && camera.WorldToViewportPoint(hero.transform.position).y < 0.42f;
    }

    private void Feedback() {
        try {
            if (_window.Open) {
                if (_window.Chosen != FeedbackWindow.Choice.None) Finish(_window.Chosen == FeedbackWindow.Choice.Send);
                // A window that is not drawn cannot be closed by the player: give the game back
                else if (Application.isFocused && ++_undrawn > 600) Abandon("not drawn", null);
                else _hold.Apply();
            }

            if (!_window.Open && _hold.Active) {
                // Wait until the closing keys are up, or the game would take them (Esc would pause)
                var waited = Time.realtimeSinceStartup - _releaseSince;
                if (_releaseSince < 0 || waited > 1.5f || (waited > 0.1f && _held.Count == 0)) Release();
                else _hold.Apply();
            }
        } catch (Exception e) {
            Abandon("update", e);
        }
    }

    private void Finish(bool send) {
        if (send) {
            Save(sent: true);
            _window.Noted();
        }

        _window.Close();
        _releaseSince = Time.realtimeSinceStartup;
    }

    /// <summary>The window's content as a "feedback" line; nothing when it is empty.</summary>
    private void Save(bool sent) {
        var text = _scrubber.TypedText(_window.Text).Trim();
        if (text.Length == 0 && _window.Kind < 0) return;
        Write("feedback", new JObject {
            ["number"] = _window.Number, ["kind"] = _window.Kind >= 0 ? FeedbackWindow.Kinds[_window.Kind].Id : null, ["text"] = text,
            ["openedAt"] = Stamp(_window.OpenedAt), ["sent"] = sent, ["sentAt"] = sent ? Stamp(DateTime.UtcNow) : null,
            ["openedScene"] = _window.Scene
        }, keep: true);
        Logger.LogInfo($"Feedback for mark {_window.Number} saved");
    }

    /// <summary>Closes a window the player did not close: what is in it is kept, marked as not sent.</summary>
    private void CloseUnsent() {
        if (!_window.Open) return;
        try {
            Save(sent: false);
        } catch (Exception e) {
            Logger.LogWarning("Could not keep the unsent text: " + e.GetType().Name);
        }

        _window.Close();
    }

    private void Release() {
        _releaseSince = -1;
        _hold.End(problem => Logger.LogWarning("Could not give back a part of the input: " + problem));
    }

    /// <summary>The fail-safe: close and give everything back, whatever happened.</summary>
    private void Abandon(string where, Exception? e) {
        CloseUnsent();
        Release();
        Logger.LogWarning($"Feedback window closed ({where}{(e == null ? "" : ": " + e.GetType().Name)})");
    }

    // For our own tests, reachable only by reflection from inside the game; nothing calls these from outside.
    private static void TestOpen() {
        if (_instance is { } plugin && !plugin.OtherTextField()) plugin.MarkAndAsk();
    }

    private static void TestText(string text, int kind) {
        if (_instance is not { } plugin || !plugin._window.Open) return;
        plugin._window.Text = text.Length > FeedbackWindow.MaxLength ? text.Substring(0, FeedbackWindow.MaxLength) : text;
        plugin._window.Kind = kind >= 0 && kind < FeedbackWindow.Kinds.Length ? kind : -1;
    }

    /// <summary>Types through the real text field, one character a frame.</summary>
    private static void TestType(string text) {
        if (_instance is { } plugin && plugin._window.Open) plugin._window.Typing += text;
    }

    /// <summary>Another mark key until the game is closed; the settings file is not touched.</summary>
    private static void TestMarkKey(string key) {
        if (_instance is { } plugin && Enum.TryParse(key, true, out KeyCode code)) plugin._testKey = code;
    }

    private static void TestSend() {
        if (_instance is { } plugin && plugin._window.Open) plugin._window.Chosen = FeedbackWindow.Choice.Send;
    }

    private static void TestCancel() {
        if (_instance is { } plugin && plugin._window.Open) plugin._window.Chosen = FeedbackWindow.Choice.Cancel;
    }

    private static string GetTestState() => _instance is not { } plugin ? "not recording" :
        $"open={plugin._window.Open} held={plugin._hold.Active} marks={plugin._marks} kind={plugin._window.Kind} key={plugin.MarkKey} " +
        $"otherTextField={plugin.OtherTextField()} text={plugin._window.Text}";

    /// <summary>The mod's chat or name field, or any other text field: then the key is a letter or nothing.</summary>
    private bool OtherTextField() {
        try {
            if (_ssmp.IsTyping()) return true;
            if (GUIUtility.keyboardControl != 0 && typeof(GUIUtility).GetProperty("textFieldInput", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                    ?.GetValue(null) is true) return true;
            var selected = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            return selected != null && selected.GetComponents<MonoBehaviour>().Any(c => c != null && c.GetType().Name.EndsWith("InputField", StringComparison.Ordinal) &&
                c.GetType().GetProperty("isFocused")?.GetValue(c) is true);
        } catch (Exception) {
            return false;
        }
    }

    private void Perf() {
        if (_frames == 0 || _frameTime <= 0) return;
        Write("perf", new JObject {
            ["fps"] = Math.Round(_frames / _frameTime, 1), ["frameMsMax"] = Math.Round(_frameMax * 1000, 1),
            ["managedMB"] = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1),
            ["unityMB"] = Math.Round(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0, 1),
            ["gc0"] = GC.CollectionCount(0), ["linesDropped"] = _dropped
        });
        _frames = 0;
        _frameTime = _frameMax = 0;
    }

    private static string Stamp(DateTime time) => time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private void Write(string kind, JObject body, DateTime? time = null, bool keep = false) {
        var line = new JObject {
            ["t"] = Stamp(time ?? DateTime.UtcNow),
            ["k"] = kind, ["player"] = _player, ["scene"] = _scene
        };
        foreach (var property in body.Properties()) line[property.Name] = property.Value;
        var text = line.ToString(Formatting.None);
        _file?.Write(text, keep);
        _uploader?.Add(text);
    }

    // End ----------------------------------------------------------------------------------------------------------------

    private void OnApplicationQuit() {
        Abandon();
        Close();
    }

    private void OnDisable() => Abandon();

    private void Abandon() {
        CloseUnsent();
        if (_hold.Active) Release();
    }

    private void OnApplicationFocus(bool focused) => _held.Clear(); // key releases get lost meanwhile

    private void LateUpdate() => _hold.ShowCursor();

    private void Close() {
        if (_file == null || _closed) return;
        try {
            DrainLog();
            Write("end", new JObject { ["marks"] = _marks, ["linesDropped"] = _dropped });
            _closed = true;
            BepInEx.Logging.Logger.Listeners.Remove(this);
            _uploader?.Send();
            _file.Pack();
        } catch (Exception e) {
            Logger.LogWarning("Could not pack the recording: " + e.GetType().Name);
        }
    }

    // The mark key is read from the GUI events (as the game's own input system leaves them alone). Shown: the feedback
    // window, "Noted" after it, and one line at the main menu.
    private void OnGUI() {
        if (_file == null || _closed) return;
        try {
            var e = Event.current;
            if (e.type == EventType.KeyUp) _held.Remove(e.keyCode);
            if (e.type == EventType.KeyDown && e.keyCode != KeyCode.None && _held.Add(e.keyCode) && e.keyCode == MarkKey &&
                !_window.Open && !OtherTextField()) _markPressed = true;

            if (_window.Open) _undrawn = 0;
            _window.Draw();
            if (_scene != "Menu_Title" || _window.Open) return;
            _style ??= new GUIStyle(GUI.skin.label) { fontSize = 16, alignment = TextAnchor.LowerCenter };
            GUI.Label(new Rect(0, Screen.height - 30, Screen.width, 26), $"Recording for the play test ({MarkKey}: feedback)", _style);
        } catch (ExitGUIException) {
            throw;
        } catch (Exception e) {
            Abandon("draw", e);
        }
    }
}
