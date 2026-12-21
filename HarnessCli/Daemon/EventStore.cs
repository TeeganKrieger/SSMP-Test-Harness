using System.Text.Json.Nodes;

namespace HarnessCli.Daemon;

/// <summary>
/// Thread-safe ring buffer of events from all sources (game instances, the SSMPServer process, the hub itself).
/// Every event gets a global, monotonically increasing "seq" and a "source".
/// </summary>
public sealed class EventStore {
    private readonly object _lock = new();
    private readonly JsonObject?[] _buffer;
    private long _nextSeq = 1;

    /// <summary>Counts by event name / Error text per source since the daemon started: survives ring eviction, bounded size.</summary>
    public EventTally Tally { get; } = new();

    public EventStore(int capacity = 0) {
        // HARNESS_EVENT_CAPACITY overrides the default (memory is about 1 KB per event).
        if (capacity <= 0) capacity = int.TryParse(Environment.GetEnvironmentVariable("HARNESS_EVENT_CAPACITY"), out var env) && env >= 1000 ? env : 200_000;
        _buffer = new JsonObject?[capacity];
    }

    public int Capacity => _buffer.Length;

    public long LastSeq {
        get {
            lock (_lock) return _nextSeq - 1;
        }
    }

    public JsonObject Add(string source, JsonObject evt, string? processId = null) {
        lock (_lock) {
            // Keep the producer's own sequence/time under different names.
            if (evt["seq"] is { } s) {
                evt.Remove("seq");
                evt["sourceSeq"] = s;
            }

            if (evt["source"] is { } logSource) {
                // From the plugin this is the BepInEx log source (e.g. "SSMP"); "source" becomes the instance.
                evt.Remove("source");
                evt["logSource"] = logSource;
            }

            if (evt["time"] is { } t) {
                evt.Remove("time");
                evt["sourceTime"] = t;
            }

            evt["seq"] = _nextSeq;
            evt["source"] = source;
            if (processId != null) evt["processId"] = processId;
            evt["receivedAt"] = DateTime.UtcNow.ToString("o");
            Tally.Note(source, evt);
            _buffer[_nextSeq % _buffer.Length] = evt;
            _nextSeq++;
        }

        return evt;
    }

    public JsonObject AddHarness(string name, JsonObject? data = null) =>
        Add("harness", new JsonObject { ["kind"] = "harness", ["name"] = name, ["data"] = data ?? new JsonObject() });

    /// <summary>Events with seq &gt; since (receive order), optionally restricted to a source (case-insensitive),
    /// a kind, and a game process (processId; then the source name is not checked, so renames do not matter).</summary>
    /// <summary>--kind K matches the event's kind (log|ssmp-test|state|...) OR its name (entity_die_deferred, boss_defeat_shared ...), case-insensitive.</summary>
    public static bool KindMatches(JsonObject e, string kind) =>
        string.Equals((string?) e["kind"], kind, StringComparison.OrdinalIgnoreCase) || string.Equals((string?) e["name"], kind, StringComparison.OrdinalIgnoreCase);

    /// <summary>Events after <paramref name="since"/> (oldest first, up to limit); since &lt; 0: the newest
    /// <paramref name="limit"/> matching events (tail), still in ascending order.</summary>
    public List<JsonObject> Query(long since, int limit, string? source = null, string? kind = null, string? processId = null) {
        var result = new List<JsonObject>();
        lock (_lock) {
            var oldest = Math.Max(1, _nextSeq - _buffer.Length);
            var tail = since < 0;
            for (var i = 0; ; i++) {
                var seq = tail ? _nextSeq - 1 - i : Math.Max(since + 1, oldest) + i;
                if (tail ? seq < oldest : seq >= _nextSeq) break;
                if (result.Count >= limit) break;
                var e = _buffer[seq % _buffer.Length];
                if (e == null) continue;
                if (processId != null) {
                    if ((string?) e["processId"] != processId) continue;
                } else if (source != null && source != "*" &&
                           !string.Equals((string?) e["source"], source, StringComparison.OrdinalIgnoreCase)) continue;
                if (kind != null && !KindMatches(e, kind)) continue;
                // Return copies so callers cannot mutate the store.
                result.Add((JsonObject) e.DeepClone());
            }

            if (tail) result.Reverse();
        }

        return result;
    }

    /// <summary>Parses a raw text log line the same way the plugin does ([SSMP-TEST] JSON anywhere in the line).</summary>
    public static JsonObject FromLogLine(string line) {
        const string marker = "[SSMP-TEST] ";
        var evt = new JsonObject { ["kind"] = "log", ["message"] = line };
        var idx = line.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return evt;
        try {
            var data = JsonNode.Parse(line[(idx + marker.Length)..].Trim());
            evt["kind"] = "ssmp-test";
            evt["data"] = data;
            if (data is JsonObject o) {
                var name = o["event"] ?? o["name"] ?? o["type"];
                if (name != null) evt["name"] = name.ToString();
            }
        } catch (Exception e) {
            evt["kind"] = "ssmp-test-invalid";
            evt["parseError"] = e.Message;
        }

        return evt;
    }
}
