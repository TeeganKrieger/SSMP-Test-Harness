using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Shared.PlayTest;

namespace HarnessCli;

/// <summary>`harness playtest feedback`: all marks and feedback of several recordings in time order.</summary>
public static class PlayTestFeedback {
    /// <summary>How far another recording's sample may be from the moment.</summary>
    private const double Gap = 2;

    public static int Command(Args a, IReadOnlyList<string> files) {
        if (files.Count == 0) throw new UsageException("playtest feedback needs recording files (.jsonl.gz or .jsonl)");
        var players = new List<Timeline.Player>();
        foreach (var file in files) {
            if (!File.Exists(file)) throw new CliError($"No file '{file}'");
            var player = Timeline.Load(file, Timeline.ReadLines(file));
            if (player.Records.Count == 0) throw new CliError($"'{file}' has no records");
            players.Add(player);
        }

        var result = Timeline.Merge(players);
        var entries = Collect(result);
        if (a.Flag("json")) {
            Console.WriteLine(entries.ToString(Formatting.Indented));
        } else {
            foreach (var p in result.Players.Skip(1)) Console.WriteLine($"clock of {p.Name}: {p.OffsetSource}");
            foreach (var line in Report(entries, TimeZoneInfo.Local)) Console.WriteLine(line);
        }

        return 0;
    }

    /// <summary>One entry per mark (with its feedback, if any was sent), ordered by the time the key was pressed.</summary>
    public static JArray Collect(Timeline.Result result) {
        var entries = new List<(double t, JObject entry)>();
        foreach (var player in result.Players) {
            var sent = new Dictionary<int, (double t, JObject record)>();
            foreach (var (t, record) in player.Records)
                if ((string?) record["k"] == "feedback" && (int?) record["number"] is { } n) sent[n] = (t, record);
            foreach (var (t, mark) in player.Records) {
                if ((string?) mark["k"] != "mark" || (int?) mark["number"] is not { } number) continue;
                var has = sent.TryGetValue(number, out var feedback);
                var at = t + player.Offset;
                var others = new JArray();
                foreach (var other in result.Players.Where(p => p != player)) others.Add(Seen(other, at));
                var entry = new JObject {
                    ["time"] = Utc(at), ["player"] = player.Name, ["number"] = number, ["scene"] = (string?) mark["scene"],
                    ["hero"] = mark["hero"]?.DeepClone(),
                    ["kind"] = has ? feedback.record["kind"]?.DeepClone() : null,
                    ["text"] = has ? feedback.record["text"]?.DeepClone() : null,
                    // "written": when the feedback line was made; "unsent": the game closed with the window still open
                    ["written"] = has ? Utc(feedback.t + player.Offset) : null,
                    ["unsent"] = has && (bool?) feedback.record["sent"] == false,
                    ["enemies"] = mark["enemies"]?.DeepClone() ?? new JArray(),
                    ["mark"] = mark.DeepClone(), ["others"] = others, ["file"] = Path.GetFileName(player.File)
                };
                entries.Add((at, entry));
            }
        }

        return new JArray(entries.OrderBy(e => e.t).Select(e => (object) e.entry).ToArray());
    }

    /// <summary>Where another recording was at that second.</summary>
    private static JObject Seen(Timeline.Player player, double at) {
        var samples = player.Records.Where(r => (string?) r.record["k"] == "sample").Select(r => (r.t + player.Offset, r.record)).ToList();
        var sample = Timeline.Nearest(samples, at, Gap);
        return new JObject {
            ["player"] = player.Name, ["scene"] = (string?) sample?["scene"], ["hero"] = sample?["hero"]?.DeepClone()
        };
    }

    private static string Utc(double t) =>
        DateTime.UnixEpoch.AddSeconds(t).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string At(JToken? p) => p is JObject o
        ? string.Format(CultureInfo.InvariantCulture, "({0:0.0}, {1:0.0})", (double?) o["x"] ?? 0, (double?) o["y"] ?? 0)
        : "no position";

    public static IEnumerable<string> Report(JArray entries, TimeZoneInfo zone) {
        yield return $"{entries.Count(e => (string?) e["written"] != null)} feedback, {entries.Count(e => (string?) e["written"] == null)} marks without text";
        foreach (var e in entries) {
            var utc = DateTime.Parse(e["time"]!.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
            yield return "";
            yield return string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss} UTC ({1:HH:mm:ss} local)  {2}  mark {3}  {4} {5}",
                utc, local, (string?) e["player"], (int?) e["number"], (string?) e["scene"], At(e["hero"]));
            if ((string?) e["written"] == null) {
                yield return "  (mark without text)";
            } else {
                yield return $"  [{(string?) e["kind"] ?? "no kind"}]" + ((bool?) e["unsent"] == true ? "  (not sent: still open when the game closed)" : "");
                foreach (var line in ((string?) e["text"] ?? "").Split('\n')) yield return "  | " + line;
            }

            foreach (var o in (JArray) e["others"]!)
                yield return "  " + (string?) o["player"] + ": " +
                             ((string?) o["scene"] is { } scene ? $"{scene} {At(o["hero"])}" : "no recording at that moment");
            var enemies = (JArray) e["enemies"]!;
            if (enemies.Count > 0)
                yield return "  nearby: " + string.Join(", ", enemies.Take(5).Select(x => $"{(string?) x["name"]} {At(x)} hp {(int?) x["hp"]}")) +
                             (enemies.Count > 5 ? $" and {enemies.Count - 5} more" : "");
        }
    }
}
