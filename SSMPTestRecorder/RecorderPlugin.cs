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
using UnityEngine.SceneManagement;

namespace SSMPTestRecorder;

/// <summary>
/// Play test recorder. RECORD ONLY: it reads game state and the log and writes a local file; optionally it uploads the
/// same lines. It has no command channel, never reads what a server answers, and changes nothing in the game.
/// </summary>
[BepInPlugin(Guid, "SSMP Test Recorder", "0.1.0")]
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
    private string _scene = "";
    private string? _player;
    private float _nextSample, _nextEntities, _nextPerf, _nextSlow;
    private int _frames, _dropped, _marks;
    private float _frameTime, _frameMax;
    private bool _wasDead, _closed, _markPressed;
    private GUIStyle? _style;

    private void Awake() {
        var enabled = Config.Bind("Recording", "Enabled", true, "Record this game for the play test.");
        _markKey = Config.Bind("Recording", "MarkKey", KeyCode.F8, "Press when something looks wrong: time, room and nearby enemies are noted.");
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
        try {
            var now = Time.realtimeSinceStartup;
            var dt = Time.unscaledDeltaTime;
            _frames++;
            _frameTime += dt;
            if (dt > _frameMax) _frameMax = dt;

            var scene = SceneManager.GetActiveScene().name;
            if (scene != _scene) {
                _scene = scene;
                Write("scene", new JObject());
            }

            if (_markPressed) {
                _markPressed = false;
                Mark();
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

    private void Mark() {
        var hero = HeroController.UnsafeInstance;
        var map = _ssmp.EntityMap();
        var enemies = new JArray();
        if (hero != null) {
            var at = hero.transform.position;
            foreach (var hm in FindObjectsByType<HealthManager>(FindObjectsSortMode.None)
                         .Where(h => (h.transform.position - at).sqrMagnitude < 30f * 30f)
                         .OrderBy(h => (h.transform.position - at).sqrMagnitude).Take(20)) {
                enemies.Add(Enemy(hm, map.TryGetValue(hm.gameObject, out var id) ? id : null));
            }
        }

        Write("mark", new JObject { ["number"] = ++_marks, ["hero"] = Hero(), ["enemies"] = enemies }, keep: true);
        Logger.LogInfo($"Mark {_marks} noted");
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

    private void Write(string kind, JObject body, DateTime? time = null, bool keep = false) {
        var line = new JObject {
            ["t"] = (time ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            ["k"] = kind, ["player"] = _player, ["scene"] = _scene
        };
        foreach (var property in body.Properties()) line[property.Name] = property.Value;
        var text = line.ToString(Formatting.None);
        _file?.Write(text, keep);
        _uploader?.Add(text);
    }

    // End ----------------------------------------------------------------------------------------------------------------

    private void OnApplicationQuit() => Close();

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

    // The mark key is read from the GUI events (as the game's own input system leaves them alone); the only thing shown is
    // one line at the main menu.
    private void OnGUI() {
        if (_file == null) return;
        if (Event.current is { type: EventType.KeyDown } key && key.keyCode != KeyCode.None && key.keyCode == _markKey.Value) _markPressed = true;
        if (_scene != "Menu_Title") return;
        _style ??= new GUIStyle(GUI.skin.label) { fontSize = 16, alignment = TextAnchor.LowerCenter };
        GUI.Label(new Rect(0, Screen.height - 30, Screen.width, 26), "Recording for the play test", _style);
    }
}
