using System.Text.Json.Nodes;

namespace HarnessCli.Scenario;

/// <summary>
/// waitFor "trace": [path | {name, path}]: values read from every poll, recorded only when one of them CHANGES (with the seconds since the step started), so a timed-out wait shows
/// what the thing it was waiting for did meanwhile (boss hp / invincible / Control state over 120 s) instead of only the last poll. The trace goes into the failure detail ("trace")
/// and a one-line summary into the failure message. s25: skulltyrant/forebrothers/belleater/trobbio ended with one last snapshot and nobody could say whether the boss was
/// ever vulnerable.
/// </summary>
public sealed class PollTrace {
    private readonly List<(string Name, string Path)> _fields = [];
    private readonly List<(double T, string Line)> _lines = [];
    private string? _prev;
    private int _polls;
    public const int MaxLines = 400;

    public int Changes => _lines.Count;
    public int Polls => _polls;
    public bool Active => _fields.Count > 0;

    public static PollTrace FromStep(JsonNode? spec) {
        var t = new PollTrace();
        if (spec is JsonArray arr) {
            foreach (var n in arr) {
                if (n is JsonObject o && (string?) o["path"] is { Length: > 0 } p) t._fields.Add(((string?) o["name"] ?? NameOf(p), p));
                else if (n?.GetValueKind() == System.Text.Json.JsonValueKind.String && n.ToString() is { Length: > 0 } s) t._fields.Add((NameOf(s), s));
            }
        }

        return t;
    }

    private static string NameOf(string path) {
        var last = path.Split('.').Last();
        return last.Contains('[') ? last[..last.IndexOf('[')] is { Length: > 0 } m ? m : path : last;
    }

    /// <summary>Reads the fields from this poll; true when something changed since the previous poll (a trace line was added).</summary>
    public bool Add(double seconds, JsonNode? subject) {
        _polls++;
        if (!Active) return false;
        var parts = new List<string>();
        foreach (var (name, path) in _fields) {
            var shown = JsonPath.TrySelect(subject, path, out var v) ? (v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v?.ToJsonString() ?? "null") : "-";
            parts.Add($"{name}={shown}");
        }

        var line = string.Join(" ", parts);
        if (line == _prev) return false;
        _prev = line;
        if (_lines.Count < MaxLines) _lines.Add((seconds, line));
        return true;
    }

    public JsonArray ToJson() => new(_lines.Select(l => (JsonNode?) JsonValue.Create($"{l.T:0.0}s {l.Line}")).ToArray());

    /// <summary>Short text for the failure message: number of polls/changes and the first and last few entries.</summary>
    public string Summary() {
        if (!Active) return "";
        if (_lines.Count == 0) return $"trace: {_polls} polls, nothing readable";
        var head = _lines.Take(3).Select(l => $"{l.T:0.0}s {l.Line}");
        var tail = _lines.Count > 6 ? _lines.Skip(_lines.Count - 3).Select(l => $"{l.T:0.0}s {l.Line}") : _lines.Skip(3).Select(l => $"{l.T:0.0}s {l.Line}");
        return $"trace: {_polls} polls, {_lines.Count} change(s): {string.Join(" | ", head)}{(_lines.Count > 6 ? " | ... | " : _lines.Count > 3 ? " | " : "")}{string.Join(" | ", tail)}";
    }
}
