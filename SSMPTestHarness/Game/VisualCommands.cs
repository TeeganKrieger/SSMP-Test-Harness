using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// visual/record, visual/read, visual/view: keeps samples of what this game draws for `harness visual-check` (format: <see cref="VisualSample"/>). Read-only for the game.
/// </summary>
internal sealed class VisualCommands {
    private const int ImgW = 320, ImgH = 180, MaxItems = 1500, UiLayer = 5, EventsPerRead = 200;
    private const float ViewMargin = 2f, SliceMs = 3f, LimitMs = 4f, StartSeconds = 3f, LongFrameMs = 60f;
    private const int ReadChars = 250_000;

    private sealed class Entry {
        public VisualSample Sample = new();
        public byte[]? Rgb;
        public bool Pending;
        public float Made;
    }

    private readonly HarnessPlugin _plugin;
    private readonly System.Random _random = new();
    private readonly Queue<Entry> _ring = new();
    private readonly Dictionary<int, (Transform? parent, string key)> _keys = new();
    private readonly Dictionary<int, (Transform? parent, string role)> _roles = new();
    // caches and buffers so that a sample allocates and looks up little: a garbage collection in the middle of one shows as a slow sample
    private readonly Dictionary<int, bool> _matters = new(), _remote = new();
    private readonly Dictionary<int, string> _names = new();
    private readonly List<(float dist, VisualItem item)> _found = new();
    private readonly Stack<byte[]> _pool = new();
    private readonly MemoryStream _packed = new(), _raw = new();
    private readonly JArray _longFrames = new();
    private readonly System.Text.StringBuilder _work = new();
    private Coroutine? _monitor;
    private double _stepMsMax;
    private int _sampleFramesMax;
    private long _heapStart, _allocated;
    private double _startMsMax, _readbackMsMax, _frameMaxStart, _frameMax;
    private int _slow, _slowWithGc, _gcStart, _gcs, _warmups;
    private float _startedAt;
    private Coroutine? _loop;
    private VisualGrabber? _grabber;
    private RenderTexture? _half, _small;
    private string _keyScene = "", _warmScene = "";
    private long _seq;
    private int _capacity = 120, _startFrame, _frames, _samples, _errors;
    private double _totalMs, _maxMs;
    private string? _lastError;
    private readonly ActivationLog _log;
    private bool _logged;
    private Dictionary<GameObject, (ushort id, string role, string type)> _entities = new();

    public VisualCommands(HarnessPlugin plugin) {
        _plugin = plugin;
        _log = new ActivationLog(plugin, t => Key(t, _entities), Role, RemotePlayer, Guard);
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("visual/record",
            "Record what this game draws, for `harness visual-check`. Args: action=start|stop|status, hz=2, seconds=60 (ring buffer), image=true (320x180, without HUD " +
            "and overlay), list=true (visible renderers), log=true (activation log of short effects and attack objects, needs list), maxMinutes=30 (stops " +
            "by itself). status reports the main thread cost per sample and per frame, the activation log's own (activationMs*), and now (unix ms).",
            Record);
        d.Register("visual/read",
            "Samples recorded after since. Args: since=0, limit=4, eventsSince=0. Returns samples, lastSeq (pass as since), latestSeq, more, lost (dropped " +
            "from the ring before being read), events (activation log) and eventsNext (pass as eventsSince).",
            Read);
        d.Register("visual/view",
            "EXPERIMENTAL, refused unless experimental=true: one extra off-screen render from another camera position. Args: x, y, zoom? (zoom factor as in a sample). " +
            "No post effects, and the blurred background is still the real camera's. Returns img (as in a sample).",
            View);
    }

    private JToken Record(CommandRequest req) {
        var action = req.Str("action") ?? "status";
        if (action == "start") {
            var hz = Mathf.Clamp(req.Float("hz") ?? 2f, 0.2f, 10f);
            var seconds = Mathf.Clamp(req.Float("seconds") ?? 60f, 5f, 600f);
            var image = req.Bool("image") ?? true;
            var list = req.Bool("list") ?? true;
            StopLoop();
            _ring.Clear();
            _capacity = Mathf.CeilToInt(hz * seconds);
            _samples = _errors = 0;
            _totalMs = _maxMs = 0;
            _startMsMax = _readbackMsMax = _frameMaxStart = _frameMax = 0;
            _slow = _slowWithGc = _warmups = 0;
            _gcStart = GC.CollectionCount(0);
            _startedAt = Time.realtimeSinceStartup;
            _keyScene = _warmScene = "";
            _lastError = null;
            _startFrame = Time.frameCount;
            _stepMsMax = 0;
            _sampleFramesMax = 0;
            _allocated = 0;
            _longFrames.Clear();
            _work.Clear();
            // the game collects garbage only when the heap is large or a room loads, and then for long: better now than in the middle
            Step("forced-gc", () => GCManager.ForceCollect());
            _gcStart = GC.CollectionCount(0);
            _heapStart = GC.GetTotalMemory(false);
            _monitor = _plugin.StartCoroutine(Monitor());
            _log.Reset();
            _logged = list && (req.Bool("log") ?? true);
            if (_logged) _log.Start();
            _loop = _plugin.StartCoroutine(Loop(1f / hz, image, list, Mathf.Clamp(req.Float("maxMinutes") ?? 30f, 1f, 240f) * 60f));
        } else if (action == "stop") StopLoop();
        else if (action != "status") throw new HarnessException("bad_args", "action must be start, stop or status");

        var frames = _loop != null ? Time.frameCount - _startFrame : _frames;
        var res = new JObject {
            ["recording"] = _loop != null, ["buffered"] = _ring.Count, ["latestSeq"] = _seq, ["samples"] = _samples, ["errors"] = _errors, ["lastError"] = _lastError,
            ["sampleMsMean"] = _samples > 0 ? Math.Round(_totalMs / _samples, 2) : 0, ["sampleMsMax"] = Math.Round(_maxMs, 2),
            ["frameMsMean"] = frames > 0 ? Math.Round(_totalMs / frames, 3) : 0, ["asyncReadback"] = SystemInfo.supportsAsyncGPUReadback,
            // start-up work (caches, textures; also after a room change) is not part of sampleMs
            ["startMsMax"] = Math.Round(_startMsMax, 2), ["warmups"] = _warmups, ["samplesOver4ms"] = _slow, ["samplesOver4msWithGc"] = _slowWithGc,
            ["gcs"] = _loop != null ? GC.CollectionCount(0) - _gcStart : _gcs, ["readbackMsMax"] = Math.Round(_readbackMsMax, 2),
            // whole frames of the game, whatever made them long: in the first 3 s of the recording and after
            ["gameFrameMsMaxStart"] = Math.Round(_frameMaxStart, 1), ["gameFrameMsMax"] = Math.Round(_frameMax, 1),
            // a sample is taken over several frames: its longest step (samplesOver4ms counts samples with one), and the most frames one took
            ["sampleStepMsMax"] = Math.Round(_stepMsMax, 2), ["sampleFramesMax"] = _sampleFramesMax,
            // every long frame with what the recorder did in it; gc = collections in it or just before. Heap and what the recording itself added to it, MB
            ["longFrames"] = _longFrames.DeepClone(), ["heapMbStart"] = _heapStart >> 20, ["heapMb"] = GC.GetTotalMemory(false) >> 20,
            ["recorderAllocMb"] = _allocated >> 20,
            ["activation"] = _logged, ["now"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        // the activation log, not part of the numbers above
        if (_logged) _log.Report(res);
        return res;
    }

    private void StopLoop() {
        _log.Stop();
        if (_monitor != null) _plugin.StopCoroutine(_monitor);
        _monitor = null;
        if (_loop == null) return;
        _plugin.StopCoroutine(_loop);
        _loop = null;
        _frames = Time.frameCount - _startFrame;
        _gcs = GC.CollectionCount(0) - _gcStart;
        if (_grabber != null) _grabber.enabled = false;
    }

    private IEnumerator Loop(float interval, bool image, bool list, float maxSeconds) {
        var next = Time.realtimeSinceStartup;
        var end = next + maxSeconds;
        var endOfFrame = new WaitForEndOfFrame();
        var moving = false;
        while (Time.realtimeSinceStartup < end) {
            var gm = GameManager.UnsafeInstance;
            var transition = gm != null && gm.IsInSceneTransition;
            // a new room, or a room that has just finished loading: fill the caches over several frames before the next sample
            if (list && (GameCommands.CurrentScene() != _warmScene || (moving && !transition))) {
                var warm = WarmUp(image);
                while (warm.MoveNext()) yield return warm.Current;
            }

            moving = transition;
            if (Time.realtimeSinceStartup < next) {
                yield return null;
                continue;
            }

            // uneven on purpose: an animation whose loop matches a fixed interval would always be caught at one frame
            var step = interval * (0.85f + 0.3f * (float) _random.NextDouble());
            next = Mathf.Max(next + step, Time.realtimeSinceStartup + step / 2);
            var armed = false;
            var arm = Stopwatch.StartNew();
            if (image) Guard(() => armed = Arm());
            var armMs = arm.Elapsed.TotalMilliseconds;
            yield return endOfFrame; // after rendering: the picture and the first part of the list are of the same frame
            var take = Take(list, armed, armMs);
            while (take.MoveNext()) yield return take.Current;
            yield return null;
        }

        _frames = Time.frameCount - _startFrame;
        _loop = null;
        _log.Stop();
        if (_monitor != null) _plugin.StopCoroutine(_monitor);
        _monitor = null;
    }

    /// <summary>Times every frame and notes the long ones with what the recorder did in them.</summary>
    private IEnumerator Monitor() {
        var gcs = GC.CollectionCount(0);
        var before = 0;
        while (true) {
            yield return null;
            // the frame that just ended; the first one after "start" began before the recording
            var ms = Time.unscaledDeltaTime * 1000.0;
            if (Time.realtimeSinceStartup - _startedAt < StartSeconds) _frameMaxStart = Math.Max(_frameMaxStart, ms);
            else _frameMax = Math.Max(_frameMax, ms);
            var collected = GC.CollectionCount(0) - gcs;
            gcs += collected;
            if (ms >= LongFrameMs && _longFrames.Count < 20)
                _longFrames.Add(new JObject {
                    ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["afterSec"] = Math.Round(Time.realtimeSinceStartup - _startedAt, 1),
                    ["ms"] = Math.Round(ms), ["gc"] = collected + before, ["recorder"] = _work.ToString().Trim(), ["logMs"] = Math.Round(_log.LastMs, 2)
                });
            // a collection late in a frame is counted one turn before that frame's length shows
            before = collected;
            _work.Clear();
        }
    }

    /// <summary>One step of the recorder on the main thread: its time and what it added to the heap.</summary>
    private double Step(string what, Action a) {
        var heap = GC.GetTotalMemory(false);
        var watch = Stopwatch.StartNew();
        Guard(a);
        var ms = watch.Elapsed.TotalMilliseconds;
        _allocated += Math.Max(0, GC.GetTotalMemory(false) - heap);
        _work.Append(what).Append(' ').Append(Math.Round(ms, 1)).Append("ms ");
        return ms;
    }

    private void Started(Stopwatch watch) {
        _startMsMax = Math.Max(_startMsMax, watch.Elapsed.TotalMilliseconds);
        _work.Append("start-up ").Append(Math.Round(watch.Elapsed.TotalMilliseconds, 1)).Append("ms ");
    }

    /// <summary>
    /// Everything that costs much only the first time, one step per frame: textures and the grabber, one picture, the settings, then the names and
    /// levels of what is drawn, in slices. Records nothing.
    /// </summary>
    private IEnumerator WarmUp(bool image) {
        _warmups++;
        var watch = Stopwatch.StartNew();
        Rekey(_warmScene = GameCommands.CurrentScene());
        if (image) {
            var armed = false;
            Guard(() => armed = Arm());
            Started(watch);
            yield return new WaitForEndOfFrame();
            watch.Restart();
            Guard(() => {
                if (armed && _grabber != null && _grabber.Done) Readback(new Entry());
                if (_grabber != null) _grabber.enabled = false;
            });
            Started(watch);
            yield return null;
        }

        watch.Restart();
        Guard(() => {
            var cams = GameCameras.SilentInstance;
            var hero = HeroController.UnsafeInstance;
            ReadSettings(new VisualSample(), cams, cams != null ? cams.mainCamera : null, hero);
        });
        Started(watch);
        yield return null;

        watch.Restart();
        Renderer[] renderers = Array.Empty<Renderer>();
        var entities = new Dictionary<GameObject, (ushort id, string role, string type)>();
        Guard(() => {
            renderers = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            if (_plugin.Ssmp.Present) entities = _plugin.Ssmp.EntityMap();
            _entities = entities;
        });
        foreach (var r in renderers) {
            if (watch.Elapsed.TotalMilliseconds >= SliceMs) {
                Started(watch);
                yield return null;
                watch.Restart();
            }

            // destroyed while the warm-up was under way
            if (r == null || !r.enabled || r.gameObject.layer == UiLayer) continue;
            Guard(() => {
                var t = r.transform;
                if (RemotePlayer(t)) return;
                var key = Key(t, entities);
                if (!key.StartsWith("entity:", StringComparison.Ordinal)) Role(t);
                if (r is not ParticleSystemRenderer) Describe(new VisualItem(), r, t);
            });
        }

        Started(watch);
        if (!_log.Running) yield break;
        yield return null;
        var attach = _log.Attach(_warmScene);
        while (attach.MoveNext()) {
            _work.Append("log-attach ");
            yield return attach.Current;
        }
    }

    private void Rekey(string scene) {
        if (scene == _keyScene) return;
        _keys.Clear();
        _roles.Clear();
        _matters.Clear();
        _remote.Clear();
        _names.Clear();
        _keyScene = scene;
    }

    /// <summary>SSMP's remote players with their name tags and effects.</summary>
    private bool RemotePlayer(Transform t) {
        var root = t.root;
        var id = root.GetInstanceID();
        // the name allocates, once per root
        if (!_remote.TryGetValue(id, out var remote)) _remote[id] = remote = root.name.StartsWith("Player Container", StringComparison.Ordinal);
        return remote;
    }

    private string Name(Object o) {
        var id = o.GetInstanceID();
        if (!_names.TryGetValue(id, out var name)) _names[id] = name = o.name;
        return name;
    }

    private void Guard(Action a) {
        try {
            a();
        } catch (Exception e) {
            _errors++;
            if (_lastError == null) _plugin.Log.LogWarning($"visual record: {e}");
            _lastError = $"{e.GetType().Name}: {e.Message}";
        }
    }

    /// <summary>Lets the main camera copy this frame's picture (before HUD camera and overlay draw).</summary>
    private bool Arm() {
        var cam = GameCameras.SilentInstance?.mainCamera;
        if (cam == null || !cam.isActiveAndEnabled) return false;
        if (_grabber == null || _grabber.gameObject != cam.gameObject) {
            if (_grabber != null) Object.Destroy(_grabber);
            _grabber = cam.gameObject.AddComponent<VisualGrabber>(); // added last, so it runs after the game's image effects
        }

        if (_half == null) _half = new RenderTexture(ImgW * 2, ImgH * 2, 0, RenderTextureFormat.ARGB32);
        if (_small == null) _small = new RenderTexture(ImgW, ImgH, 0, RenderTextureFormat.ARGB32);
        _grabber.Half = _half;
        _grabber.Small = _small;
        _grabber.Done = false;
        _grabber.enabled = true;
        return true;
    }

    /// <summary>
    /// One sample over as many frames as it needs, no step much over SliceMs: the camera, the heroes and the picture first, then what is drawn (each
    /// object stamped with how much later it was read), then the room settings.
    /// </summary>
    private IEnumerator Take(bool list, bool armed, double armMs) {
        var endOfFrame = new WaitForEndOfFrame();
        var gc = GC.CollectionCount(0);
        var s = new VisualSample();
        var entry = new Entry { Sample = s };
        Camera? cam = null;
        GameCameras? cams = null;
        HeroController? hero = null;
        var total = armMs;
        var worst = armMs;
        var frames = 1;
        void Count(double ms) {
            total += ms;
            worst = Math.Max(worst, ms);
        }

        Count(Step("sample", () => {
            var gm = GameManager.UnsafeInstance;
            cams = GameCameras.SilentInstance;
            cam = cams != null ? cams.mainCamera : null;
            hero = HeroController.UnsafeInstance;
            s.seq = _seq + 1;
            s.t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            s.scene = GameCommands.CurrentScene();
            s.gameState = gm != null ? gm.GameState.ToString() : "";
            s.transition = gm != null && gm.IsInSceneTransition;
            s.heroControl = hero != null && hero.acceptingInput && !hero.controlReqlinquished;
            s.held = hero != null ? Held(hero) : null;
            s.fade = gm != null ? Math.Round(ScreenFaderUtils.GetColour().a, 3) : 0;
            if (cam != null) {
                var p = cam.transform.position;
                s.camX = R(p.x); s.camY = R(p.y); s.camZ = R(p.z);
                s.fov = R(cam.fieldOfView); s.aspect = Math.Round(cam.aspect, 4);
                if (cams!.tk2dCam != null) s.zoom = R(cams.tk2dCam.ZoomFactor);
            }

            if (hero != null) s.heroes.Add(new VisualHero { name = "local", x = R(hero.transform.position.x), y = R(hero.transform.position.y) });
            AddRemoteHeroes(s);
            if (armed && _grabber != null && _grabber.Done) Readback(entry);
        }));
        if (_grabber != null) _grabber.enabled = false;

        if (list && cam != null) {
            var renderers = Array.Empty<Renderer>();
            var entities = _entities;
            yield return endOfFrame;
            frames++;
            Count(Step("find", () => {
                Rekey(s.scene);
                if (_plugin.Ssmp.Present) entities = _entities = _plugin.Ssmp.EntityMap();
                renderers = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            }));
            _found.Clear();
            var mine = hero != null ? hero.transform : null;
            var at = 0;
            while (at < renderers.Length) {
                yield return endOfFrame;
                frames++;
                // the room has changed under it: the rest would be another room's
                if (GameCommands.CurrentScene() != s.scene) yield break;
                Count(Step("list", () => {
                    var watch = Stopwatch.StartNew();
                    var dt = (int) (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - s.t);
                    while (at < renderers.Length && watch.Elapsed.TotalMilliseconds < SliceMs) Item(s, renderers[at++], mine, entities, dt);
                }));
            }
        }

        yield return endOfFrame;
        frames++;
        Count(Step("settings", () => {
            var found = _found;
            if (list && cam != null) {
                if (found.Count > MaxItems) {
                    found.Sort((a, b) => a.dist.CompareTo(b.dist));
                    s.capped = true;
                    s.dropped = found.Count - MaxItems;
                    found.RemoveRange(MaxItems, s.dropped);
                }

                foreach (var f in found) s.items.Add(f.item);
            }

            ReadSettings(s, cams, cam, hero);
        }));

        entry.Made = Time.realtimeSinceStartup;
        s.costMs = Math.Round(total, 2);
        _seq++;
        _samples++;
        _totalMs += s.costMs;
        _maxMs = Math.Max(_maxMs, s.costMs);
        _stepMsMax = Math.Max(_stepMsMax, worst);
        _sampleFramesMax = Math.Max(_sampleFramesMax, frames);
        if (worst > LimitMs) {
            _slow++;
            if (GC.CollectionCount(0) != gc) _slowWithGc++;
        }

        _ring.Enqueue(entry);
        while (_ring.Count > _capacity) Recycle(_ring.Dequeue());
    }

    /// <summary>
    /// A cutscene, dialogue or death. Not merely "control relinquished": swimming does that too, and a bench; both are ordinary play with the usual view.
    /// Talking while swimming or a sequence that starts there shows as something to interact with being busy.
    /// </summary>
    private static bool Held(HeroController hero) {
        if (hero.cState.dead || hero.cState.hazardRespawning) return true;
        if (!hero.controlReqlinquished || PlayerData.instance.atBench) return false;
        return !hero.cState.swimming || InteractManager.BlockingInteractable != null;
    }

    private static double R(float v) => Math.Round(v, 3);

    private void AddRemoteHeroes(VisualSample s) {
        if (!_plugin.Ssmp.Present) return;
        try {
            foreach (var p in _plugin.Ssmp.Players()) {
                if (p["position"] is { } pos && (bool?) p["active"] != false)
                    s.heroes.Add(new VisualHero { name = (string?) p["username"] ?? "remote", x = (double) pos["x"]!, y = (double) pos["y"]! });
            }
        } catch (HarnessException) {
            // SSMP not initialised
        }
    }

    /// <summary>
    /// What the object list cannot see. Read only; each value on its own, so that one missing thing does not lose the others. Left out as the player's
    /// own: status vignettes (health, frost, maggots...), brightness / contrast, blur quality.
    /// </summary>
    private void ReadSettings(VisualSample s, GameCameras? cams, Camera? cam, HeroController? hero) {
        var d = new Dictionary<string, string>();
        void Put(string name, Func<object?> value) {
            try {
                if (value() is { } v) d[name] = v is IFormattable f ? f.ToString(v is int or Enum ? null : "0.###", CultureInfo.InvariantCulture) : v.ToString()!;
            } catch (Exception) {
                // not there in this state of the game
            }
        }

        void Colour(string name, Func<Color> colour) {
            Put(name + ".r", () => colour().r);
            Put(name + ".g", () => colour().g);
            Put(name + ".b", () => colour().b);
        }

        Put("fade", () => s.fade);
        Put("darknessLevel", () => hero != null ? DarknessRegion.GetDarknessLevel() : null);
        Put("vignette.enabled", () => hero!.vignette.enabled);
        Put("vignette.alpha", () => hero!.vignette.color.a);
        Put("vignette.scale", () => hero!.vignette.transform.localScale.x);
        Colour("heroLight", () => hero!.heroLight.BaseColor);
        Colour("ambientLight", () => RenderSettings.ambientLight);
        Put("ambientIntensity", () => RenderSettings.ambientIntensity);
        var sm = GameManager.UnsafeInstance != null ? GameManager.UnsafeInstance.sm : null;
        if (sm != null) {
            Put("scene.darknessLevel", () => sm.darknessLevel);
            Put("scene.saturation", () => sm.saturation);
            Put("scene.defaultIntensity", () => sm.defaultIntensity);
            Colour("scene.defaultColor", () => sm.defaultColor);
        }

        if (cams != null) {
            Put("colour.saturation", () => cams.colorCorrectionCurves.saturation);
            foreach (var at in new[] { 0.25f, 0.5f, 0.75f }) {
                var label = at.ToString("0.##", CultureInfo.InvariantCulture);
                Put("colour.red@" + label, () => cams.colorCorrectionCurves.redChannel.Evaluate(at));
                Put("colour.green@" + label, () => cams.colorCorrectionCurves.greenChannel.Evaluate(at));
                Put("colour.blue@" + label, () => cams.colorCorrectionCurves.blueChannel.Evaluate(at));
            }
        }

        Put("blur.planeZ", () => BlurPlane.ClosestBlurPlane != null ? BlurPlane.ClosestBlurPlane.PlaneZ : "none");
        Put("blur.spacing", () => CameraBlurPlane.Spacing);
        Put("blur.vibrancy", () => CameraBlurPlane.Vibrancy);
        Put("blur.maskLerp", () => CameraBlurPlane.MaskLerp);
        Put("blur.maskScale", () => CameraBlurPlane.MaskScale);
        if (cam != null) {
            Put("camera.effects", () => string.Join(",", cam.GetComponents<MonoBehaviour>()
                .Where(c => c != null && c.enabled && c is not VisualGrabber and not BrightnessEffect)
                .Select(c => c.GetType().Name).OrderBy(n => n, StringComparer.Ordinal)));
            // things drawn in front of the camera itself (masks, screen effects)
            Put("camera.overlays", () => string.Join(",", cam.GetComponentsInChildren<Renderer>(false)
                .Where(r => r.enabled && r.isVisible && r.GetComponentInParent<StatusVignette>() == null)
                .Select(r => VisualKey.Normalize(r.name)).OrderBy(n => n, StringComparer.Ordinal)));
        }

        s.settings = d;
    }

    private void Item(VisualSample s, Renderer r, Transform? hero, Dictionary<GameObject, (ushort id, string role, string type)> entities, int dt) {
        // destroyed since the list was taken
        if (r == null || !r.enabled) return;
        var particles = r is ParticleSystemRenderer;
        // isVisible: drawn by some camera. A particle system without particles is not, so those are tested by place only
        if (!particles && !r.isVisible) return;
        var go = r.gameObject;
        if (go.layer == UiLayer) return;
        var t = r.transform;
        var pos = t.position;
        var bounds = r.bounds;
        var centre = particles ? pos : bounds.center;
        var ext = particles ? Vector3.zero : bounds.extents;
        if (!VisualView.Contains(s, centre.x, centre.y, pos.z, ViewMargin, ext.x, ext.y)) return;
        ParticleSystem? system = null;
        if (particles) {
            system = go.GetComponent<ParticleSystem>();
            if (system == null || !system.isPlaying || !system.emission.enabled) return;
        }

        if (hero != null && t.IsChildOf(hero)) return;
        if (RemotePlayer(t)) return;

        var item = new VisualItem {
            key = Key(t, entities), kind = particles ? "p" : "s",
            x = R(pos.x), y = R(pos.y), z = R(pos.z), cx = R(centre.x), cy = R(centre.y), ex = R(ext.x), ey = R(ext.y), dt = dt
        };
        if (!particles) Describe(item, r, t);
        item.role = item.key.StartsWith("entity:", StringComparison.Ordinal) ? "gameplay" : Role(t);
        var dx = centre.x - (float) s.camX;
        var dy = centre.y - (float) s.camY;
        _found.Add((dx * dx + dy * dy, item));
    }

    /// <summary>
    /// "gameplay" (fought, hit by, stood on, used) if the object, an ancestor, or a direct child of the object or of its parent (the other parts of its
    /// prefab) has such a component or a solid terrain collider; else "scenery". Cached per object: a collider switched off later does not change it.
    /// </summary>
    private string Role(Transform t) {
        var id = t.GetInstanceID();
        if (_roles.TryGetValue(id, out var cached) && cached.parent == t.parent) return cached.role;
        var gameplay = false;
        for (var p = t; p != null && !gameplay; p = p.parent) gameplay = MattersCached(p);
        foreach (var from in new[] { t, t.parent }) {
            if (from == null) continue;
            // a container with very many children is a folder, not a prefab
            if (from.childCount > 40) continue;
            for (var i = 0; i < from.childCount && !gameplay; i++) gameplay = MattersCached(from.GetChild(i));
        }

        var role = gameplay ? "gameplay" : "scenery";
        _roles[id] = (t.parent, role);
        return role;
    }

    private bool MattersCached(Transform t) {
        var id = t.GetInstanceID();
        if (!_matters.TryGetValue(id, out var m)) _matters[id] = m = Matters(t);
        return m;
    }

    private static bool Matters(Transform t) {
        if (t.TryGetComponent<HealthManager>(out _) || t.TryGetComponent<DamageHero>(out _) || t.TryGetComponent<TransitionPoint>(out _) ||
            t.TryGetComponent<Lever>(out _) || t.TryGetComponent<Lever_tk2d>(out _) || t.TryGetComponent<BridgeLever>(out _) ||
            t.TryGetComponent<Breakable>(out _) || t.TryGetComponent<BreakableHolder>(out _) || t.TryGetComponent<BreakablePole>(out _)) return true;
        // NPCs are interactable too, but they are scenery
        if (t.TryGetComponent<InteractableBase>(out var use) && use is not NPCControlBase) return true;
        var go = t.gameObject;
        return (go.layer == (int) GlobalEnums.PhysLayers.TERRAIN || go.layer == (int) GlobalEnums.PhysLayers.SOFT_TERRAIN) &&
               t.TryGetComponent<Collider2D>(out var c) && c.enabled && !c.isTrigger;
    }

    private string Key(Transform t, Dictionary<GameObject, (ushort id, string role, string type)> entities) {
        if (entities.Count > 0) {
            for (var p = t; p != null; p = p.parent) {
                if (!entities.TryGetValue(p.gameObject, out var e)) continue;
                var rel = "";
                for (var c = t; c != p; c = c.parent) rel = rel.Length == 0 ? c.name : c.name + "/" + rel;
                return VisualKey.ForEntity(e.id, e.type, rel);
            }
        }

        // names allocate, so the path is cached per object (and its parent: pooled objects move)
        var id = t.GetInstanceID();
        if (_keys.TryGetValue(id, out var cached) && cached.parent == t.parent) return cached.key;
        var path = t.name;
        for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
        var key = VisualKey.Normalize(path);
        _keys[id] = (t.parent, key);
        return key;
    }

    private void Describe(VisualItem item, Renderer r, Transform t) {
        var scale = t.lossyScale;
        item.sx = scale.x;
        item.sy = scale.y;
        if (r is SpriteRenderer sr) {
            item.sprite = sr.sprite != null ? Name(sr.sprite) : null;
            item.a = sr.color.a;
            if (sr.flipX) item.sx = -item.sx;
            if (sr.flipY) item.sy = -item.sy;
        } else if (r.TryGetComponent<tk2dBaseSprite>(out var tk)) {
            var def = tk.CurrentSprite;
            item.sprite = def?.name;
            item.a = tk.color.a;
            item.sx *= tk.scale.x;
            item.sy *= tk.scale.y;
            if (r.TryGetComponent<tk2dSpriteAnimator>(out var anim) && anim.CurrentClip != null) {
                item.clip = anim.CurrentClip.name;
                item.frame = anim.CurrentFrame;
            }
        } else {
            var m = r.sharedMaterial;
            if (m != null) {
                var texture = m.mainTexture;
                item.sprite = texture != null ? Name(texture) : Name(m);
                if (m.HasProperty("_Color")) item.a = m.color.a;
            }
        }

        item.a = Math.Round(item.a, 3);
        item.sx = Math.Round(item.sx, 3);
        item.sy = Math.Round(item.sy, 3);
    }

    private void Readback(Entry entry) {
        entry.Sample.imgW = ImgW;
        entry.Sample.imgH = ImgH;
        if (!SystemInfo.supportsAsyncGPUReadback) {
            entry.Rgb = ReadNow(_small!);
            return;
        }

        entry.Pending = true;
        AsyncGPUReadback.Request(_small, 0, TextureFormat.RGBA32, result => {
            entry.Pending = false;
            if (result.hasError) return;
            var watch = Stopwatch.StartNew();
            NativeArray<byte> data = result.GetData<byte>();
            var rgb = _pool.Count > 0 ? _pool.Pop() : new byte[ImgW * ImgH * 3];
            for (var i = 0; i < ImgW * ImgH; i++) {
                rgb[i * 3] = data[i * 4];
                rgb[i * 3 + 1] = data[i * 4 + 1];
                rgb[i * 3 + 2] = data[i * 4 + 2];
            }

            entry.Rgb = rgb;
            _readbackMsMax = Math.Max(_readbackMsMax, watch.Elapsed.TotalMilliseconds);
        });
    }

    /// <summary>Stalls until the GPU is done; only for visual/view and GPUs without async readback.</summary>
    private static byte[] ReadNow(RenderTexture rt) {
        var prev = RenderTexture.active;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        try {
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            return tex.GetRawTextureData();
        } finally {
            RenderTexture.active = prev;
            Object.Destroy(tex);
        }
    }

    /// <summary>The picture's buffer goes back into use; a sample asked for a second time then comes without its picture.</summary>
    private void Recycle(Entry e) {
        if (e.Rgb != null && e.Rgb.Length == ImgW * ImgH * 3) _pool.Push(e.Rgb);
        e.Rgb = null;
    }

    private IEnumerator Read(CommandRequest req) {
        long since = req.Int("since") ?? 0;
        var limit = Mathf.Clamp(req.Int("limit") ?? 4, 1, 20);
        var samples = new JArray();
        var last = since;
        var eventsSince = Math.Max(0, req.Int("eventsSince") ?? 0);
        var events = _logged ? _log.Read(eventsSince, EventsPerRead) : new List<VisualEvent>();
        var more = events.Count == EventsPerRead;
        long lost = 0;
        var chars = 0;
        foreach (var e in _ring.ToArray()) {
            if (e.Sample.seq <= since) continue;
            if (samples.Count >= limit || chars >= ReadChars) {
                more = true;
                break;
            }

            // keep the order: an image still on its way holds back the samples after it (given up after 2 s)
            if (e.Pending && Time.realtimeSinceStartup - e.Made < 2f) break;
            if (samples.Count == 0) lost = e.Sample.seq - since - 1;
            // packed on another thread: the picture's buffer is this task's until it is done
            var rgb = e.Rgb;
            e.Rgb = null;
            var pack = Task.Run(() => Packed(e.Sample, rgb));
            while (!pack.IsCompleted) yield return null;
            if (rgb != null && rgb.Length == ImgW * ImgH * 3) _pool.Push(rgb);
            var text = pack.Result;
            chars += text.Length;
            _allocated += 2L * text.Length;
            samples.Add(text);
            last = e.Sample.seq;
        }

        var lines = Task.Run(() => JsonConvert.SerializeObject(events));
        while (!lines.IsCompleted) yield return null;
        req.Result = new JObject {
            ["events"] = new JRaw(lines.Result), ["eventsNext"] = eventsSince + events.Count,
            ["samples"] = samples, ["lastSeq"] = last, ["latestSeq"] = _seq, ["more"] = more, ["lost"] = Math.Max(0, lost), ["recording"] = _loop != null
        };
    }

    /// <summary>Runs on a worker thread; one read at a time (the buffers are shared).</summary>
    private string Packed(VisualSample sample, byte[]? rgb) {
        lock (_raw) {
            _raw.SetLength(0);
            using (var w = new BinaryWriter(_raw, System.Text.Encoding.UTF8, true)) VisualPack.Write(w, sample, rgb);
            _packed.SetLength(0);
            using (var z = new DeflateStream(_packed, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(_raw.GetBuffer(), 0, (int) _raw.Length);
            return Convert.ToBase64String(_packed.GetBuffer(), 0, (int) _packed.Length);
        }
    }

    private IEnumerator View(CommandRequest req) {
        if (req.Bool("experimental") != true)
            throw new HarnessException("disabled", "visual/view is experimental and off by default (experimental=true to try it)");
        var x = req.Float("x") ?? throw new HarnessException("bad_args", "x is required");
        var y = req.Float("y") ?? throw new HarnessException("bad_args", "y is required");
        var zoom = req.Float("zoom");
        yield return new WaitForEndOfFrame();
        var cams = GameCameras.SilentInstance;
        var main = cams != null ? cams.mainCamera : null;
        if (main == null) throw new HarnessException("not_available", "no main camera");
        var go = new GameObject("HarnessViewCamera");
        var rt = RenderTexture.GetTemporary(ImgW, ImgH, 24, RenderTextureFormat.ARGB32);
        try {
            var cam = go.AddComponent<Camera>();
            cam.CopyFrom(main);
            cam.enabled = false;
            go.transform.SetPositionAndRotation(new Vector3(x, y, main.transform.position.z), main.transform.rotation);
            if (zoom is > 0f && cams!.tk2dCam != null)
                cam.fieldOfView = 2f * Mathf.Rad2Deg * Mathf.Atan(Mathf.Tan(main.fieldOfView * Mathf.Deg2Rad / 2f) * cams.tk2dCam.ZoomFactor / zoom.Value);
            cam.rect = new Rect(0, 0, 1, 1);
            cam.targetTexture = rt;
            cam.Render();
            cam.targetTexture = null;
            req.Result = new JObject {
                ["img"] = VisualPack.Image(ReadNow(rt)), ["imgW"] = ImgW, ["imgH"] = ImgH, ["camX"] = x, ["camY"] = y, ["fov"] = cam.fieldOfView,
                ["scene"] = GameCommands.CurrentScene()
            };
        } finally {
            RenderTexture.ReleaseTemporary(rt);
            Object.Destroy(go);
        }
    }
}

/// <summary>On the main camera, enabled only for the frames that are sampled: copies the finished picture and passes it on unchanged.</summary>
internal sealed class VisualGrabber : MonoBehaviour {
    public RenderTexture? Half, Small;
    public bool Done;

    private void OnRenderImage(RenderTexture source, RenderTexture destination) {
        if (!Done && Half != null && Small != null) {
            // two steps, so that the small picture averages the pixels instead of picking some
            Graphics.Blit(source, Half);
            Graphics.Blit(Half, Small);
            Done = true;
        }

        Graphics.Blit(source, destination);
    }
}
