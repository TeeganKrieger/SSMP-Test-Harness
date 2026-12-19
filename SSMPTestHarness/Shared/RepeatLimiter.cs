using System;
using System.Collections.Generic;
using System.Text;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Collapses repeated event messages before they are forwarded to the daemon (pure logic; `harness selftest`).
/// Key = kind|name|message with digits normalised ("Received health manager update for 12" and "... 13" are one
/// key). Per key and window (<see cref="WindowSeconds"/>), the first <see cref="Allowed"/> pass; the rest are
/// suppressed and counted. When a window with suppressions ends, <see cref="Flush"/> returns a summary
/// ("message ×N"). The plugin's local buffer keeps everything (`events {since}`).
/// </summary>
internal sealed class RepeatLimiter {
    public float WindowSeconds = 2f;
    public int Allowed = 10;

    private sealed class Entry {
        public float WindowStart;
        public int Count;
        public int Suppressed;
        public string Sample = "";
        public string Kind = "";
    }

    private readonly Dictionary<string, Entry> _entries = new();
    public long SuppressedTotal { get; private set; }
    public long Passed { get; private set; }

    public static string Normalise(string s) {
        var sb = new StringBuilder(Math.Min(s.Length, 200));
        var lastDigit = false;
        foreach (var c in s) {
            if (sb.Length >= 200) break;
            if (char.IsDigit(c)) {
                if (!lastDigit) sb.Append('#');
                lastDigit = true;
            } else {
                sb.Append(c);
                lastDigit = false;
            }
        }

        return sb.ToString();
    }

    /// <summary>True if the event should be forwarded now.</summary>
    public bool Allow(string kind, string? name, string? message, float now) {
        var key = kind + "|" + name + "|" + Normalise(message ?? "");
        if (!_entries.TryGetValue(key, out var e) || now - e.WindowStart > WindowSeconds) {
            if (e != null && e.Suppressed > 0) _pending.Add((e.Kind, e.Sample, e.Suppressed, e.Count));
            e = new Entry { WindowStart = now, Sample = message ?? name ?? kind, Kind = kind };
            _entries[key] = e;
        }

        e.Count++;
        if (e.Count <= Allowed) {
            Passed++;
            return true;
        }

        e.Suppressed++;
        SuppressedTotal++;
        return false;
    }

    private readonly List<(string kind, string sample, int suppressed, int total)> _pending = new();

    /// <summary>Summaries of ended windows with suppressed repeats (and drops stale keys).</summary>
    public List<(string kind, string sample, int suppressed, int total)> Flush(float now) {
        var stale = new List<string>();
        foreach (var kv in _entries) {
            if (now - kv.Value.WindowStart <= WindowSeconds) continue;
            if (kv.Value.Suppressed > 0) _pending.Add((kv.Value.Kind, kv.Value.Sample, kv.Value.Suppressed, kv.Value.Count));
            stale.Add(kv.Key);
        }

        foreach (var k in stale) _entries.Remove(k);
        var result = new List<(string, string, int, int)>(_pending);
        _pending.Clear();
        return result;
    }

    /// <summary>Top suppressed messages currently in their window (for status).</summary>
    public IEnumerable<(string sample, int suppressed)> Active() {
        foreach (var e in _entries.Values) {
            if (e.Suppressed > 0) yield return (e.Sample, e.Suppressed);
        }
    }
}
