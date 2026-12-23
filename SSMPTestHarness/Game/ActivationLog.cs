using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// The activation log of a recording: when and where short effects and attack objects are switched on and off, on or off camera. Only reads the game
/// (a list of renderers looked at at the end of each frame, within a time budget); nothing is added to any game object, nothing runs without a recording.
/// </summary>
internal sealed class ActivationLog {
    private const float BudgetMs = 0.2f, AttachSliceMs = 3f;
    private const int MaxEvents = 50000, UiLayer = 5;

    private sealed class Watched {
        public Renderer R = null!;
        public GameObject Go = null!;
        public Transform T = null!;
        public ParticleSystem? System;
        public VisualEvent? Open;
        public bool On;
    }

    private readonly HarnessPlugin _plugin;
    private readonly Func<Transform, string> _key, _role;
    private readonly Func<Transform, bool> _remote;
    private readonly Action<Action> _guard;
    private readonly List<Watched> _list = new();
    private readonly HashSet<int> _known = new(), _roots = new();
    private readonly Queue<GameObject> _newRoots = new();
    private readonly List<GameObject> _rootList = new();
    private readonly List<VisualEvent> _events = new();
    private Coroutine? _loop;
    private VisualEvent? _watching;
    private int _cursor, _rootCount, _frames, _cycleStart, _sinceRoots;
    private double _totalMs, _maxMs, _attachMs;

    public int Dropped { get; private set; }
    public int Count => _events.Count;
    public int WatchedCount => _list.Count;
    public double MeanMs => _frames > 0 ? _totalMs / _frames : 0;
    /// <summary>The longest step of one frame, without the start-up of each room.</summary>
    public double MaxMs => _maxMs;
    public double StartMs => _attachMs;
    /// <summary>Most frames one look at the whole list took: an event time is this many frames late at most.</summary>
    public int CycleFrames { get; private set; }
    public bool Running => _loop != null;

    public ActivationLog(HarnessPlugin plugin, Func<Transform, string> key, Func<Transform, string> role, Func<Transform, bool> remote, Action<Action> guard) {
        _plugin = plugin;
        _key = key;
        _role = role;
        _remote = remote;
        _guard = guard;
    }

    public void Start() {
        Stop();
        _events.Clear();
        _frames = CycleFrames = Dropped = 0;
        _totalMs = _maxMs = _attachMs = 0;
        _loop = _plugin.StartCoroutine(Loop());
    }

    public void Stop() {
        if (_loop == null) return;
        _plugin.StopCoroutine(_loop);
        _loop = null;
        _guard(Detach);
    }

    /// <summary>Events after <paramref name="since"/> (a count), at most <paramref name="max"/>.</summary>
    public List<VisualEvent> Read(int since, int max) {
        since = Mathf.Clamp(since, 0, _events.Count);
        return _events.GetRange(since, Math.Min(max, _events.Count - since));
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Lets go of the room: what is still on is logged without an end.</summary>
    private void Detach() {
        var now = Now;
        foreach (var w in _list)
            if (w.Open != null) Add(w.Open);
        if (_watching != null) {
            _watching.t1 = now;
            Add(_watching);
            _watching = null;
        }

        _list.Clear();
        _known.Clear();
        _roots.Clear();
        _newRoots.Clear();
        _rootList.Clear();
    }

    private void Add(VisualEvent e) {
        if (_events.Count < MaxEvents) _events.Add(e);
        else Dropped++;
    }

    /// <summary>Takes up the room that has just loaded; spread over frames. Part of the recorder's start-up.</summary>
    public IEnumerator Attach(string scene) {
        if (_loop == null) yield break;
        var watch = Stopwatch.StartNew();
        _guard(Detach);
        var renderers = Array.Empty<Renderer>();
        _guard(() => {
            renderers = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            NewRoots();
            _newRoots.Clear(); // all of them are in the list just taken
        });
        foreach (var r in renderers) {
            if (watch.Elapsed.TotalMilliseconds >= AttachSliceMs) {
                _attachMs = Math.Max(_attachMs, watch.Elapsed.TotalMilliseconds);
                yield return null;
                watch.Restart();
            }

            if (r != null) _guard(() => Take(r, false, 0));
        }

        _attachMs = Math.Max(_attachMs, watch.Elapsed.TotalMilliseconds);
        _cursor = 0;
        _cycleStart = Time.frameCount;
        _watching = new VisualEvent { scene = scene, t0 = Now };
    }

    /// <summary>
    /// Watched: particle systems (but not those running in a loop, which are ambience), and renderers that are switched off now, belong to a spawned
    /// copy, or to something fought, hit by, stood on or used. Scenery that is just there is left alone.
    /// </summary>
    private void Take(Renderer r, bool spawned, long now) {
        if (!_known.Add(r.GetInstanceID())) return;
        var go = r.gameObject;
        var t = r.transform;
        if (go.layer == UiLayer || _remote(t)) return;
        var root = t.root.name;
        if (root == "_GameCameras") return;
        var hero = HeroController.UnsafeInstance;
        if (hero != null && t.IsChildOf(hero.transform)) return;
        var w = new Watched { R = r, Go = go, T = t };
        if (r is ParticleSystemRenderer) {
            w.System = go.GetComponent<ParticleSystem>();
            if (w.System == null || (w.System.main.loop && w.System.isPlaying)) return;
        }

        w.On = On(w);
        if (w.System == null && w.On && !root.EndsWith("(Clone)", StringComparison.Ordinal) && _role(t) == "scenery") return;
        // a copy made just now that is already showing has just appeared
        if (spawned && w.On) Begin(w, now);
        _list.Add(w);
    }

    private static bool On(Watched w) =>
        w.Go.activeInHierarchy && (w.System != null ? w.System.isPlaying && w.System.emission.enabled : w.R.enabled);

    private void Begin(Watched w, long now) {
        var p = w.T.position;
        var e = w.Open = new VisualEvent {
            key = _key(w.T), kind = w.System != null ? "p" : "s", scene = _watching?.scene ?? "", t0 = now, x = R(p.x), y = R(p.y), z = R(p.z), x1 = R(p.x), y1 = R(p.y)
        };
        e.role = e.key.StartsWith("entity:", StringComparison.Ordinal) ? "gameplay" : _role(w.T);
        Hero(e);
    }

    private static void Hero(VisualEvent e) {
        var hero = HeroController.UnsafeInstance;
        if (hero == null) return;
        var p = hero.transform.position;
        e.hx = R(p.x);
        e.hy = R(p.y);
    }

    private static double R(float v) => Math.Round(v, 2);

    private IEnumerator Loop() {
        var endOfFrame = new WaitForEndOfFrame();
        var watch = new Stopwatch();
        while (true) {
            yield return endOfFrame;
            if (_watching == null) continue; // between rooms
            watch.Restart();
            _guard(() => Look(watch));
            var ms = watch.Elapsed.TotalMilliseconds;
            _frames++;
            _totalMs += ms;
            _maxMs = Math.Max(_maxMs, ms);
        }
    }

    private void Look(Stopwatch watch) {
        var now = Now;
        // copies made since the last frame arrive as new root objects; the count costs nearly nothing, a full look now and then catches swaps
        if (RootCount() != _rootCount || ++_sinceRoots >= 30) NewRoots();
        while (_newRoots.Count > 0 && watch.Elapsed.TotalMilliseconds < BudgetMs) {
            var root = _newRoots.Dequeue();
            if (root == null) continue;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true)) Take(r, true, now);
        }

        for (var n = 0; n < _list.Count; n++) {
            if (n > 0 && (n & 15) == 0 && watch.Elapsed.TotalMilliseconds >= BudgetMs) break;
            if (_cursor >= _list.Count) {
                _cursor = 0;
                CycleFrames = Math.Max(CycleFrames, Time.frameCount - _cycleStart);
                _cycleStart = Time.frameCount;
            }

            var w = _list[_cursor];
            if (w.R == null) {
                if (w.Open != null) End(w, now);
                _list[_cursor] = _list[_list.Count - 1];
                _list.RemoveAt(_list.Count - 1);
                continue;
            }

            var on = On(w);
            if (on && !w.On) Begin(w, now);
            else if (on && w.Open != null) {
                var p = w.T.position;
                w.Open.x1 = R(p.x);
                w.Open.y1 = R(p.y);
            } else if (!on && w.Open != null) End(w, now);

            w.On = on;
            _cursor++;
        }
    }

    /// <summary>The place stays the last one seen while on: a pooled object may be moved away as it is switched off.</summary>
    private void End(Watched w, long now) {
        var e = w.Open!;
        w.Open = null;
        e.t1 = now;
        Hero(e);
        Add(e);
    }

    private int RootCount() {
        var n = _plugin.gameObject.scene.rootCount; // where kept objects live
        for (var i = 0; i < SceneManager.sceneCount; i++) n += SceneManager.GetSceneAt(i).rootCount;
        return n;
    }

    private void NewRoots() {
        _sinceRoots = 0;
        _rootCount = RootCount();
        for (var i = -1; i < SceneManager.sceneCount; i++) {
            var scene = i < 0 ? _plugin.gameObject.scene : SceneManager.GetSceneAt(i);
            if (!scene.isLoaded && i >= 0) continue;
            scene.GetRootGameObjects(_rootList);
            foreach (var go in _rootList)
                if (_roots.Add(go.GetInstanceID())) _newRoots.Enqueue(go);
        }
    }
}
