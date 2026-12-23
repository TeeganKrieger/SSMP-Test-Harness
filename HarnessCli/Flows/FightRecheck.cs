using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static HarnessCli.Flows.FightRules;

namespace HarnessCli.Flows;

/// <summary>
/// `harness fight-batch --recheck DIR`: the rules about a boss that stands still, applied to what an earlier run saw (steps.json). Nothing is run and nothing is
/// written to the ledger: it lists what would change.
/// </summary>
internal static class FightRecheck {
    internal sealed record Look(double At, string Label, Boss Boss);

    /// <summary>The looks in a step's evidence: "HH:mm:ss label: [host, client]" and "HH:mm:ss NAME alone: hp N, STATE at x,y".</summary>
    internal static List<Look> Looks(Step? step) {
        var looks = new List<Look>();
        foreach (var line in step?.Evidence ?? []) {
            if (line.Length < 10 || !TimeSpan.TryParse(line[..8], CultureInfo.InvariantCulture, out var time)) continue;
            var rest = line[9..];
            if (Regex.Match(rest, @"^\S+ alone: hp (-?\d+), (.*) at (-?[\d.]+),(-?[\d.]+)$") is { Success: true } m) {
                var hp = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                looks.Add(new(time.TotalSeconds, "alone", new Boss(true, hp > 0, hp, 0, double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                    double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture), m.Groups[2].Value, null, 1)));
            } else if (rest.IndexOf(": [{", StringComparison.Ordinal) is > 0 and var at) {
                var sides = JsonSerializer.Deserialize<List<Side>>(rest[(at + 2)..])!;
                looks.Add(new(time.TotalSeconds, rest[..at], Real(sides[0], sides[1])));
            }
        }

        return looks;
    }

    /// <summary>Host and client of a run: the order of the two games in every look.</summary>
    internal static (string? host, string? client) Names(IReadOnlyDictionary<string, Step> steps) {
        foreach (var line in steps.Values.SelectMany(s => s.Evidence))
            if (line.IndexOf(": [{", StringComparison.Ordinal) is > 0 and var at) {
                var sides = JsonSerializer.Deserialize<List<Side>>(line[(at + 2)..])!;
                return (sides[0].Name, sides[1].Name);
            }

        return (null, null);
    }

    private static string? StillLongEnough(IReadOnlyList<Look> looks) =>
        looks.Count > 1 && looks[^1].At - looks[0].At >= StillSeconds ? StillState(looks.Select(l => l.Boss).ToList()) : null;

    public static Dictionary<string, Step> Apply(IReadOnlyDictionary<string, Step> steps) {
        var result = steps.ToDictionary(s => s.Key, s => s.Value);

        // the watch of the fight step: a boss that stood still there never fought (that run did not try to wake it)
        if (StillLongEnough(Looks(steps.GetValueOrDefault("fight")).Where(l => l.Label.StartsWith("watch", StringComparison.Ordinal)).ToList()) is { } asleep) {
            foreach (var name in FightBatch.Columns.Where(result.ContainsKey)) result[name] = NeverWoke(asleep);
            return result;
        }

        var death = Looks(steps.GetValueOrDefault("death"));
        var back = death.FindLastIndex(l => l.Label.EndsWith(" back", StringComparison.Ordinal));
        var takeover = Looks(steps.GetValueOrDefault("takeover")).TakeWhile(l => !l.Label.EndsWith(" back", StringComparison.Ordinal)).ToList();
        // from the return after the last death to the end of the takeover watch; moving before that death
        if (back > 0 && !Frozen(death.Take(back).Select(l => l.Boss).ToList()) && StillLongEnough(death.Skip(back).Concat(takeover).ToList()) is { } stuck) {
            var victim = death[back].Label[..^5];
            result["death"] = Bad(StoodStill($"after {victim} died and returned", stuck));
            if (result.ContainsKey("takeover")) result["takeover"] = Skip($"the boss stood still before the host left (state '{stuck}')");
        } else if (result.GetValueOrDefault("takeover") is { Status: Fail } t && t.Note == "the boss stands still after the host left" &&
                   StillState(takeover.Where(l => l.Label == "alone").Select(l => l.Boss).ToList()) is { } state)
            result["takeover"] = Bad($"{t.Note} (state '{state}')");

        return result;
    }

    public static async Task<int> Run(string dir, Args a) {
        var summary = Path.Combine(dir, "summary.json");
        if (!File.Exists(summary)) throw new CliError($"--recheck: no {summary}");
        var track = BossLedger.Reader(a);
        var text = new StringBuilder($"# Recheck of {dir}\n\n| boss | check | run said | rules say now | ledger now | note |\n|---|---|---|---|---|---|\n");
        var count = 0;
        foreach (var row in JsonSerializer.Deserialize<List<FightBatch.Row>>(File.ReadAllText(summary))!) {
            var file = Path.Combine(dir, row.Boss, "steps.json");
            var steps = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, Step>>(File.ReadAllText(file))! : row.Steps;
            var (host, client) = Names(steps);
            var was = FightBatch.LedgerEntries(new FightBatch.Row { Boss = row.Boss, Steps = steps }, Path.Combine(dir, row.Boss), host, client).ToDictionary(e => e.Check);
            var checkedSteps = Apply(steps);
            var now = FightBatch.LedgerEntries(new FightBatch.Row { Boss = row.Boss, Steps = checkedSteps }, Path.Combine(dir, row.Boss), host, client).ToDictionary(e => e.Check);
            var current = track == null || was.Count == 0 ? new() : await track.Now(row.Boss);
            foreach (var check in FightBatch.Columns.Where(was.ContainsKey)) {
                var (old, entry) = (was[check], now.GetValueOrDefault(check));
                if (entry != null && entry.Status == old.Status && entry.Note == old.Note) continue;
                count++;
                var note = entry?.Note ?? checkedSteps.GetValueOrDefault(check)?.Note ?? "";
                text.Append($"| {row.Boss} | {check} | {old.Status} | {entry?.Status ?? "untested"} | {current.GetValueOrDefault(check, "?")} | {Hx.Md(BossLedger.Plain(note))} |\n");
            }
        }

        text.Append($"\n{count} entries would change. The ledger was not written.\n");
        Console.Write(text.ToString());
        if (a.Option("out") is { } output) File.WriteAllText(output, text.ToString());
        return 0;
    }
}
