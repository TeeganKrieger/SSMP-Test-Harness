using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>Harness-level commands: help, ping, events, log marker, screenshot.</summary>
internal sealed class MiscCommands {
    private readonly HarnessPlugin _plugin;

    public MiscCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("help", "List commands.", _ => new JArray(d.Commands.OrderBy(c => c.Name)
            .Select(c => new JObject { ["command"] = c.Name, ["description"] = c.Description })));
        d.RegisterSync("ping", "Liveness check.", _ => new JObject {
            ["pong"] = true, ["frame"] = Time.frameCount, ["instance"] = _plugin.Link?.InstanceName
        });
        d.RegisterSync("events",
            "Read the local event buffer. Args: limit=500, since? (absent: newest {limit} = tail; given: the {limit} after it), " +
            "kind? (log|ssmp-test|state, or an event name like entity_die_deferred), contains? (substring).",
            Events);
        d.RegisterSync("events/debug-log",
            "Forward SSMP Debug log lines that match a regex into the event stream (they are in the local buffer anyway, but only Warnings and above are pushed to the daemon). " +
            "OFF by default; the setting lives in this process only. Args: match (regex, case-insensitive; a glob with * ? is accepted, e.g. \"Tool '.*' FSM path\") switches it on, " +
            "off=true switches it off, source (regex on the BepInEx log source, default ^SSMP), anyLevel=true (also lines of other levels; default Debug only). Without args: the current state. " +
            "Matching lines arrive as kind log, level Debug, debugMatch=true (read them with `harness events --kind log` or the events command, kind log, contains ...); " +
            "at most " + SSMPTestHarness.Shared.DebugLogFilter.MaxPerSecond + " lines per second are forwarded, the rest is counted (result.capped). Startup default: config Events.DebugLogMatch or env SSMP_HARNESS_DEBUG_LOG.",
            DebugLog);
        d.RegisterSync("log",
            "Write a marker line into the BepInEx log (and thus the event stream). Args: message.",
            req => {
                var msg = req.RequireStr("message");
                _plugin.Log.LogInfo($"[MARK] {msg}");
                return new JObject { ["logged"] = msg, ["lastEventSeq"] = _plugin.Events.LastSeq };
            });
        d.RegisterSync("ui/label",
            "Status overlay for humans watching the game. Merge-sets any of: title, description (alias desc), phase, role, progress ('3/10' | " +
            "{current,total}) or current/total, eta (seconds or '12m'/'1h30m'/'5:30'), toast (+toastSeconds=5; fades), visible (bool). A field " +
            "set to null/'' is cleared; clear=true|'phase'|[names] clears all/some. Unset fields are hidden. The overlay also always shows " +
            "instance/role, the last executed command and 'last command Ns ago' (amber >60s, red >5min). Returns the current label state. " +
            "Config: Overlay.Enabled/Corner/Scale/ToggleKey (F9).",
            req => {
                if (_plugin.Overlay == null) throw new HarnessException("overlay_unavailable", "status overlay failed to initialise");
                return _plugin.Overlay.Apply(req.Args);
            });
        d.Register("screenshot",
            "Capture the screen. Args: format=jpg|png, quality=60, maxWidth=640, hideOverlay=true (hide the status overlay during capture so " +
            "evidence shots stay clean; false = include it). Returns base64 in 'data'.",
            Screenshot);
    }

    private JToken DebugLog(CommandRequest req) {
        var f = _plugin.Events.DebugLog;
        var off = req.Bool("off") ?? false;
        var match = req.Str("match");
        if (off && match != null) throw new HarnessException("bad_args", "give either match or off=true");
        if (off) f.Off();
        else if (match != null) {
            try {
                f.Set(match, req.Str("source"), req.Bool("anyLevel") ?? false);
            } catch (ArgumentException e) {
                throw new HarnessException("bad_args", "bad regex: " + e.Message);
            }

            _plugin.Log.LogInfo($"[events/debug-log] forwarding log lines matching /{match}/ (source {req.Str("source") ?? "^SSMP"}, anyLevel {req.Bool("anyLevel") ?? false})");
        }

        var st = f.Status();
        return new JObject { ["enabled"] = st.enabled, ["match"] = st.match, ["source"] = st.source, ["anyLevel"] = st.anyLevel, ["forwarded"] = st.forwarded, ["capped"] = st.capped, ["maxPerSecond"] = SSMPTestHarness.Shared.DebugLogFilter.MaxPerSecond };
    }

    private JToken Events(CommandRequest req) {
        // Without "since" the newest {limit} matching events are returned (tail); with "since" the oldest {limit}
        // after it (paging forward: pass the returned lastSeq as the next since). Either way in ascending seq order.
        var sinceGiven = req.Args["since"] != null && req.Args["since"]!.Type != JTokenType.Null;
        var since = sinceGiven ? req.Args.Value<long>("since") : 0;
        var limit = Mathf.Clamp(req.Int("limit") ?? 500, 1, 5000);
        var kind = req.Str("kind");
        var contains = req.Str("contains");
        var raw = _plugin.Events.Since(since, int.MaxValue);
        var matching = new List<JObject>();
        long last = since;
        foreach (var e in raw) {
            last = e.Value<long>("seq");
            if (kind != null && !string.Equals(e.Value<string>("kind"), kind, StringComparison.OrdinalIgnoreCase) && !string.Equals(e.Value<string>("name"), kind, StringComparison.OrdinalIgnoreCase)) continue;
            if (contains != null && e.ToString().IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
            matching.Add(e);
            if (sinceGiven && matching.Count >= limit) break;
        }

        var truncated = matching.Count > limit;
        if (!sinceGiven && truncated) matching = matching.GetRange(matching.Count - limit, limit);
        return new JObject {
            ["events"] = new JArray(matching), ["lastSeq"] = last, ["latestSeq"] = _plugin.Events.LastSeq,
            ["order"] = sinceGiven ? "oldest-first after since" : "newest (tail), ascending", ["truncated"] = truncated
        };
    }

    private IEnumerator Screenshot(CommandRequest req) {
        var format = (req.Str("format") ?? "jpg").ToLowerInvariant();
        if (format != "jpg" && format != "png") throw new HarnessException("bad_args", "format must be jpg or png");
        var quality = Mathf.Clamp(req.Int("quality") ?? 60, 10, 100);
        var maxWidth = Mathf.Clamp(req.Int("maxWidth") ?? 640, 64, 7680);

        var overlay = _plugin.Overlay;
        var hide = (req.Bool("hideOverlay") ?? true) && overlay != null && !overlay.Hidden;
        try {
            if (hide) {
                overlay!.CaptureHidden = true;
                yield return null; // one full frame so OnGUI skips drawing before the capture
            }

            // Must capture after rendering completed.
            yield return new WaitForEndOfFrame();
            CaptureTo(req, format, quality, maxWidth);
        } finally {
            if (overlay != null) overlay.CaptureHidden = false;
        }
    }

    private static void CaptureTo(CommandRequest req, string format, int quality, int maxWidth) {

        Texture2D? shot = null;
        Texture2D? scaled = null;
        RenderTexture? rt = null;
        try {
            shot = ScreenCapture.CaptureScreenshotAsTexture();
            var output = shot;
            if (shot.width > maxWidth) {
                var w = maxWidth;
                var h = Mathf.Max(1, Mathf.RoundToInt(shot.height * (maxWidth / (float) shot.width)));
                rt = RenderTexture.GetTemporary(w, h, 0);
                Graphics.Blit(shot, rt);
                var prev = RenderTexture.active;
                RenderTexture.active = rt;
                scaled = new Texture2D(w, h, TextureFormat.RGB24, false);
                scaled.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                scaled.Apply();
                RenderTexture.active = prev;
                output = scaled;
            }

            var bytes = format == "png" ? output.EncodeToPNG() : output.EncodeToJPG(quality);
            req.Result = new JObject {
                ["format"] = format,
                ["width"] = output.width,
                ["height"] = output.height,
                ["bytes"] = bytes.Length,
                ["scene"] = GameCommands.CurrentScene(),
                ["data"] = Convert.ToBase64String(bytes)
            };
        } finally {
            if (rt != null) RenderTexture.ReleaseTemporary(rt);
            if (scaled != null) UnityEngine.Object.Destroy(scaled);
            if (shot != null) UnityEngine.Object.Destroy(shot);
        }
    }
}
