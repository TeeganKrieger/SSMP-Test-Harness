using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using HarmonyLib;
using HutongGames.PlayMaker;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using TeamCherry.NestedFadeGroup;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.SceneManagement;

namespace SSMPTestHarness.Game;

/// <summary>
/// room/state: one read-only snapshot of every object of the loaded scenes and of the room settings, for `harness room-diff` (format: <see cref="RoomSnapshot"/>).
/// The walk is spread over frames within a time budget, so it is not one instant.
/// </summary>
internal sealed class RoomCommands {
    private const int DefaultMaxObjects = 80000;
    private readonly HarnessPlugin _plugin;
    private readonly List<Component> _components = new();
    /// <summary>Last snapshot every audio mixer was told to go to (the game has no way to ask a mixer for it).</summary>
    internal static readonly Dictionary<string, string> Snapshots = new();

    public RoomCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        try {
            new Harmony(HarnessPlugin.Id + ".room").Patch(AccessTools.Method(typeof(AudioMixerSnapshot), nameof(AudioMixerSnapshot.TransitionTo)),
                postfix: new HarmonyMethod(typeof(RoomCommands), nameof(SnapshotApplied)));
        } catch (Exception e) {
            _plugin.Log.LogWarning($"room/state: audio snapshots are not recorded: {e.Message}");
        }

        d.Register("room/state",
            "Read-only snapshot of every object of the loaded scenes (active or not), of the pooled objects in use in DontDestroyOnLoad (pool=true) and of the room settings, for `harness room-diff`. Args: budgetMs=4 (per frame), " +
            "maxObjects=80000. Returns scene, objects, frames, ms, maxSliceMs, capped, data (base64 of gzip JSON lines: objects, then the header).",
            Read);
    }

    private static void SnapshotApplied(AudioMixerSnapshot __instance) {
        try {
            if (__instance != null && __instance.audioMixer != null) Snapshots[__instance.audioMixer.name] = __instance.name;
        } catch (Exception) {
            // never into the game
        }
    }

    private IEnumerator Read(CommandRequest req) {
        var budget = Mathf.Clamp(req.Float("budgetMs") ?? 4f, 1f, 50f);
        var max = Mathf.Clamp(req.Int("maxObjects") ?? DefaultMaxObjects, 100, 500000);
        var watch = Stopwatch.StartNew();
        var head = new RoomSnapshot { t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), scene = GameCommands.CurrentScene() };
        var gm = GameManager.UnsafeInstance;
        head.gameState = gm != null ? gm.GameState.ToString() : "";
        var hero = HeroController.UnsafeInstance;
        if (hero != null) {
            head.heroX = R(hero.transform.position.x);
            head.heroY = R(hero.transform.position.y);
        }

        var entities = new Dictionary<GameObject, (ushort id, string role, string type)>();
        if (_plugin.Ssmp.Present) {
            try {
                head.sceneHost = _plugin.Ssmp.IsConnected() ? _plugin.Ssmp.IsSceneHost() : null;
                entities = _plugin.Ssmp.EntityMap();
            } catch (HarnessException) {
                // SSMP not initialised
            }
        }

        Settings(head);

        // depth first, children pushed in reverse so that siblings come out in their order
        var stack = new Stack<(Transform t, int parent, bool pooled)>();
        var roots = new List<Transform>();
        for (var i = 0; i < SceneManager.sceneCount; i++) {
            var scene = SceneManager.GetSceneAt(i);
            if (!scene.isLoaded) continue;
            head.scenes.Add(scene.name);
            foreach (var go in scene.GetRootGameObjects()) roots.Add(go.transform);
        }

        var sceneRoots = roots.Count;
        try {
            roots.AddRange(PooledObjects.InUse());
        } catch (Exception e) {
            head.errors++;
            _plugin.Log.LogWarning($"room/state: pooled objects not read: {e.Message}");
        }

        for (var i = roots.Count - 1; i >= 0; i--) stack.Push((roots[i], -1, i >= sceneRoots));

        var buffer = new MemoryStream();
        var json = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
        var count = 0;
        using (var writer = new StreamWriter(new GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, true), new UTF8Encoding(false))) {
            while (stack.Count > 0 && !req.Cancelled) {
                var (t, parent, pooled) = stack.Pop();
                // destroyed since it was listed; SSMP's remote players are not part of the room
                if (t == null || (parent < 0 && t.name.StartsWith("Player Container", StringComparison.Ordinal))) continue;
                if (count >= max) {
                    head.capped = true;
                    break;
                }

                try {
                    var described = Describe(t, parent, entities);
                    if (pooled) described.pool = true;
                    writer.WriteLine(JsonConvert.SerializeObject(described, json));
                    for (var i = t.childCount - 1; i >= 0; i--) stack.Push((t.GetChild(i), count, pooled));
                    count++;
                } catch (Exception e) {
                    if (head.errors++ == 0) _plugin.Log.LogWarning($"room/state: {e}");
                }

                if (watch.Elapsed.TotalMilliseconds >= budget) {
                    Slice(head, watch);
                    yield return null;
                    watch.Restart();
                }
            }

            Slice(head, watch);
            head.ms = Math.Round(head.ms, 1);
            writer.WriteLine(JsonConvert.SerializeObject(head, json));
        }

        req.Result = new JObject {
            ["scene"] = head.scene, ["objects"] = count, ["frames"] = head.frames, ["ms"] = head.ms, ["maxSliceMs"] = head.maxSliceMs, ["capped"] = head.capped,
            ["errors"] = head.errors, ["data"] = Convert.ToBase64String(buffer.ToArray())
        };
    }

    private static void Slice(RoomSnapshot head, Stopwatch watch) {
        var ms = watch.Elapsed.TotalMilliseconds;
        head.frames++;
        head.ms += ms;
        head.maxSliceMs = Math.Max(head.maxSliceMs, Math.Round(ms, 2));
    }

    private static double R(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 0 : Math.Round(v, 3);
    private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string B(bool v) => v ? "true" : "false";
    private static string Cut(string? s) => s == null ? "" : s.Length <= 120 ? s : s.Substring(0, 120);

    private RoomObject Describe(Transform t, int parent, Dictionary<GameObject, (ushort id, string role, string type)> entities) {
        var go = t.gameObject;
        var p = t.position;
        var lp = t.localPosition;
        var ls = t.localScale;
        var ws = t.lossyScale;
        var o = new RoomObject {
            id = go.GetInstanceID(), p = parent, n = t.name, self = go.activeSelf, hier = go.activeInHierarchy,
            x = R(p.x), y = R(p.y), z = R(p.z), lx = R(lp.x), ly = R(lp.y), lz = R(lp.z), sx = R(ls.x), sy = R(ls.y), wx = R(ws.x), wy = R(ws.y)
        };
        if (entities.TryGetValue(go, out var e)) {
            o.e = e.id;
            o.role = e.role;
            o.type = e.type;
        }

        _components.Clear();
        go.GetComponents(_components);
        var c = new Dictionary<string, string>();
        var colliders = 0;
        var sources = 0;
        foreach (var component in _components) {
            if (component == null || component is Transform) continue; // null: a missing script
            try {
                switch (component) {
                    case Renderer r: Render(c, r); break;
                    case NestedFadeGroupBase fade: c[c.ContainsKey("fade.alpha") ? "fade2.alpha" : "fade.alpha"] = F(fade.AlphaSelf); break;
                    case Collider2D col: {
                        var key = "collider" + colliders++ + ":" + col.GetType().Name;
                        c[key + ".enabled"] = B(col.enabled);
                        c[key + ".trigger"] = B(col.isTrigger);
                        break;
                    }
                    case PlayMakerFSM fsm: Fsm(c, fsm); break;
                    case Animator a:
                        c["anim.enabled"] = B(a.enabled);
                        if (a.isActiveAndEnabled && a.runtimeAnimatorController != null && a.layerCount > 0)
                            c["anim.state"] = a.GetCurrentAnimatorStateInfo(0).shortNameHash.ToString(CultureInfo.InvariantCulture);
                        break;
                    case tk2dSpriteAnimator tk:
                        c["anim.clip"] = tk.CurrentClip?.name ?? "";
                        c["anim.playing"] = B(tk.Playing);
                        break;
                    case ParticleSystem ps: c["particles"] = B(ps.isPlaying && ps.emission.enabled); break;
                    case AudioSource au: c["audio" + sources++] = au.isPlaying && au.clip != null ? au.clip.name : "off"; break;
                    case CameraLockArea area:
                        c["camlock.enabled"] = B(area.enabled);
                        c["camlock.limits"] = F(area.cameraXMin) + "," + F(area.cameraXMax) + "," + F(area.cameraYMin) + "," + F(area.cameraYMax);
                        c["camlock.priority"] = area.priority.ToString(CultureInfo.InvariantCulture);
                        break;
                }
            } catch (Exception) {
                c["unreadable:" + component.GetType().Name] = "true";
            }
        }

        if (c.Count > 0) o.c = c;
        return o;
    }

    private static void Render(Dictionary<string, string> c, Renderer r) {
        c["renderer.enabled"] = B(r.enabled);
        if (r is ParticleSystemRenderer) return;
        if (r is SpriteRenderer sr) {
            c["renderer.alpha"] = F(sr.color.a);
            c["renderer.sprite"] = sr.sprite != null ? sr.sprite.name : "";
        } else if (r.TryGetComponent<tk2dBaseSprite>(out var tk)) {
            c["renderer.alpha"] = F(tk.color.a);
            c["renderer.sprite"] = tk.CurrentSprite?.name ?? "";
        } else {
            var m = r.sharedMaterial;
            if (m == null) return;
            c["renderer.sprite"] = m.mainTexture != null ? m.mainTexture.name : m.name;
            if (m.HasProperty("_Color")) c["renderer.alpha"] = F(m.color.a);
        }
    }

    private static void Fsm(Dictionary<string, string> c, PlayMakerFSM f) {
        var key = "fsm:" + f.FsmName;
        for (var n = 2; c.ContainsKey(key + ".enabled"); n++) key = "fsm:" + f.FsmName + "#" + n;
        c[key + ".enabled"] = B(f.enabled);
        c[key + ".state"] = f.ActiveStateName ?? "";
        var v = f.FsmVariables;
        foreach (FsmBool x in v.BoolVariables) c[key + ".var:" + x.Name] = B(x.Value);
        foreach (FsmInt x in v.IntVariables) c[key + ".var:" + x.Name] = x.Value.ToString(CultureInfo.InvariantCulture);
        foreach (FsmFloat x in v.FloatVariables) c[key + ".var:" + x.Name] = F(x.Value);
        foreach (FsmString x in v.StringVariables) c[key + ".var:" + x.Name] = Cut(x.Value);
    }

    /// <summary>What a room sets up that is not one of its objects. What cannot be read is left out.</summary>
    private static void Settings(RoomSnapshot head) {
        var s = head.settings;
        void Try(string key, Func<string?> read) {
            try {
                if (read() is { } v) s[key] = v;
            } catch (Exception) {
                // not there in this state of the game
            }
        }

        static string Rgb(Color c) => F(c.r) + "," + F(c.g) + "," + F(c.b) + "," + F(c.a);
        var cams = GameCameras.SilentInstance;
        var hero = HeroController.UnsafeInstance;
        var gm = GameManager.UnsafeInstance;
        Try("darkness.level", () => DarknessRegion.GetDarknessLevel().ToString(CultureInfo.InvariantCulture));
        Try("darkness.sceneDefault", () => gm!.sm.GetDarknessLevel().ToString(CultureInfo.InvariantCulture));
        Try("hero.vignette.state", () => hero!.vignetteFSM.ActiveStateName);
        Try("hero.light.color", () => Rgb(hero!.heroLight.BaseColor));
        Try("hero.light.alpha", () => F(hero!.heroLight.Alpha));
        Try("ambient.color", () => Rgb(RenderSettings.ambientLight));
        Try("ambient.intensity", () => F(RenderSettings.ambientIntensity));
        Try("scene.saturation", () => F(cams!.colorCorrectionCurves.saturation));
        Try("scene.colorFactor", () => F(cams!.sceneColorManager.Factor));
        Try("scene.saturationA", () => F(cams!.sceneColorManager.SaturationA));
        Try("scene.ambientA", () => Rgb(cams!.sceneColorManager.AmbientColorA));
        Try("blur.plane.spacing", () => F(CameraBlurPlane.Spacing));
        Try("blur.plane.vibrancy", () => F(CameraBlurPlane.Vibrancy));
        Try("blur.light", () => {
            var blur = cams!.mainCamera.GetComponent<LightBlur>();
            return blur == null ? null : blur.enabled ? blur.PassGroupCount.ToString(CultureInfo.InvariantCulture) : "off";
        });
        Try("camera.zoom", () => F(cams!.tk2dCam.ZoomFactor));
        Try("screen.fade", () => F(ScreenFaderUtils.GetColour().a));
        Try("time.scale", () => F(Time.timeScale));
        Try("music.cue", () => {
            var audio = ManagerSingleton<AudioManager>.UnsafeInstance;
            if (audio == null) return null;
            return audio.CurrentMusicCue != null ? audio.CurrentMusicCue.name : "none";
        });
        Try("hero.control", () => B(hero!.acceptingInput && !hero.controlReqlinquished));
        Try("hud.visible", () => B(cams!.IsHudVisible));
        Try("camera.mode", () => cams!.cameraController.mode.ToString());
        Try("camera.lockArea", () => cams!.cameraController.CurrentLockArea is { } area && area != null ? area.name : "none");
        Try("camera.limits", () => {
            var c = cams!.cameraController;
            return F(c.xLockMin) + "," + F(c.xLockMax) + "," + F(c.yLockMin) + "," + F(c.yLockMax);
        });
        foreach (var kv in Snapshots) s["music.snapshot." + kv.Key] = kv.Value;
    }
}
