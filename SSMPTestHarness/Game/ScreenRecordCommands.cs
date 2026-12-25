using System;
using System.Collections;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace SSMPTestHarness.Game;

/// <summary>
/// screen/record and screen/read: short clips of the finished picture (fades and UI included, unlike visual/record). Each picture is taken at
/// the end of a frame, downscaled on the GPU, read back asynchronously where the GPU can, and compressed on a worker thread. Read-only.
/// </summary>
internal sealed class ScreenRecordCommands {
    private const long MaxBytes = 192L * 1024 * 1024;
    private const int MaxFrames = 2400, MaxPending = 4, MarkerAttempts = 5;
    private const long MaxAnswerBytes = 6L * 1024 * 1024;

    private sealed class Recording {
        public ScreenRing Ring = null!;
        public int Width, Height, Hz;
        public double Seconds;
        public bool Active, HideOverlay;
        public int Pending, Dropped, Errors;
        public long NextIndex;
        /// <summary>Stored rows are bottom-up, measured with the marker; null when it was not found (then the API's usual order is assumed).</summary>
        public bool? BottomUp;
        public int MarkerTries;
        public double MarkerFirst, MarkerLast;
        public string Scene = "";
    }

    private readonly HarnessPlugin _plugin;
    private Recording? _rec;
    private bool _marker;

    public ScreenRecordCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    /// <summary>
    /// Draws the orientation marker while a recording starts: a magenta block at the top left of the screen, where it is by definition. It goes
    /// through the same capture, scaling and readback as the pictures, so where it arrives says which way up they are.
    /// </summary>
    public void OnGUI() {
        if (!_marker || Event.current is not { type: EventType.Repaint }) return;
        var previous = GUI.color;
        GUI.color = new Color(1f, 0f, 1f, 1f);
        GUI.DrawTexture(new Rect(0, 0, Screen.width / (float) ScreenCodec.MarkerWidthDivisor, Screen.height / (float) ScreenCodec.MarkerHeightDivisor),
            Texture2D.whiteTexture);
        GUI.color = previous;
    }

    public void Register(CommandDispatcher d) {
        d.Register("screen/record",
            "Record what is on the screen (fades and UI included) into memory. Args: action=start|stop|status, hz=15 (1..30), seconds=20 (stops " +
            "by itself; up to 600), keep=seconds (only the newest N seconds are kept, up to 60), width=480 (64..960), hideOverlay=true. A new " +
            "start discards the previous recording. Fetch with screen/read; `harness clip` does all of it and writes a GIF.",
            Record);
        d.RegisterSync("screen/read",
            "Frames of screen/record. Args: since=-1 (index; frames after it), limit=30 (1..100). Returns width, height, bottomUp, more, and " +
            "frames [{i, t (unix ms), data (base64 of deflated RGB24)}].",
            Read);
    }

    private IEnumerator Record(CommandRequest req) {
        var action = (req.Str("action") ?? "status").ToLowerInvariant();
        switch (action) {
            case "start":
                Start(req);
                break;
            case "stop":
                if (_rec != null) {
                    _rec.Active = false;
                    // Pictures still on their way (GPU readback, compression) belong to the recording
                    var wait = Stopwatch.StartNew();
                    while (Volatile.Read(ref _rec.Pending) > 0 && wait.Elapsed.TotalSeconds < 5) yield return null;
                }

                break;
            case "status":
                break;
            default:
                throw new HarnessException("bad_args", "action must be start, stop or status");
        }

        req.Result = Status();
    }

    private void Start(CommandRequest req) {
        var hz = Mathf.Clamp(req.Int("hz") ?? 15, 1, 30);
        var seconds = Mathf.Clamp(req.Float("seconds") ?? 20f, 0.2f, 600f);
        var keep = Mathf.Clamp(req.Float("keep") ?? seconds, 0.2f, 60f);
        var width = Mathf.Clamp(req.Int("width") ?? 480, 64, 960);
        width = Math.Min(width, Screen.width) & ~1;
        var height = Math.Max(2, Mathf.RoundToInt(Screen.height * (width / (float) Screen.width))) & ~1;

        if (_rec != null) _rec.Active = false;
        _rec = new Recording {
            Ring = new ScreenRing((long) (keep * 1000), MaxBytes, MaxFrames), Width = width, Height = height, Hz = hz, Seconds = seconds,
            Active = true, HideOverlay = req.Bool("hideOverlay") ?? true, Scene = GameCommands.CurrentScene()
        };
        _plugin.StartCoroutine(Loop(_rec));
    }

    private JObject Status() {
        var rec = _rec;
        if (rec == null) return new JObject { ["recording"] = false, ["frames"] = 0 };
        var (count, bytes, evicted, span) = rec.Ring.Stats();
        return new JObject {
            ["recording"] = rec.Active, ["frames"] = count, ["width"] = rec.Width, ["height"] = rec.Height, ["hz"] = rec.Hz,
            ["spanMs"] = span, ["bytes"] = bytes, ["evicted"] = evicted, ["skipped"] = rec.Dropped, ["errors"] = rec.Errors,
            ["pending"] = Volatile.Read(ref rec.Pending), ["async"] = SystemInfo.supportsAsyncGPUReadback, ["nowMs"] = NowMs(),
            ["orientation"] = Orientation(rec)
        };
    }

    private static JObject Orientation(Recording rec) => new() {
        ["method"] = rec.BottomUp != null ? "marker" : "api-default", ["bottomUp"] = rec.BottomUp ?? !SystemInfo.graphicsUVStartsAtTop,
        ["markerFirstRows"] = Math.Round(rec.MarkerFirst, 3), ["markerLastRows"] = Math.Round(rec.MarkerLast, 3), ["attempts"] = rec.MarkerTries,
        ["graphics"] = SystemInfo.graphicsDeviceType.ToString(), ["uvStartsAtTop"] = SystemInfo.graphicsUVStartsAtTop
    };

    private JToken Read(CommandRequest req) {
        var rec = _rec ?? throw new HarnessException("not_recorded", "nothing recorded yet (screen/record action=start)");
        var since = req.Int("since") ?? -1;
        var limit = Mathf.Clamp(req.Int("limit") ?? 30, 1, 100);
        var frames = new JArray();
        var part = rec.Ring.After(since, limit, MaxAnswerBytes, out var more);
        foreach (var f in part)
            frames.Add(new JObject { ["i"] = f.Index, ["t"] = f.TimeMs, ["data"] = Convert.ToBase64String(f.Data) });
        return new JObject {
            ["format"] = ScreenCodec.Format, ["width"] = rec.Width, ["height"] = rec.Height,
            ["bottomUp"] = rec.BottomUp ?? !SystemInfo.graphicsUVStartsAtTop, ["orientationChecked"] = rec.BottomUp != null, ["orientation"] = Orientation(rec),
            ["scene"] = rec.Scene, ["recording"] = rec.Active, ["more"] = more, ["nowMs"] = NowMs(), ["frames"] = frames
        };
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private IEnumerator Loop(Recording rec) {
        var overlay = _plugin.Overlay;
        var endOfFrame = new WaitForEndOfFrame();
        // Real time: a paused game (timescale 0) is recorded like a running one
        var clock = new Stopwatch();
        var interval = 1.0 / rec.Hz;
        var next = 0.0;
        try {
            if (overlay != null) overlay.RecordHidden = rec.HideOverlay;

            // Which way up the rows arrive differs between graphics setups: measure it, on pictures that are not kept
            while (rec.Active && rec.BottomUp == null && rec.MarkerTries < MarkerAttempts) {
                _marker = true;
                yield return null;
                yield return endOfFrame;
                rec.MarkerTries++;
                try {
                    Probe(rec);
                } catch (Exception e) {
                    _plugin.Log.LogWarning($"[screen/record] orientation probe failed: {e}");
                }

                var wait = Stopwatch.StartNew();
                while (Volatile.Read(ref rec.Pending) > 0 && wait.Elapsed.TotalSeconds < 1) yield return null;
            }

            _marker = false;
            // One picture without the marker before the first one that is kept
            yield return null;
            clock.Start();

            while (rec.Active && clock.Elapsed.TotalSeconds < rec.Seconds) {
                yield return endOfFrame;
                var now = clock.Elapsed.TotalSeconds;
                // Half a millisecond of slack, else a game at exactly the wanted rate would skip every other picture
                if (!rec.Active || _marker || now + 0.0005 < next) continue;
                next += interval;
                if (next < now) next = now + interval;
                if (Volatile.Read(ref rec.Pending) >= MaxPending) {
                    rec.Dropped++;
                    continue;
                }

                try {
                    Capture(rec);
                } catch (Exception e) {
                    if (++rec.Errors == 1) _plugin.Log.LogWarning($"[screen/record] capture failed: {e}");
                    if (rec.Errors > 10) break;
                }
            }
        } finally {
            rec.Active = false;
            if (_rec == rec) _marker = false;
            // A newer recording keeps the overlay hidden itself
            if (overlay != null && (_rec == rec || _rec is not { Active: true })) overlay.RecordHidden = false;
        }
    }

    private void Capture(Recording rec) {
        var index = rec.NextIndex++;
        var time = NowMs();
        Grab(rec, rgba => Store(rec, index, time, rgba));
    }

    private void Probe(Recording rec) => Grab(rec, rgba => {
        var (first, last) = ScreenCodec.MarkerShare(Rgb(rec, rgba), rec.Width, rec.Height);
        rec.MarkerFirst = first;
        rec.MarkerLast = last;
        rec.BottomUp = ScreenCodec.BottomUpFromMarker(first, last);
    });

    /// <summary>This frame's finished picture at the recording's size, handed on as RGBA32 (in a later frame where the GPU reads back asynchronously).</summary>
    private static void Grab(Recording rec, Action<NativeArray<byte>> use) {
        var full = RenderTexture.GetTemporary(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32);
        RenderTexture small;
        try {
            ScreenCapture.CaptureScreenshotIntoRenderTexture(full);
            small = Downscale(full, rec.Width, rec.Height);
        } finally {
            RenderTexture.ReleaseTemporary(full);
        }

        if (!SystemInfo.supportsAsyncGPUReadback) {
            var tex = new Texture2D(rec.Width, rec.Height, TextureFormat.RGBA32, false);
            var prev = RenderTexture.active;
            try {
                RenderTexture.active = small;
                tex.ReadPixels(new Rect(0, 0, rec.Width, rec.Height), 0, 0);
                use(tex.GetRawTextureData<byte>());
            } finally {
                RenderTexture.active = prev;
                UnityEngine.Object.Destroy(tex);
                RenderTexture.ReleaseTemporary(small);
            }

            return;
        }

        Interlocked.Increment(ref rec.Pending);
        AsyncGPUReadback.Request(small, 0, TextureFormat.RGBA32, result => {
            try {
                if (result.hasError) rec.Errors++;
                else use(result.GetData<byte>());
            } finally {
                RenderTexture.ReleaseTemporary(small);
                Interlocked.Decrement(ref rec.Pending);
            }
        });
    }

    /// <summary>Halves until near the target (plain bilinear blits alias beyond a factor of two), then scales to it.</summary>
    private static RenderTexture Downscale(RenderTexture source, int width, int height) {
        var current = source;
        while (current.width >= width * 4) {
            var half = RenderTexture.GetTemporary(current.width / 2, current.height / 2, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(current, half);
            if (current != source) RenderTexture.ReleaseTemporary(current);
            current = half;
        }

        var small = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(current, small);
        if (current != source) RenderTexture.ReleaseTemporary(current);
        return small;
    }

    private static byte[] Rgb(Recording rec, NativeArray<byte> rgba) {
        var rgb = new byte[rec.Width * rec.Height * 3];
        var pixels = rec.Width * rec.Height;
        for (var i = 0; i < pixels; i++) {
            rgb[i * 3] = rgba[i * 4];
            rgb[i * 3 + 1] = rgba[i * 4 + 1];
            rgb[i * 3 + 2] = rgba[i * 4 + 2];
        }

        return rgb;
    }

    private static void Store(Recording rec, long index, long time, NativeArray<byte> rgba) {
        var rgb = Rgb(rec, rgba);
        Interlocked.Increment(ref rec.Pending);
        ThreadPool.QueueUserWorkItem(_ => {
            try {
                rec.Ring.Add(new ScreenFrame { Index = index, TimeMs = time, Data = ScreenCodec.Pack(rgb) });
            } catch {
                Interlocked.Increment(ref rec.Errors);
            } finally {
                Interlocked.Decrement(ref rec.Pending);
            }
        });
    }
}
