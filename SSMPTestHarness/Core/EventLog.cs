using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Shared;

namespace SSMPTestHarness.Core;

/// <summary>
/// Thread-safe ring buffer of harness events. Events come from BepInEx log lines (any thread), from
/// harness state-change detection (main thread) and from command execution.
/// </summary>
internal sealed class EventLog {
    /// <summary>Marker that SSMP test instrumentation puts in front of a JSON payload in a log line.</summary>
    public const string ChatMarker = "[ChatLine] ";
    public const string SsmpTestMarker = "[SSMP-TEST] ";

    private readonly object _lock = new();
    private readonly JObject?[] _buffer;
    private long _nextSeq = 1;

    /// <summary>Tracks a return to the main menu in flight (SSMP's menu_return stages, returns started by the harness, game state). See <see cref="MenuReturnTracker"/>.</summary>
    internal MenuReturnTracker MenuReturn { get; } = new();

    /// <summary>Runtime switch: SSMP Debug log lines matching a regex are tagged `debugMatch` and forwarded to the daemon (events/debug-log). Off by default.</summary>
    internal DebugLogFilter DebugLog { get; } = new();

    public EventLog(int capacity) {
        _buffer = new JObject?[Math.Max(16, capacity)];
    }

    /// <summary>Sequence number of the most recently added event (0 if none).</summary>
    public long LastSeq {
        get {
            lock (_lock) return _nextSeq - 1;
        }
    }

    private void TrackMenuReturn(JObject evt) {
        if (evt["kind"]?.ToString() != "ssmp-test" || evt["name"]?.ToString() != "menu_return") return;
        MenuReturn.Stage((evt["data"] as JObject)?["stage"]?.ToString(), DateTime.UtcNow);
    }

    /// <summary>Raised (on the adding thread) after an event was added. Must not throw or log.</summary>
    public event Action<JObject>? EventAdded;

    /// <summary>Adds an event. <paramref name="evt"/> gets "seq" and "time" fields assigned.</summary>
    public JObject Add(JObject evt) {
        lock (_lock) {
            TrackMenuReturn(evt);
            evt["seq"] = _nextSeq;
            evt["time"] = DateTime.UtcNow.ToString("o");
            _buffer[_nextSeq % _buffer.Length] = evt;
            _nextSeq++;
        }

        try {
            EventAdded?.Invoke(evt);
        } catch {
            // Never let a subscriber break logging.
        }

        return evt;
    }

    public JObject AddState(string name, JObject? data = null) {
        return Add(new JObject {
            ["kind"] = "state",
            ["name"] = name,
            ["data"] = data ?? new JObject()
        });
    }

    /// <summary>Returns events with seq &gt; <paramref name="since"/>, oldest first.</summary>
    public List<JObject> Since(long since, int limit) {
        var result = new List<JObject>();
        lock (_lock) {
            var oldest = Math.Max(1, _nextSeq - _buffer.Length);
            var start = Math.Max(since + 1, oldest);
            for (var seq = start; seq < _nextSeq && result.Count < limit; seq++) {
                var evt = _buffer[seq % _buffer.Length];
                if (evt != null) result.Add(evt);
            }
        }

        return result;
    }

    /// <summary>
    /// Parses a log message. If it contains the SSMP test marker followed by JSON, returns an "ssmp-test" event;
    /// otherwise a plain "log" event.
    /// </summary>
    public static JObject FromLogLine(string source, string level, string message) {
        var evt = new JObject {
            ["kind"] = "log",
            ["source"] = source,
            ["level"] = level,
            ["message"] = message
        };

        var idx = message.IndexOf(SsmpTestMarker, StringComparison.Ordinal);
        if (idx < 0) {
            // SSMP logs every chat box line at Debug level as "[ChatLine] <text>" (command replies included). Debug
            // logs are not pushed to the daemon, so these become their own kind, which always is.
            var chat = message.IndexOf(ChatMarker, StringComparison.Ordinal);
            if (chat >= 0) {
                evt["kind"] = "chat";
                evt["name"] = "chat_line";
                evt["data"] = new JObject { ["text"] = message.Substring(chat + ChatMarker.Length) };
            }

            return evt;
        }

        var json = message.Substring(idx + SsmpTestMarker.Length).Trim();
        try {
            var token = JToken.Parse(json);
            evt["kind"] = "ssmp-test";
            evt["data"] = token;
            if (token is JObject obj) {
                // Convenience: surface a name for matching. Accept the common spellings.
                var name = obj["event"] ?? obj["name"] ?? obj["type"];
                if (name != null) evt["name"] = name.ToString();
            }
        } catch (Exception e) {
            evt["kind"] = "ssmp-test-invalid";
            evt["parseError"] = e.Message;
        }

        return evt;
    }
}

/// <summary>
/// BepInEx log listener that copies every log line into the <see cref="EventLog"/>.
/// Called from arbitrary threads; must never log itself (would recurse).
/// </summary>
internal sealed class EventLogListener : ILogListener {
    private readonly EventLog _log;
    private readonly string _ownSourceName;
    [ThreadStatic] private static bool _inside;

    public EventLogListener(EventLog log, string ownSourceName) {
        _log = log;
        _ownSourceName = ownSourceName;
    }

    public void LogEvent(object sender, LogEventArgs eventArgs) {
        if (_inside) return;
        _inside = true;
        try {
            var source = eventArgs.Source?.SourceName ?? "?";
            var message = eventArgs.Data?.ToString() ?? "";
            // Our own diagnostics are kept too (useful), but tagged so they are easy to filter out.
            var level = eventArgs.Level.ToString();
            var evt = EventLog.FromLogLine(source, level, message);
            if (source == _ownSourceName) evt["harness"] = true;
            // events/debug-log: SSMP Debug lines that match the runtime regex are forwarded to the daemon like Warnings.
            if (evt.Value<string>("kind") == "log" && _log.DebugLog.Matches(source, level, message, MonotonicSeconds())) evt["debugMatch"] = true;
            _log.Add(evt);
        } catch {
            // ignored: logging must never throw
        } finally {
            _inside = false;
        }
    }

    private static double MonotonicSeconds() => System.Diagnostics.Stopwatch.GetTimestamp() / (double) System.Diagnostics.Stopwatch.Frequency;

    public void Dispose() {
    }
}
