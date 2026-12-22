using System.Text;
using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>Cost of the watch itself: calls per command with their round-trip times (the game's main thread answers each of them).</summary>
internal sealed class CallStats {
    private readonly Dictionary<string, List<double>> _ms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int n, double total)> _totals = new(StringComparer.Ordinal);
    public int Failures;
    /// <summary>"instance command" -> reason, for commands the plugin does not have: that check is skipped.</summary>
    public readonly Dictionary<string, string> Unsupported = new(StringComparer.Ordinal);

    public void Add(string command, double ms) {
        if (!_ms.TryGetValue(command, out var l)) _ms[command] = l = new List<double>();
        l.Add(ms);
        if (l.Count > 5000) l.RemoveRange(0, 2500);
        var (n, total) = _totals.GetValueOrDefault(command);
        _totals[command] = (n + 1, total + ms);
    }

    public IEnumerable<(string command, int n, double avg, double p95, double max, double totalSec)> Rows() =>
        _totals.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => {
            var s = _ms[kv.Key].OrderBy(x => x).ToList();
            return (kv.Key, kv.Value.n, kv.Value.total / kv.Value.n, s[Math.Min(s.Count - 1, (int) (s.Count * 0.95))], s[^1], kv.Value.total / 1000.0);
        });

    public double TotalSec => _totals.Values.Sum(v => v.total) / 1000.0;
    public double Avg(string command) => _totals.TryGetValue(command, out var v) && v.n > 0 ? v.total / v.n : 0;
}

internal sealed record MarkRecord(double T, DateTime At, string Text, string File);

/// <summary>The plain-language final report (markdown + json) of a watch run.</summary>
internal static class WatchSummary {
    internal static string Clock(DateTime start, double t) => start.AddSeconds(t).ToLocalTime().ToString("HH:mm:ss");

    internal static string Dur(double sec) => sec < 90 ? $"{sec:0}s" : sec < 5400 ? $"{sec / 60:0.#} min" : $"{sec / 3600:0.#} h";

    private static string Label(string cat) => cat switch {
        "death" => "died on one side only (death not synced)",
        "presence" => "there on one side only",
        "arena" => "arena differs (doors, battle progress, corpse)",
        "dying" => "special death sequence on one side only",
        "hp" => "hit points differ",
        "position" => "position differs",
        "worldflag" => "world flag differs",
        "worlditem" => "world scene item differs",
        "fps" => "frame rate low",
        "hang" => "game slow or not answering",
        "effect" => "effect sent by the scene host, not replayed on the other side",
        "shake" => "camera shake on one side only",
        "title" => "boss title shown on one side only",
        "reward" => "boss reward sent, not granted on the other side",
        "exception" => "error in the game log",
        "hit-dropped" => "hit from the other player dropped",
        "disconnect" => "player disconnected",
        "connection" => "instance connection",
        "boss-defeat" => "boss defeat flag shared",
        "revive" => "enemy revived (by design, sync checked)",
        _ when cat.StartsWith("event:") => "mod event " + cat[6..],
        _ when cat.StartsWith("pair-info:") => "unpaired event (rate limiting, not a problem by itself)",
        _ => cat
    };

    private static string Line(FindingBook.Group g, DateTime start, WatchEngine e) {
        var sb = new StringBuilder("- ");
        var subject = g.Category == "exception" ? $"[{g.Type}] {g.Scene}" : g.Category is "worldflag" or "worlditem" ? "" : $"**{g.Type}**{(g.Scene.Length > 0 ? " in " + g.Scene : "")}";
        sb.Append(subject.Length > 0 ? subject + ": " : "").Append(Label(g.Category));
        var n = g.Occurrences > 0 ? g.Occurrences : g.Certain + g.Look;
        sb.Append($" - {n}x");
        if (g.Ids.Count > 1) sb.Append($", {g.Ids.Count} different");
        if (g.Certain > 0 && g.Look > 0) sb.Append($" ({g.Certain} certain, {g.Look} worth a look)");
        if (g.Resolved > 0) sb.Append($", {g.Resolved} cleared again");
        if (g.Preexisting > 0) sb.Append($", {g.Preexisting} already there when the watch began");
        if (g.First < double.MaxValue) sb.Append($", first {Clock(start, g.First)}, last {Clock(start, g.Last)}");
        if (g.MaxDuration > 0) sb.Append($", longest {Dur(g.MaxDuration)}");
        var key = $"{g.Category}:{g.Type}";
        if (e.Events.Pairs.Stats.TryGetValue(key, out var s) && s.A + s.B > 0) sb.Append($" (of {s.A + s.B} seen on either side, {s.Matched} paired)");
        if (g.Hint.Length > 0) sb.Append($". Note: {g.Hint}");
        foreach (var ex in g.Examples.Take(2)) sb.Append($"\n    e.g. {Hx.Trunc(ex, 220)}");
        return sb.ToString();
    }

    private static string StateName(Gate g) => g switch {
        Gate.Ready => "comparing", Gate.Settling => "settling after scene entry", Gate.Apart => "players apart", Gate.Busy => "transition/pause", _ => "a game not answering"
    };

    internal static (string md, JsonObject json) Build(WatchEngine e, DateTime start, double endT, CallStats calls, IReadOnlyList<MarkRecord> marks, string runDir, string reason) {
        var cfg = e.Cfg;
        var sb = new StringBuilder();
        var all = e.Book.Groups.Values.ToList();
        var certain = all.Where(g => g.Level == Level.Certain).OrderBy(g => g.First).ToList();
        var look = all.Where(g => g.Level == Level.Look).OrderBy(g => g.First).ToList();
        var info = all.Where(g => g.Level < Level.Look).OrderBy(g => g.Category, StringComparer.Ordinal).ThenBy(g => g.Type, StringComparer.Ordinal).ToList();
        var ready = e.TimeByGate.GetValueOrDefault(Gate.Ready);

        sb.AppendLine($"# Live sync watch: {e.Host} (host) and {e.Client} (client)");
        sb.AppendLine();
        sb.AppendLine($"Watched {Dur(endT)} from {start.ToLocalTime():yyyy-MM-dd HH:mm:ss} to {start.AddSeconds(endT).ToLocalTime():HH:mm:ss} ({reason}). Read-only: nothing in the games, saves or settings was changed.");
        sb.AppendLine();
        sb.AppendLine("## Verdict");
        sb.AppendLine();
        if (certain.Count == 0 && look.Count == 0)
            sb.AppendLine(ready < 30 ? $"Nothing was compared for long enough to say anything: the two players were together in one scene for only {Dur(ready)}." : $"No sync problems found in {Dur(ready)} of comparison.");
        else
            sb.AppendLine($"{certain.Count} certain problem group(s), {look.Count} group(s) worth a look. Certain = the difference lasted well beyond network delay and does not look like normal movement; worth a look = it lasted, but can have a harmless cause (see the note per line).");
        sb.AppendLine();

        void Section(string title, List<FindingBook.Group> groups, string? intro = null) {
            sb.AppendLine($"## {title}");
            sb.AppendLine();
            if (intro != null) { sb.AppendLine(intro); sb.AppendLine(); }
            if (groups.Count == 0) sb.AppendLine("None.");
            foreach (var g in groups) sb.AppendLine(Line(g, start, e));
            sb.AppendLine();
        }

        Section("Certain problems", certain);
        Section("Worth a look", look);

        sb.AppendLine("## What was compared");
        sb.AppendLine();
        sb.AppendLine($"- Polls: {e.Polls} (every {cfg.PollSec:0.#} s). Time by state: {string.Join(", ", e.TimeByGate.OrderByDescending(kv => kv.Value).Select(kv => $"{StateName(kv.Key)} {Dur(kv.Value)}"))}.");
        sb.AppendLine($"- Entities: {e.EntitySamples} samples of both players' enemy lists in the same scene; {e.DistinctEntities.Count} different enemies were compared (presence, alive/dead, hp, position), {e.EntityPairsCompared} comparisons in all.{(e.MaxUnregistered > 0 ? $" Up to {e.MaxUnregistered} enemy objects per scene have no SSMP id and cannot be compared (not synced)." : "")}");
        if (e.ReadySecondsByScene.Count > 0) sb.AppendLine($"- Scenes compared (time compared): {string.Join(", ", e.ReadySecondsByScene.OrderByDescending(kv => kv.Value).Take(15).Select(kv => $"{kv.Key} {Dur(kv.Value)}"))}{(e.ReadySecondsByScene.Count > 15 ? ", ..." : "")}.");
        sb.AppendLine($"- World flags: {e.WorldChecks} checks of {e.WorldKeysCompared} shared PlayerData keys{(e.ItemKeysCompared > 0 ? $" and up to {e.ItemKeysCompared} shared scene items of the current scene" : "")} (personal data such as collectibles, abilities, quests and map is not compared, on purpose).");
        sb.AppendLine($"- Events read from both games: {e.Events.SeenByName.Values.Sum()}. Pairs checked: {(e.Events.Pairs.Stats.Count == 0 ? "none seen" : string.Join(", ", e.Events.Pairs.Stats.GroupBy(kv => kv.Key[..kv.Key.IndexOf(':')]).Select(g => $"{g.Key} {g.Sum(x => x.Value.A + x.Value.B)} seen / {g.Sum(x => x.Value.Matched)} paired")))}.");
        if (e.Events.ReplayOutcomes.Count > 0) sb.AppendLine($"- Effect replays on the client: {string.Join(", ", e.Events.ReplayOutcomes.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"))} (skipped_* are decisions of the mod, e.g. not on screen).");
        var tr = e.Transient();
        if (tr.Count > 0) sb.AppendLine($"- Short differences that went away by themselves (network delay, movement) and were NOT reported: {string.Join(", ", tr.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"))}.");
        if (e.Events.Rtt.Count > 0) {
            var r = e.Events.Rtt.OrderBy(x => x).ToList();
            sb.AppendLine($"- Network round trip reported by the mod: median {r[r.Count / 2]:0} ms, 95th percentile {r[Math.Min(r.Count - 1, (int) (r.Count * 0.95))]:0} ms, max {r[^1]:0} ms ({r.Count} reports).");
        }

        foreach (var side in new[] { "host", "client" }) {
            var f = e.FpsSamples[side];
            if (f.Count > 0) sb.AppendLine($"- Frame rate of the {side} ({(side == "host" ? e.Host : e.Client)}): average {f.Average():0}, lowest 5 s window {f.Min():0} fps.");
        }

        if (e.Restarts > 0) sb.AppendLine($"- Game restarts seen: {e.Restarts} (the comparison started again each time).");
        foreach (var kv in calls.Unsupported) sb.AppendLine($"- NOT CHECKED: {kv.Key} ({kv.Value}); that check was skipped.");
        sb.AppendLine();

        Section("Seen, below the reporting thresholds or informational", info, "Counted for completeness; not problems by themselves.");

        sb.AppendLine("## Markers (\"something looked wrong now\")");
        sb.AppendLine();
        if (marks.Count == 0) sb.AppendLine("None.");
        foreach (var m in marks) sb.AppendLine($"- {m.At.ToLocalTime():HH:mm:ss} \"{m.Text}\" - state of both games saved in `{m.File}`");
        sb.AppendLine();

        sb.AppendLine("## Cost of watching");
        sb.AppendLine();
        sb.AppendLine("| command | calls | average ms | 95th % ms | max ms | total s |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");
        foreach (var r in calls.Rows()) sb.AppendLine($"| {r.command} | {r.n} | {r.avg:0} | {r.p95:0} | {r.max:0} | {r.totalSec:0.0} |");
        sb.AppendLine();
        sb.AppendLine($"Round trips in total {calls.TotalSec:0.0} s over {Dur(endT)} = {(endT > 0 ? 100 * calls.TotalSec / endT : 0):0.00} % of wall time for both games together ({calls.Failures} failed calls). A round trip includes waiting for the game's next frame, so this is an upper bound of the game's own cost.");
        sb.AppendLine();
        if (e.Timeline.Count > 0) {
            sb.AppendLine("## Timeline");
            sb.AppendLine();
            foreach (var l in e.Timeline.Take(80)) sb.AppendLine("- " + l);
            if (e.Timeline.Count > 80) sb.AppendLine($"- ... {e.Timeline.Count - 80} more");
            sb.AppendLine();
        }

        sb.AppendLine("## Known false alarms");
        sb.AppendLine();
        sb.AppendLine("- Position and hit points of fast or flying enemies can differ for seconds when a player stands far away or the connection stutters; such lines say \"worth a look\".");
        sb.AppendLine("- Hit points that differ by exactly 2x or 4x are the black thread multiplier or enemy health scaling, not a sync fault.");
        sb.AppendLine("- Camera shakes caused by one player's own hits or damage exist on one side only by design.");
        sb.AppendLine("- A second client running in the background (not focused) can be throttled by the system and show low frame rates.");
        sb.AppendLine("- World scene items are compared from the stored scene data, which a game writes when it leaves a scene; a flag changed seconds ago may show as different for a while.");
        sb.AppendLine($"- Run folder: `{runDir}` (watch.jsonl has every finding with its time).");

        var json = new JsonObject {
            ["host"] = e.Host, ["client"] = e.Client, ["start"] = start.ToString("o"), ["seconds"] = Math.Round(endT, 1), ["stopReason"] = reason,
            ["polls"] = e.Polls, ["entitySamples"] = e.EntitySamples, ["distinctEntities"] = e.DistinctEntities.Count, ["entityComparisons"] = e.EntityPairsCompared,
            ["worldChecks"] = e.WorldChecks, ["worldKeys"] = e.WorldKeysCompared, ["secondsCompared"] = Math.Round(ready, 1),
            ["certain"] = new JsonArray(certain.Select(g => G(g, start)).ToArray()), ["look"] = new JsonArray(look.Select(g => G(g, start)).ToArray()), ["info"] = new JsonArray(info.Select(g => G(g, start)).ToArray()),
            ["transient"] = new JsonObject(tr.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?) JsonValue.Create(kv.Value)))),
            ["markers"] = new JsonArray(marks.Select(m => (JsonNode) new JsonObject { ["at"] = m.At.ToString("o"), ["text"] = m.Text, ["file"] = m.File }).ToArray()),
            ["cost"] = new JsonObject { ["roundTripSeconds"] = Math.Round(calls.TotalSec, 2), ["failedCalls"] = calls.Failures }
        };
        return (sb.ToString(), json);
    }

    private static JsonNode G(FindingBook.Group g, DateTime start) => new JsonObject {
        ["category"] = g.Category, ["type"] = g.Type, ["scene"] = g.Scene, ["level"] = g.Level.ToString(), ["certain"] = g.Certain, ["look"] = g.Look, ["occurrences"] = g.Occurrences,
        ["distinct"] = g.Ids.Count, ["resolved"] = g.Resolved, ["first"] = g.First < double.MaxValue ? start.AddSeconds(g.First).ToString("o") : null, ["last"] = start.AddSeconds(g.Last).ToString("o"),
        ["longestSeconds"] = Math.Round(g.MaxDuration, 1), ["examples"] = new JsonArray(g.Examples.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["hint"] = g.Hint
    };
}
