using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// The activation log of a recording: when and where short effects and attack objects are switched on and off, on or off camera. Looks at the game at
/// the end of each frame within a time budget; nothing is added to any game object, nothing runs or stays patched without a recording.
///
/// What cannot start is not looked at each frame. Hot (every frame): renderers that are off on an active object, running entries, and one check per
/// switched off object tree (its root), whatever hangs below it. Parked: idle pooled objects (children of the object pool), woken by the pool's
/// Spawn. Cold: what has been on since the room loaded (only its switching off matters). Every entry knows when it was last looked at, so an event
/// says how late its start may be.
/// </summary>
internal sealed class ActivationLog {
    private const float HotMs = 0.33f, AllMs = 0.38f, AttachSliceMs = 3f;
    private const int MaxEvents = 50000, UiLayer = 5, SlowPassMs = 50;

    private enum Place { Hot, Cold, Off }

    private abstract class Node {
        public long Looked;
    }

    private sealed class Watched : Node {
        public Renderer R = null!;
        public GameObject Go = null!;
        public Transform T = null!;
        public ParticleSystem? System;
        public VisualEvent? Open;
        public bool On;
        public Spawn? From;
    }

    private sealed class Spawn {
        public GameObject Go = null!;
        public int Id;
        public long T;
        public double X, Y;
    }

    /// <summary>A switched off object (itself, not only by a parent) and the entries below it: none of them can show before it is switched on.</summary>
    private sealed class Gate : Node {
        public GameObject Go = null!;
        public readonly List<Watched> Held = new();
        public bool Parked, Gone;
    }

    private sealed class Ring {
        public readonly List<Node> Items = new();
        public int Cursor;

        public void RemoveAtCursor() {
            Items[Cursor] = Items[Items.Count - 1];
            Items.RemoveAt(Items.Count - 1);
        }

        public void Clear() {
            Items.Clear();
            Cursor = 0;
        }
    }

    private readonly HarnessPlugin _plugin;
    private readonly Func<Transform, string> _key, _role;
    private readonly Func<Transform, bool> _remote;
    private readonly Action<Action> _guard;
    private readonly Ring _hot = new(), _cold = new(), _parked = new();
    private readonly Dictionary<int, Gate> _gates = new();
    private readonly Dictionary<int, Watched?> _known = new();
    private readonly HashSet<int> _roots = new();
    private readonly Queue<GameObject> _newRoots = new();
    private readonly List<Spawn> _spawned = new();
    private int _spawns;
    private readonly List<GameObject> _rootList = new();
    private readonly List<VisualEvent> _events = new();
    private Transform? _pool;
    private Harmony? _harmony;
    private static ActivationLog? _current;
    private Coroutine? _loop;
    private VisualEvent? _watching;
    private int _rootCount, _frames, _cycleStart, _sinceRoots, _entries, _particles, _passes, _cycleFramesMax;
    private long _rootsLooked, _passStart, _watchedMs, _ageMax, _ageSum;
    private double _totalMs, _maxMs, _attachMs;
    private JObject _list = new();

    public int Dropped { get; private set; }
    public double LastMs { get; private set; }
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
        Reset();
        _current = this;
        _guard(() => {
            _harmony = new Harmony(HarnessPlugin.Id + ".visuallog");
            var spawn = AccessTools.Method(typeof(ObjectPool), nameof(ObjectPool.Spawn),
                new[] { typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool) });
            _harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(ActivationLog), nameof(Spawned)));
        });
        _loop = _plugin.StartCoroutine(Loop());
    }

    public void Reset() {
        _events.Clear();
        _frames = _cycleFramesMax = Dropped = _passes = 0;
        _totalMs = _maxMs = _attachMs = LastMs = 0;
        _watchedMs = _ageMax = _ageSum = 0;
        _list = new JObject();
    }

    public void Stop() {
        if (_loop == null) return;
        _plugin.StopCoroutine(_loop);
        _loop = null;
        _current = null;
        _guard(() => _harmony?.UnpatchSelf());
        _harmony = null;
        _guard(Detach);
    }

    /// <summary>The pool has placed and switched on an object. It calls itself for a pool it has to make first, hence the check.</summary>
    private static void Spawned(GameObject __result) {
        if (__result == null || _current is not { } log || (log._spawned.Count > 0 && log._spawned[^1].Go == __result)) return;
        var p = __result.transform.position;
        log._spawned.Add(new Spawn { Go = __result, Id = ++log._spawns, T = Now, X = R(p.x), Y = R(p.y) });
    }

    /// <summary>For the cost line: the log's own time, the list and how old its looks were.</summary>
    public void Report(JObject res) {
        res["activationMsMean"] = Math.Round(_frames > 0 ? _totalMs / _frames : 0, 3);
        // the longest step of one frame, without the start-up of each room
        res["activationMsMax"] = Math.Round(_maxMs, 2);
        res["activationStartMsMax"] = Math.Round(_attachMs, 2);
        res["activationEvents"] = _events.Count;
        res["activationDropped"] = Dropped;
        res["activationList"] = _watching != null ? Composition() : _list;
        var watched = _watchedMs + (_watching != null ? Now - _watching.t0 : 0);
        res["activationPassesPerSec"] = Math.Round(watched > 0 ? _passes * 1000.0 / watched : 0, 1);
        // time between two looks at the things that can start: an event time is this late at most, a shorter flash can be missed
        res["activationAgeMsMean"] = _passes > 0 ? _ageSum / _passes : 0;
        res["activationAgeMsMax"] = _ageMax;
        res["activationCycleFramesMax"] = _cycleFramesMax;
    }

    private JObject Composition() {
        int gates = 0, live = 0, below = 0, parked = 0;
        foreach (var n in _hot.Items)
            if (n is Gate { Gone: false } g) { gates++; below += g.Held.Count; }
            else if (n is Watched) live++;
        foreach (var n in _parked.Items)
            if (n is Gate { Gone: false } g) parked += g.Held.Count;
        return new JObject {
            ["renderers"] = _entries, ["particleSystems"] = _particles, ["hotEach"] = live, ["switchedOffTrees"] = gates, ["underThem"] = below,
            ["pooledIdle"] = parked, ["cold"] = _cold.Items.Count
        };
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
        if (_watching != null) {
            _list = Composition();
            foreach (var n in _hot.Items)
                if (n is Watched { Open: not null } w) Add(w.Open);
            _watchedMs += now - _watching.t0;
            _watching.t1 = now;
            Add(_watching);
            _watching = null;
        }

        _hot.Clear();
        _cold.Clear();
        _parked.Clear();
        _gates.Clear();
        _known.Clear();
        _roots.Clear();
        _newRoots.Clear();
        _spawned.Clear();
        _rootList.Clear();
        _entries = _particles = 0;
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
            var pool = Object.FindFirstObjectByType<ObjectPool>(FindObjectsInactive.Include);
            _pool = pool != null ? pool.transform : null;
            renderers = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            NewRoots(Now);
            _newRoots.Clear(); // all of them are in the list just taken
        });
        foreach (var r in renderers) {
            if (watch.Elapsed.TotalMilliseconds >= AttachSliceMs) {
                _attachMs = Math.Max(_attachMs, watch.Elapsed.TotalMilliseconds);
                yield return null;
                watch.Restart();
            }

            if (r != null) _guard(() => Take(r, false, Now, null));
        }

        _attachMs = Math.Max(_attachMs, watch.Elapsed.TotalMilliseconds);
        var now = Now;
        foreach (var ring in new[] { _hot, _cold, _parked })
            foreach (var n in ring.Items) n.Looked = now;
        _passStart = now;
        _cycleStart = Time.frameCount;
        _watching = new VisualEvent { scene = scene, t0 = now };
    }

    /// <summary>
    /// Watched: particle systems (but not scenery running in a loop, which is ambience), and renderers that are switched off now, belong to a spawned
    /// copy, or to something fought, hit by, stood on or used. Scenery that is just there is left alone. <paramref name="looked"/>: when this one was
    /// last known not to be there.
    /// </summary>
    private void Take(Renderer r, bool spawned, long looked, Spawn? from) {
        var known = r.GetInstanceID();
        if (_known.ContainsKey(known)) return;
        _known[known] = null;
        var go = r.gameObject;
        var t = r.transform;
        if (go.layer == UiLayer || _remote(t)) return;
        var root = t.root.name;
        if (root == "_GameCameras") return;
        var hero = HeroController.UnsafeInstance;
        if (hero != null && t.IsChildOf(hero.transform)) return;
        var w = new Watched { R = r, Go = go, T = t, Looked = looked, From = from };
        if (r is ParticleSystemRenderer) {
            w.System = go.GetComponent<ParticleSystem>();
            // Loops of the scenery are ambience. One of an enemy that happens to run at the first look is not: a dash
            // trail caught mid-dash would be missing from this game's log for the whole recording
            if (w.System == null || (w.System.main.loop && w.System.isPlaying
                && !_key(t).StartsWith("entity:", StringComparison.Ordinal) && _role(t) == "scenery")) return;
        }

        var on = On(w);
        if (w.System == null && on && !spawned && !root.EndsWith("(Clone)", StringComparison.Ordinal) && _role(t) == "scenery") return;
        _entries++;
        _known[known] = w;
        if (w.System != null) _particles++;
        // a copy made just now that is already showing has just appeared; what was there when the room loaded has not
        w.On = on && !spawned;
        var place = Look(w, Now);
        Put(w, place);
    }

    private static bool On(Watched w) =>
        w.Go.activeInHierarchy && (w.System != null ? w.System.isPlaying && w.System.emission.enabled : w.R.enabled);

    /// <summary>Looks at one entry, notes a start or an end, and says where it belongs from now on.</summary>
    private Place Look(Watched w, long now) {
        var on = On(w);
        if (on && !w.On) Begin(w, now);
        else if (on && w.Open != null) {
            var p = w.T.position;
            w.Open.x1 = R(p.x);
            w.Open.y1 = R(p.y);
        } else if (!on && w.Open != null) End(w, now);

        w.On = on;
        w.Looked = now;
        return w.Open != null ? Place.Hot : on ? Place.Cold : w.Go.activeInHierarchy ? Place.Hot : Place.Off;
    }

    private void Put(Watched w, Place place) {
        if (place == Place.Hot) _hot.Items.Add(w);
        else if (place == Place.Cold) _cold.Items.Add(w);
        else {
            GameObject? top = null;
            for (var p = w.T; p != null; p = p.parent)
                if (!p.gameObject.activeSelf) top = p.gameObject;
            if (top == null) {
                _hot.Items.Add(w);
                return;
            }

            var id = top.GetInstanceID();
            if (!_gates.TryGetValue(id, out var gate)) {
                _gates[id] = gate = new Gate { Go = top, Looked = w.Looked, Parked = Pooled(top) };
                (gate.Parked ? _parked : _hot).Items.Add(gate);
            }

            gate.Held.Add(w);
        }
    }

    private bool Pooled(GameObject go) => _pool != null && go.transform.parent == _pool;

    /// <summary>The object is switched on (or gone): its entries are looked at one by one again.</summary>
    private void Open(Gate g, long now) {
        g.Gone = true;
        if (g.Go != null) _gates.Remove(g.Go.GetInstanceID());
        foreach (var w in g.Held) {
            if (w.R == null) continue;
            w.Looked = g.Looked;
            Put(w, Look(w, now));
        }
    }

    private void Begin(Watched w, long now) {
        var p = w.T.position;
        var e = w.Open = new VisualEvent {
            key = _key(w.T), kind = w.System != null ? "p" : "s", scene = _watching?.scene ?? "", t0 = now, late = Math.Max(0, now - w.Looked),
            x = R(p.x), y = R(p.y), z = R(p.z), x1 = R(p.x), y1 = R(p.y)
        };
        e.role = e.key.StartsWith("entity:", StringComparison.Ordinal) ? "gameplay" : _role(w.T);
        if (w.From is { } s) {
            e.spawn = s.Id;
            e.st = s.T;
            e.ox = s.X;
            e.oy = s.Y;
        }

        Hero(e);
    }

    /// <summary>The place stays the last one seen while on: a pooled object may be moved away as it is switched off.</summary>
    private void End(Watched w, long now) {
        var e = w.Open!;
        w.Open = null;
        e.t1 = now;
        Hero(e);
        Add(e);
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
            LastMs = 0;
            if (_watching == null) continue; // between rooms
            watch.Restart();
            _guard(() => Frame(watch));
            LastMs = watch.Elapsed.TotalMilliseconds;
            _frames++;
            _totalMs += LastMs;
            _maxMs = Math.Max(_maxMs, LastMs);
        }
    }

    private void Frame(Stopwatch watch) {
        var now = Now;
        // what the pool has just handed out: seen in the very frame
        foreach (var s in _spawned) {
            if (s.Go == null) continue;
            var renderers = s.Go.GetComponentsInChildren<Renderer>(true);
            // its parts start anew, even if taken back and handed out again within one frame
            foreach (var r in renderers) {
                if (!_known.TryGetValue(r.GetInstanceID(), out var w) || w == null) continue;
                if (w.Open != null) End(w, now);
                w.On = false;
                w.From = s;
            }

            if (_gates.TryGetValue(s.Go.GetInstanceID(), out var g)) {
                g.Looked = now;
                Open(g, now);
            }

            // new copies
            foreach (var r in renderers) Take(r, true, now, s);
        }

        _spawned.Clear();

        // other copies arrive as new root objects; the count costs nearly nothing, a full look now and then catches swaps
        if (RootCount() != _rootCount || ++_sinceRoots >= 30) NewRoots(now);
        while (_newRoots.Count > 0 && watch.Elapsed.TotalMilliseconds < HotMs) {
            var root = _newRoots.Dequeue();
            if (root == null) continue;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true)) Take(r, true, _rootsLooked, null);
        }

        _rootsLooked = now;
        HotPass(watch, now);
        var n = 0;
        for (var left = _cold.Items.Count; left > 0 && (n < 8 || watch.Elapsed.TotalMilliseconds < AllMs); left--, n++) {
            if (_cold.Cursor >= _cold.Items.Count) _cold.Cursor = 0;
            var w = (Watched) _cold.Items[_cold.Cursor];
            var place = w.R == null ? Place.Off : Look(w, now);
            if (w.R != null && place == Place.Cold) _cold.Cursor++;
            else {
                _cold.RemoveAtCursor();
                if (w.R != null) Put(w, place);
            }
        }

        // a pooled object switched on by other means than Spawn
        for (var k = 0; k < 4 && _parked.Items.Count > 0; k++) {
            if (_parked.Cursor >= _parked.Items.Count) _parked.Cursor = 0;
            var g = (Gate) _parked.Items[_parked.Cursor];
            if (g.Gone) _parked.RemoveAtCursor();
            else if (g.Go == null || g.Go.activeSelf) {
                _parked.RemoveAtCursor();
                Open(g, now);
            } else if (!Pooled(g.Go)) {
                _parked.RemoveAtCursor();
                g.Parked = false;
                g.Looked = now;
                _hot.Items.Add(g);
            } else {
                g.Looked = now;
                _parked.Cursor++;
            }
        }
    }

    private void HotPass(Stopwatch watch, long now) {
        var n = 0;
        for (var left = _hot.Items.Count; left > 0 && _hot.Items.Count > 0; left--, n++) {
            if ((n & 7) == 7 && watch.Elapsed.TotalMilliseconds >= HotMs) break;
            if (_hot.Cursor >= _hot.Items.Count) Wrap(now);
            if (_hot.Items[_hot.Cursor] is Gate g) {
                if (g.Gone) _hot.RemoveAtCursor();
                else if (g.Go == null || g.Go.activeSelf) {
                    _hot.RemoveAtCursor();
                    Open(g, now);
                } else if ((_passes & 15) == 0 && Pooled(g.Go)) {
                    _hot.RemoveAtCursor();
                    g.Parked = true;
                    g.Looked = now;
                    _parked.Items.Add(g);
                } else {
                    g.Looked = now;
                    _hot.Cursor++;
                }

                continue;
            }

            var w = (Watched) _hot.Items[_hot.Cursor];
            if (w.R == null) {
                if (w.Open != null) End(w, now);
                _hot.RemoveAtCursor();
                continue;
            }

            var place = Look(w, now);
            if (place == Place.Hot) _hot.Cursor++;
            else {
                _hot.RemoveAtCursor();
                Put(w, place);
            }
        }

        if (_hot.Cursor >= _hot.Items.Count) Wrap(now);
    }

    /// <summary>A look at everything that can start is complete.</summary>
    private void Wrap(long now) {
        _hot.Cursor = 0;
        var age = now - _passStart;
        if (age <= 0) return;
        _passes++;
        _ageSum += age;
        _ageMax = Math.Max(_ageMax, age);
        _cycleFramesMax = Math.Max(_cycleFramesMax, Time.frameCount - _cycleStart);
        if (age > SlowPassMs) Add(new VisualEvent { kind = "slow", scene = _watching!.scene, t0 = _passStart, t1 = now, late = age });
        _passStart = now;
        _cycleStart = Time.frameCount;
    }

    private int RootCount() {
        var n = _plugin.gameObject.scene.rootCount; // where kept objects live
        for (var i = 0; i < SceneManager.sceneCount; i++) n += SceneManager.GetSceneAt(i).rootCount;
        return n;
    }

    private void NewRoots(long now) {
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
