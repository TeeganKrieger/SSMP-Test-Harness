using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SSMPTestHarness.Shared.PlayTest;

/// <summary>
/// Lines up the recordings of several players. The PC clocks are corrected with SSMP events that one player logs when
/// sending ("x_sent") and another when receiving ("x_received", "x_applied", "x_shown", "x_followed") with the same
/// identifying fields; then entity positions and hp, player positions and missing events are compared, and marks listed.
/// </summary>
public static class Timeline {
    public sealed class Options {
        /// <summary>Distance in game units from which two positions differ.</summary>
        public double Distance = 3;
        /// <summary>Longest time between the two samples that are compared.</summary>
        public double SampleGap = 0.6;
        /// <summary>How long after sending an event the receiver must have it.</summary>
        public double EventWindow = 5;
    }

    public sealed class Player {
        public string Name = "";
        public string File = "";
        public readonly List<(double t, JObject record)> Records = new();
        /// <summary>Seconds added to this PC's clock to get the reference clock (the first player's).</summary>
        public double Offset;
        public string OffsetSource = "reference";
    }

    public sealed class Difference {
        public double T;
        public double Until;
        public string Kind = "";
        public string Text = "";
        public int Samples = 1;
    }

    public sealed class Result {
        public readonly List<Player> Players = new();
        public readonly List<Difference> Differences = new();
        public readonly List<(double t, string player, JObject record)> Marks = new();
    }

    private static readonly string[] ReceiveSuffixes = { "received", "applied", "shown", "followed" };
    private static readonly string[] KeyFields = { "scene", "key", "seq", "ssmpId", "id", "index", "state", "object", "type", "kind", "flag", "name" };

    public static IEnumerable<string> ReadLines(string path) {
        using var file = File.OpenRead(path);
        using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(file, CompressionMode.Decompress) : file;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    public static Player Load(string file, IEnumerable<string> lines) {
        var player = new Player { File = file, Name = Path.GetFileName(file) };
        foreach (var line in lines) {
            if (line.Length == 0) continue;
            JObject record;
            try {
                using var reader = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None };
                record = JObject.Load(reader);
            } catch (JsonException) {
                continue; // a line cut off by a crash
            }

            if (!DateTime.TryParse((string?) record["t"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)) continue;
            if ((string?) record["player"] is { Length: > 0 } name) player.Name = name;
            player.Records.Add(((time.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds, record));
        }

        player.Records.Sort((a, b) => a.t.CompareTo(b.t));
        return player;
    }

    public static Result Merge(IReadOnlyList<Player> players, Options? options = null) {
        options ??= new Options();
        var result = new Result();
        result.Players.AddRange(players);
        foreach (var group in players.GroupBy(p => p.Name).Where(g => g.Count() > 1)) {
            var n = 1;
            foreach (var p in group) p.Name = $"{p.Name}#{n++}";
        }

        Align(players);
        foreach (var p in players)
        foreach (var (t, record) in p.Records)
            if ((string?) record["k"] == "mark") result.Marks.Add((t + p.Offset, p.Name, record));
        result.Marks.Sort((a, b) => a.t.CompareTo(b.t));

        for (var i = 0; i < players.Count; i++)
        for (var j = 0; j < players.Count; j++) {
            if (i == j) continue;
            MissingEvents(players[i], players[j], options, result);
            PlayerPositions(players[i], players[j], options, result);
            if (i < j) Entities(players[i], players[j], options, result);
        }

        result.Differences.Sort((a, b) => a.T.CompareTo(b.T));
        return result;
    }

    // Clock ---------------------------------------------------------------------------------------------------------

    private static Dictionary<string, double> UniqueEvents(Player p, bool sent) {
        var seen = new Dictionary<string, double>();
        var twice = new HashSet<string>();
        foreach (var (t, record) in p.Records) {
            if (EventKey(record, sent) is not { } key) continue;
            if (seen.ContainsKey(key)) twice.Add(key);
            else seen[key] = t;
        }

        foreach (var key in twice) seen.Remove(key);
        return seen;
    }

    /// <summary>"family|field=value|..." of a send or receive event, null for other records.</summary>
    private static string? EventKey(JObject record, bool sent) {
        if ((string?) record["k"] != "event" || record["data"] is not JObject data || (string?) data["event"] is not { } name) return null;
        var cut = name.LastIndexOf('_');
        if (cut <= 0) return null;
        var suffix = name.Substring(cut + 1);
        if (sent ? suffix != "sent" : !ReceiveSuffixes.Contains(suffix)) return null;
        var fields = KeyFields.Where(f => data[f] is JValue v && v.Type != JTokenType.Null)
            // Copies of an object are called "(Clone)" on the other side.
            .Select(f => f + "=" + data[f]!.ToString().Replace("(Clone)", ""));
        return name.Substring(0, cut) + "|" + string.Join("|", fields);
    }

    /// <summary>Median of (receive time - send time) for events from one player to another, with the count.</summary>
    private static (double delta, int count)? Delta(Player from, Player to) {
        var sent = UniqueEvents(from, true);
        var received = UniqueEvents(to, false);
        var deltas = sent.Where(s => received.ContainsKey(s.Key)).Select(s => received[s.Key] - s.Value).OrderBy(d => d).ToList();
        return deltas.Count == 0 ? null : (deltas[deltas.Count / 2], deltas.Count);
    }

    private static double HalfRtt(Player p) {
        var values = p.Records.Select(r => r.record["data"] is JObject d && (string?) d["event"] == "net_stats" && (string?) d["role"] != "server"
            ? (double?) d["rtt"] : null).Where(v => v != null).Select(v => v!.Value).OrderBy(v => v).ToList();
        return values.Count == 0 ? 0.05 : values[values.Count / 2] / 2000.0;
    }

    private static void Align(IReadOnlyList<Player> players) {
        if (players.Count < 2) return;
        var done = new List<Player> { players[0] };
        var open = players.Skip(1).ToList();
        while (open.Count > 0) {
            (Player other, Player via, double offset, int count, string source)? best = null;
            foreach (var other in open)
            foreach (var via in done) {
                var forward = Delta(via, other);
                var back = Delta(other, via);
                double offsetToVia;
                string source;
                if (forward != null && back != null) {
                    // forward = latency + (other - via), back = latency - (other - via)
                    offsetToVia = -(forward.Value.delta - back.Value.delta) / 2;
                    source = "events both ways";
                } else if (forward != null) {
                    offsetToVia = -(forward.Value.delta - HalfRtt(other));
                    source = "events one way";
                } else if (back != null) {
                    offsetToVia = back.Value.delta - HalfRtt(other);
                    source = "events one way";
                } else {
                    continue;
                }

                var count = (forward?.count ?? 0) + (back?.count ?? 0);
                if (best == null || count > best.Value.count) best = (other, via, via.Offset + offsetToVia, count, $"{count} {source} with {via.Name}");
            }

            if (best == null) {
                foreach (var p in open) p.OffsetSource = "PC clock only (no shared events)";
                return;
            }

            best.Value.other.Offset = best.Value.offset;
            best.Value.other.OffsetSource = best.Value.source;
            done.Add(best.Value.other);
            open.Remove(best.Value.other);
        }
    }

    // Differences -----------------------------------------------------------------------------------------------------

    private static List<(double t, JObject record)> Samples(Player p, string kind) =>
        p.Records.Where(r => (string?) r.record["k"] == kind).Select(r => (r.t + p.Offset, r.record)).ToList();

    private static JObject? Nearest(List<(double t, JObject record)> samples, double t, double gap) {
        int lo = 0, hi = samples.Count;
        while (lo < hi) {
            var mid = (lo + hi) / 2;
            if (samples[mid].t < t) lo = mid + 1;
            else hi = mid;
        }

        JObject? best = null;
        var bestGap = gap;
        for (var i = Math.Max(0, lo - 1); i <= lo && i < samples.Count; i++) {
            var d = Math.Abs(samples[i].t - t);
            if (d > bestGap) continue;
            bestGap = d;
            best = samples[i].record;
        }

        return best;
    }

    private static double Distance(JToken a, JToken b) {
        var dx = ((double?) a["x"] ?? 0) - ((double?) b["x"] ?? 0);
        var dy = ((double?) a["y"] ?? 0) - ((double?) b["y"] ?? 0);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static string At(JToken p) => string.Format(CultureInfo.InvariantCulture, "({0:0.0}, {1:0.0})", (double?) p["x"] ?? 0, (double?) p["y"] ?? 0);

    /// <summary>A difference seen in two samples or more in a row becomes one line with its duration.</summary>
    private sealed class Runs {
        private readonly Dictionary<string, Difference> _open = new();
        private readonly List<Difference> _result;
        public Runs(List<Difference> result) => _result = result;

        public void Add(string id, double t, string kind, string text) {
            if (_open.TryGetValue(id, out var d) && t - d.Until <= 5) {
                d.Until = t;
                d.Samples++;
                if (d.Samples == 2) _result.Add(d);
                return;
            }

            _open[id] = new Difference { T = t, Until = t, Kind = kind, Text = text };
        }

        public void Clear(string id) => _open.Remove(id);
    }

    private static void PlayerPositions(Player seen, Player viewer, Options o, Result result) {
        var own = Samples(seen, "sample");
        var runs = new Runs(result.Differences);
        foreach (var (t, record) in Samples(viewer, "sample")) {
            var view = (record["players"] as JArray)?.FirstOrDefault(p => (string?) p["name"] == seen.Name);
            var mine = Nearest(own, t, o.SampleGap);
            if (view == null || mine?["hero"] is not JObject hero || view["x"] == null) continue;
            if ((string?) record["scene"] != (string?) mine["scene"] || (bool?) view["inScene"] != true) continue;
            var d = Distance(view, hero);
            if (d <= o.Distance * 2) runs.Clear(seen.Name);
            else runs.Add(seen.Name, t, "player-position", $"{viewer.Name} sees {seen.Name} at {At(view)}, {seen.Name} is at {At(hero)} in {(string?) mine["scene"]}");
        }
    }

    private static void Entities(Player a, Player b, Options o, Result result) {
        var other = Samples(b, "entities");
        var runs = new Runs(result.Differences);
        foreach (var (t, record) in Samples(a, "entities")) {
            var match = Nearest(other, t, o.SampleGap);
            if (match == null || (string?) match["scene"] != (string?) record["scene"]) continue;
            var theirs = ById(match);
            var mine = ById(record);
            var scene = (string?) record["scene"];
            foreach (var id in mine.Keys.Union(theirs.Keys)) {
                var key = scene + "#" + id;
                mine.TryGetValue(id, out var x);
                theirs.TryGetValue(id, out var y);
                var label = $"entity {id} {(string?) (x ?? y)!["name"]} in {scene}";
                var onA = x != null && (bool?) x["active"] != false;
                var onB = y != null && (bool?) y["active"] != false;
                if (onA != onB) {
                    runs.Add(key + "p", t, "entity-missing", $"{label}: there for {(onA ? a.Name : b.Name)}, not for {(onA ? b.Name : a.Name)}");
                    continue;
                }

                runs.Clear(key + "p");
                if (!onA) continue;
                if (Distance(x!, y!) <= o.Distance) runs.Clear(key + "d");
                else runs.Add(key + "d", t, "entity-position", $"{label}: {a.Name} {At(x!)}, {b.Name} {At(y!)}");
                var hx = (int?) x!["hp"];
                var hy = (int?) y!["hp"];
                if (hx == hy) runs.Clear(key + "h");
                else runs.Add(key + "h", t, "entity-hp", $"{label}: hp {hx} for {a.Name}, {hy} for {b.Name}");
            }
        }
    }

    private static Dictionary<int, JObject> ById(JObject record) {
        var map = new Dictionary<int, JObject>();
        foreach (var e in record["list"] as JArray ?? new JArray())
            if (e is JObject o && (int?) o["id"] is { } id) map[id] = o;
        return map;
    }

    /// <summary>Events sent by one player that the other, being in the same room, never logged. Only event families the
    /// other did receive from somebody at least once are judged.</summary>
    private static void MissingEvents(Player from, Player to, Options o, Result result) {
        var received = new Dictionary<string, List<double>>();
        var families = new HashSet<string>();
        foreach (var (t, record) in to.Records) {
            if (EventKey(record, false) is not { } key) continue;
            families.Add(key.Substring(0, key.IndexOf('|')));
            if (!received.TryGetValue(key, out var list)) received[key] = list = new List<double>();
            list.Add(t + to.Offset);
        }

        if (families.Count == 0) return;
        var there = Samples(to, "sample");
        foreach (var (t, record) in from.Records) {
            if (EventKey(record, true) is not { } key || record["data"] is not JObject data) continue;
            var family = key.Substring(0, key.IndexOf('|'));
            if (!families.Contains(family)) continue;
            var at = t + from.Offset;
            var scene = (string?) data["scene"] ?? (string?) record["scene"];
            var sample = Nearest(there, at, 2);
            if (sample == null || scene == null || (string?) sample["scene"] != scene) continue;
            if (at > to.Records[to.Records.Count - 1].t + to.Offset - o.EventWindow) continue;
            if (received.TryGetValue(key, out var times) && times.Any(x => x >= at - 1 && x <= at + o.EventWindow)) continue;
            result.Differences.Add(new Difference { T = at, Until = at, Kind = "missing-event", Text = $"{from.Name} sent {key.Replace("|", " ")}; {to.Name} (same room) has no matching receive" });
        }
    }

    // Output ----------------------------------------------------------------------------------------------------------

    public static string Clock(double t) => DateTime.UnixEpoch.AddSeconds(t).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>The readable timeline: marks, rooms, deaths, errors and differences in time order.</summary>
    public static IEnumerable<string> Report(Result r) {
        yield return "Times are UTC on the clock of the first file.";
        foreach (var p in r.Players)
            yield return string.Format(CultureInfo.InvariantCulture, "player {0}: {1} records, clock {2:+0.000;-0.000;0.000} s ({3}), file {4}",
                p.Name, p.Records.Count, p.Offset, p.OffsetSource, Path.GetFileName(p.File));
        yield return $"marks: {r.Marks.Count}, differences: {r.Differences.Count}" +
                     string.Concat(r.Differences.GroupBy(d => d.Kind).Select(g => $", {g.Key} {g.Count()}"));
        yield return "";

        var lines = new List<(double t, string text)>();
        foreach (var p in r.Players)
        foreach (var (raw, record) in p.Records) {
            var t = raw + p.Offset;
            var text = (string?) record["k"] switch {
                "mark" => $"MARK by {p.Name} in {(string?) record["scene"]} at {(record["hero"] is JObject h ? At(h) : "?")}; nearby: " +
                          string.Join(", ", (record["enemies"] as JArray ?? new JArray()).Select(e => $"{(string?) e["name"]} {At(e)} hp {(int?) e["hp"]}")),
                "scene" => $"{p.Name} enters {(string?) record["scene"]}",
                "error" => $"ERROR {p.Name}: {(string?) record["text"]}",
                "death" => $"{p.Name} died in {(string?) record["scene"]}",
                _ => null
            };
            if (text != null) lines.Add((t, text));
        }

        lines.AddRange(r.Differences.Select(d => (d.T, $"DIFF {d.Kind}: {d.Text}" + (d.Until > d.T ? string.Format(CultureInfo.InvariantCulture, " (for {0:0} s)", d.Until - d.T) : ""))));
        foreach (var (t, text) in lines.OrderBy(l => l.t)) yield return Clock(t) + "  " + text;
    }

    /// <summary>All records of all players as JSON lines, in time order, with "who" and the aligned time.</summary>
    public static IEnumerable<string> Merged(Result r) =>
        r.Players.SelectMany(p => p.Records.Select(x => (t: x.t + p.Offset, p.Name, x.record))).OrderBy(x => x.t).Select(x => {
            var o = new JObject { ["at"] = Clock(x.t), ["who"] = x.Name };
            foreach (var property in x.record.Properties()) o[property.Name] = property.Value.DeepClone();
            return o.ToString(Formatting.None);
        });
}
