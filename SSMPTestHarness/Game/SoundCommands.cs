using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// sound/record and sound/read: a log of what this game plays, for `harness sound-check`. Off until started; nothing is hooked before the first start.
/// Sources are polled every frame (covers Play, playOnAwake, fades and loops); PlayOneShot, which leaves no trace on its source, is hooked.
/// </summary>
internal sealed class SoundCommands {
    private const int MaxEvents = 200_000, ReadMax = 1000;
    private const float Audible = 0.01f, ScanSec = 0.25f;

    private sealed class Source {
        public AudioSource Audio = null!;
        public SoundEvent? Open;
        public AudioClip? Clip;
        public string Path = "", Who = "";
        public Transform? Parent;
        public bool Hooked;
        public int LastSamples;
    }

    private static SoundCommands? _current;
    private static bool _patched;

    private readonly HarnessPlugin _plugin;
    private readonly Dictionary<int, Source> _sources = new();
    private readonly Dictionary<int, string> _tables = new();
    private readonly List<SoundEvent> _events = new();
    private readonly List<int> _gone = new();
    private readonly Dictionary<string, string> _state = new();
    private Coroutine? _loop;
    private AudioListener? _listener;
    private float _nextScan, _nextAt;
    private int _dropped, _frames, _errors;
    private double _totalMs, _maxMs;
    private string? _lastError;
    private (int source, int clip, int frame) _lastShot;

    public SoundCommands(HarnessPlugin plugin) => _plugin = plugin;

    public void Register(CommandDispatcher d) {
        d.RegisterSync("sound/record",
            "Log what this game plays, for `harness sound-check`. Args: action=start|stop|status, maxMinutes=15 (stops by itself). status: events, frame cost, " +
            "now (unix ms).", Record);
        d.RegisterSync("sound/read", "Events of the sound log from index since. Args: since=0, limit=500. Returns events, next, more.", Read);
    }

    private JToken Record(CommandRequest req) {
        var action = req.Str("action") ?? "status";
        if (action == "start") {
            Stop();
            Patch();
            _events.Clear();
            _sources.Clear();
            _state.Clear();
            _dropped = _frames = _errors = 0;
            _totalMs = _maxMs = 0;
            _lastError = null;
            _nextScan = _nextAt = 0;
            _current = this;
            foreach (var p in RoomCommands.Snapshots) Add(new SoundEvent { kind = "snap", t = Now, who = p.Key, clip = p.Value });
            _loop = _plugin.StartCoroutine(Loop(Mathf.Clamp(req.Float("maxMinutes") ?? 15f, 0.1f, 120f) * 60f));
        } else if (action == "stop") Stop();
        else if (action != "status") throw new HarnessException("bad_args", "action must be start, stop or status");

        return new JObject {
            ["recording"] = _loop != null, ["events"] = _events.Count, ["dropped"] = _dropped, ["sources"] = _sources.Count, ["errors"] = _errors,
            ["lastError"] = _lastError, ["frameMsMean"] = _frames > 0 ? Math.Round(_totalMs / _frames, 3) : 0, ["frameMsMax"] = Math.Round(_maxMs, 2),
            ["now"] = Now
        };
    }

    private JToken Read(CommandRequest req) {
        var since = Mathf.Clamp(req.Int("since") ?? 0, 0, _events.Count);
        var n = Math.Min(Mathf.Clamp(req.Int("limit") ?? 500, 1, ReadMax), _events.Count - since);
        return new JObject {
            ["events"] = JArray.FromObject(_events.GetRange(since, n), JsonSerializer.CreateDefault()), ["next"] = since + n,
            ["more"] = since + n < _events.Count, ["recording"] = _loop != null
        };
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Notes in a running log that the harness itself hits something now: its sounds are the test's, not the game's.</summary>
    internal static void HarnessHit() => _current?.Add(new SoundEvent { kind = "hit", t = Now });

    private void Add(SoundEvent e) {
        if (_events.Count >= MaxEvents) _dropped++;
        else _events.Add(e);
    }

    private void Stop() {
        if (_loop == null) return;
        _plugin.StopCoroutine(_loop);
        _loop = null;
        _current = null;
        // what still plays is logged without an end
        foreach (var s in _sources.Values)
            if (s.Open != null) Add(s.Open);
        _sources.Clear();
    }

    private IEnumerator Loop(float seconds) {
        var end = Time.realtimeSinceStartup + seconds;
        var endOfFrame = new WaitForEndOfFrame();
        var watch = new Stopwatch();
        while (Time.realtimeSinceStartup < end) {
            yield return endOfFrame;
            watch.Restart();
            try {
                Frame();
            } catch (Exception e) {
                _errors++;
                _lastError = e.Message;
            }

            var ms = watch.Elapsed.TotalMilliseconds;
            _frames++;
            _totalMs += ms;
            _maxMs = Math.Max(_maxMs, ms);
        }

        Stop();
    }

    private void Frame() {
        var now = Time.realtimeSinceStartup;
        if (_listener == null || !_listener.isActiveAndEnabled) _listener = Object.FindFirstObjectByType<AudioListener>();
        if (now >= _nextScan) {
            _nextScan = now + ScanSec;
            foreach (var a in Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None)) Track(a);
        }

        foreach (var pair in _sources) {
            var s = pair.Value;
            var a = s.Audio;
            if (a == null) {
                Close(s);
                _gone.Add(pair.Key);
                continue;
            }

            var clip = a.clip;
            var playing = a.isPlaying && clip != null;
            if (playing) {
                // a source that only plays one-shots is "playing" too, but its own clip does not move
                var samples = a.timeSamples;
                if (samples == 0 && s.Open == null && !s.Hooked) playing = false;
                if (s.Open != null && (clip != s.Clip || !s.Open.kind.Equals("loop") && samples < s.LastSamples)) Close(s);
                s.LastSamples = samples;
            }

            var gain = playing && !a.mute ? GainOf(a, a.volume) : 0;
            if (playing && gain >= Audible) {
                if (s.Open == null) {
                    var e = Describe(s, a, clip!, a.loop ? "loop" : "play", a.volume);
                    // found a little late: back by what it has played already
                    e.t -= (long) (a.time / Mathf.Max(0.1f, Mathf.Abs(a.pitch)) * 1000);
                    if (a.loop) e.t = Math.Max(e.t, Now - (long) (ScanSec * 1000));
                    s.Open = e;
                    s.Clip = clip;
                } else if (gain > s.Open.gain) {
                    s.Open.gain = Round(gain);
                    s.Open.vol = Round(a.volume);
                }
            } else if (s.Open != null) Close(s);

            if (!a.isPlaying) s.Hooked = false;
        }

        foreach (var id in _gone) _sources.Remove(id);
        _gone.Clear();

        if (now < _nextAt) return;
        _nextAt = now + 0.25f;
        Sample();
    }

    private void Sample() {
        var gm = GameManager.UnsafeInstance;
        var hero = HeroController.UnsafeInstance;
        var at = new SoundEvent {
            kind = "at", t = Now, scene = SceneManager.GetActiveScene().name,
            state = gm != null ? gm.GameState.ToString() : "", vol = AudioListener.pause ? 0 : Round(AudioListener.volume)
        };
        if (_listener != null) {
            var p = _listener.transform.position;
            (at.lx, at.ly, at.lz) = (Round(p.x), Round(p.y), Round(p.z));
        }

        if (hero != null) {
            var p = hero.transform.position;
            (at.hx, at.hy) = (Round(p.x), Round(p.y));
        }

        Add(at);
        var audio = ManagerSingleton<AudioManager>.UnsafeInstance;
        if (audio != null) {
            Changed("music", audio.CurrentMusicCue != null ? audio.CurrentMusicCue.name : "none", "cue");
            Changed("atmos", audio.CurrentAtmosCue != null ? audio.CurrentAtmosCue.name : "none", "cue");
        }
    }

    private void Changed(string who, string value, string kind) {
        if (_state.TryGetValue(who, out var was) && was == value) return;
        _state[who] = value;
        Add(new SoundEvent { kind = kind, t = Now, who = who, clip = value });
    }

    private void Close(Source s) {
        if (s.Open == null) return;
        s.Open.t1 = Now;
        Add(s.Open);
        s.Open = null;
    }

    private Source Track(AudioSource a) {
        var id = a.GetInstanceID();
        if (!_sources.TryGetValue(id, out var s)) _sources[id] = s = new Source { Audio = a };
        return s;
    }

    private float GainOf(AudioSource a, float volume) {
        if (_listener == null) return volume;
        var rolloff = a.rolloffMode == AudioRolloffMode.Logarithmic ? "log" : "linear";
        return (float) SoundEvent.Gain(volume, a.spatialBlend, rolloff, a.minDistance, a.maxDistance,
            Vector3.Distance(a.transform.position, _listener.transform.position)) * AudioListener.volume;
    }

    private SoundEvent Describe(Source s, AudioSource a, AudioClip clip, string kind, float volume) {
        var t = a.transform;
        // pooled sources move between parents; paths allocate
        if (s.Path.Length == 0 || s.Parent != t.parent) {
            s.Parent = t.parent;
            var path = t.name;
            for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
            s.Path = VisualKey.Normalize(path);
            var hero = HeroController.UnsafeInstance;
            s.Who = hero != null && t.IsChildOf(hero.transform) ? "own"
                : t.root.name.StartsWith("Player Container", StringComparison.Ordinal) ? "remote"
                : a.gameObject.layer == 5 || s.Path.Contains("UIManager") || s.Path.Contains("Inventory") || s.Path.Contains("Hud") ? "ui" : "";
        }

        var pos = t.position;
        return new SoundEvent {
            kind = kind, t = Now, clip = clip.name, table = _tables.TryGetValue(clip.GetInstanceID(), out var table) ? table : "", path = s.Path,
            group = a.outputAudioMixerGroup != null ? a.outputAudioMixerGroup.name : "", scene = SceneManager.GetActiveScene().name, who = s.Who,
            vol = Round(volume), gain = Round(a.mute ? 0 : GainOf(a, volume)), pitch = Round(a.pitch), x = Round(pos.x), y = Round(pos.y), z = Round(pos.z),
            min = Round(a.minDistance), max = Round(a.maxDistance), blend = Round(a.spatialBlend),
            rolloff = a.rolloffMode == AudioRolloffMode.Logarithmic ? "log" : "linear"
        };
    }

    private static double Round(float v) => Math.Round(v, 3);

    // --- hooks ----------------------------------------------------------------------------------------------------

    private void Patch() {
        if (_patched) return;
        _patched = true;
        var harmony = new Harmony(HarnessPlugin.Id + ".sound");
        void Hook(Type type, string name, Type[] args, string? prefix, string? postfix = null) {
            try {
                var method = AccessTools.Method(type, name, args);
                harmony.Patch(method, prefix == null ? null : new HarmonyMethod(typeof(SoundCommands), prefix),
                    postfix == null ? null : new HarmonyMethod(typeof(SoundCommands), postfix));
            } catch (Exception e) {
                _plugin.Log.LogWarning($"sound/record: {type.Name}.{name} is not hooked: {e.Message}");
            }
        }

        Hook(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip), typeof(float) }, nameof(OneShot));
        Hook(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip) }, nameof(OneShotPlain));
        Hook(typeof(AudioSource), nameof(AudioSource.Play), Type.EmptyTypes, null, nameof(Played));
        Hook(typeof(RandomAudioClipTable), nameof(RandomAudioClipTable.SelectClip), new[] { typeof(bool) }, null, nameof(Picked));
        Hook(typeof(RandomAudioClipTable), nameof(RandomAudioClipTable.SelectClipIgnoreProbability), new[] { typeof(bool) }, null, nameof(Picked));
        Hook(typeof(AudioMixerSnapshot), nameof(AudioMixerSnapshot.TransitionTo), new[] { typeof(float) }, null, nameof(Snapshot));
    }

    private static void OneShotPlain(AudioSource __instance, AudioClip clip) => Shot(__instance, clip, 1f);
    private static void OneShot(AudioSource __instance, AudioClip clip, float volumeScale) => Shot(__instance, clip, volumeScale);

    private static void Shot(AudioSource a, AudioClip clip, float scale) {
        var me = _current;
        if (me == null || a == null || clip == null) return;
        try {
            // the plain PlayOneShot calls the other one: once
            var id = (a.GetInstanceID(), clip.GetInstanceID(), Time.frameCount);
            if (me._lastShot == id) return;
            me._lastShot = id;
            var e = me.Describe(me.Track(a), a, clip, "shot", a.volume * scale);
            e.t1 = e.t + (long) (clip.length / Mathf.Max(0.1f, Mathf.Abs(a.pitch)) * 1000);
            me.Add(e);
        } catch (Exception ex) {
            me._errors++;
            me._lastError = ex.Message;
        }
    }

    private static void Played(AudioSource __instance) {
        var me = _current;
        if (me == null || __instance == null) return;
        var s = me.Track(__instance);
        // played again from the start: a new sound
        me.Close(s);
        s.Hooked = true;
        s.LastSamples = 0;
    }

    private static void Picked(RandomAudioClipTable __instance, AudioClip __result) {
        var me = _current;
        if (me != null && __instance != null && __result != null) me._tables[__result.GetInstanceID()] = __instance.name;
    }

    private static void Snapshot(AudioMixerSnapshot __instance) {
        var me = _current;
        if (me != null && __instance != null && __instance.audioMixer != null) me.Add(new SoundEvent { kind = "snap", t = Now, who = __instance.audioMixer.name, clip = __instance.name });
    }
}
