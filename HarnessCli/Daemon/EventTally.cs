using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HarnessCli.Daemon;

/// <summary>
/// Cumulative per-source counts of the events the daemon has seen, by event name and by Error/Exception text. The ring buffer keeps only the newest
/// lines (a chatty instance evicts the rest within minutes), the tally never forgets what happened and stays small: at most
/// <see cref="MaxNames"/> distinct names and <see cref="MaxErrors"/> distinct error texts per source, everything beyond is counted under "(other)".
/// A session takes a snapshot at its start and another at its end; <see cref="Diff"/> gives the counts of that session only.
/// </summary>
public sealed class EventTally {
    public const int MaxNames = 400;
    public const int MaxErrors = 200;
    public const int MaxSources = 64;
    public const string Other = "(other)";
    private const int TextLen = 160;

    private sealed class Counts {
        public long Total;
        public readonly Dictionary<string, long> ByName = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> Errors = new(StringComparer.Ordinal);
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Counts> _sources = new(StringComparer.Ordinal);

    private static readonly Regex Digits = new(@"\d+(\.\d+)?", RegexOptions.Compiled);
    private static readonly Regex Hex = new(@"\b[0-9a-fA-F]{8,}\b", RegexOptions.Compiled);

    /// <summary>The name an event is counted under: its "name" (ssmp-test / state / harness events), else its kind ("log").</summary>
    public static string NameOf(JsonObject e) => (string?) e["name"] is { Length: > 0 } n ? n : (string?) e["kind"] ?? "?";

    /// <summary>The Error/Exception text of a log event (numbers and ids normalised so repeats group together), else null.</summary>
    public static string? ErrorTextOf(JsonObject e) {
        var level = (string?) e["level"];
        var msg = (string?) e["message"];
        var isErr = level is "Error" or "Fatal" || (msg != null && (msg.Contains("Exception", StringComparison.Ordinal)) && (string?) e["kind"] == "log");
        if (!isErr) return null;
        msg ??= (string?) e["name"] ?? "(no text)";
        var line = msg.Split('\n', 2)[0].Trim();
        line = Hex.Replace(line, "#");
        line = Digits.Replace(line, "#");
        return line.Length > TextLen ? line[..TextLen] : line;
    }

    public void Note(string source, JsonObject e) {
        var name = NameOf(e);
        var err = ErrorTextOf(e);
        lock (_lock) {
            if (!_sources.TryGetValue(source, out var c)) {
                if (_sources.Count >= MaxSources) source = Other;
                if (!_sources.TryGetValue(source, out c)) _sources[source] = c = new Counts();
            }

            c.Total++;
            Bump(c.ByName, name, MaxNames);
            if (err != null) Bump(c.Errors, err, MaxErrors);
        }
    }

    private static void Bump(Dictionary<string, long> d, string key, int max) {
        if (!d.ContainsKey(key) && d.Count >= max) key = Other;
        d[key] = d.GetValueOrDefault(key) + 1;
    }

    /// <summary>{ sources: { name: { total, byName: {name: n}, errors: {text: n} } } }, a deep copy.</summary>
    public JsonObject Snapshot() {
        var sources = new JsonObject();
        lock (_lock) {
            foreach (var (src, c) in _sources.OrderBy(kv => kv.Key, StringComparer.Ordinal)) {
                sources[src] = new JsonObject { ["total"] = c.Total, ["byName"] = Obj(c.ByName), ["errors"] = Obj(c.Errors) };
            }
        }

        return new JsonObject { ["sources"] = sources };
    }

    private static JsonObject Obj(Dictionary<string, long> d) {
        var o = new JsonObject();
        foreach (var (k, v) in d.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)) o[k] = v;
        return o;
    }

    /// <summary>after - before, per source, dropping zero counts (a daemon restart between the two snapshots makes counts go down: then the "after" values count as new).</summary>
    public static JsonObject Diff(JsonObject? before, JsonObject? after) {
        var result = new JsonObject();
        var afterSources = after?["sources"] as JsonObject ?? [];
        var beforeSources = before?["sources"] as JsonObject ?? [];
        foreach (var (src, node) in afterSources) {
            if (node is not JsonObject a) continue;
            var b = beforeSources[src] as JsonObject;
            var restarted = ((long?) a["total"] ?? 0) < ((long?) b?["total"] ?? 0);
            if (restarted) b = null;
            var total = ((long?) a["total"] ?? 0) - ((long?) b?["total"] ?? 0);
            if (total <= 0) continue;
            result[src] = new JsonObject { ["total"] = total, ["byName"] = DiffMap(b?["byName"] as JsonObject, a["byName"] as JsonObject), ["errors"] = DiffMap(b?["errors"] as JsonObject, a["errors"] as JsonObject) };
        }

        return result;
    }

    private static JsonObject DiffMap(JsonObject? b, JsonObject? a) {
        var rows = new List<(string k, long v)>();
        foreach (var (k, n) in a ?? []) {
            var d = ((long?) n ?? 0) - ((long?) b?[k] ?? 0);
            if (d > 0) rows.Add((k, d));
        }

        var o = new JsonObject();
        foreach (var (k, v) in rows.OrderByDescending(r => r.v).ThenBy(r => r.k, StringComparer.Ordinal)) o[k] = v;
        return o;
    }

    /// <summary>Markdown lines for the session report: per source the total, the most frequent event names and every error text.</summary>
    public static List<string> Markdown(JsonObject diff, int topNames = 12, int topErrors = 15) {
        var lines = new List<string>();
        foreach (var (src, node) in diff) {
            if (node is not JsonObject o) continue;
            lines.Add($"- `{src}`: {o["total"]} events");
            var names = (o["byName"] as JsonObject)?.Take(topNames).Select(kv => $"{kv.Key} {kv.Value}").ToList() ?? [];
            if (names.Count > 0) lines.Add("  - by name: " + string.Join(", ", names));
            foreach (var kv in (o["errors"] as JsonObject)?.Take(topErrors) ?? Enumerable.Empty<KeyValuePair<string, JsonNode?>>()) lines.Add($"  - error x{kv.Value}: `{kv.Key.Replace('`', '\'')}`");
        }

        return lines;
    }
}
