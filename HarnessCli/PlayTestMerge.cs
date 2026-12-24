using SSMPTestHarness.Shared.PlayTest;

namespace HarnessCli;

/// <summary>`harness playtest-merge`: one timeline with the differences from several players' recordings.</summary>
public static class PlayTestMerge {
    public static int Command(Args a) {
        var files = a.Positional;
        if (files.Count == 0) throw new UsageException("playtest-merge needs the players' recording files (.jsonl.gz or .jsonl)");
        var options = new Timeline.Options();
        if (a.Option("distance") is { } distance) options.Distance = double.Parse(distance, System.Globalization.CultureInfo.InvariantCulture);
        var players = new List<Timeline.Player>();
        foreach (var file in files) {
            if (!File.Exists(file)) throw new CliError($"No file '{file}'");
            var player = Timeline.Load(file, Timeline.ReadLines(file));
            if (player.Records.Count == 0) throw new CliError($"'{file}' has no records");
            players.Add(player);
        }

        var result = Timeline.Merge(players, options);
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"playtest-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(dir);
        var timeline = Path.Combine(dir, "timeline.txt");
        File.WriteAllLines(timeline, Timeline.Report(result));
        File.WriteAllLines(Path.Combine(dir, "merged.jsonl"), Timeline.Merged(result));
        foreach (var line in Timeline.Report(result).TakeWhile(l => l.Length > 0)) Console.WriteLine(line);
        Console.WriteLine($"timeline: {timeline}");
        return 0;
    }
}
