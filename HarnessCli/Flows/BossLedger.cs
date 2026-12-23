using System.Diagnostics;
using System.Text.RegularExpressions;

namespace HarnessCli.Flows;

/// <summary>--ledger: the results of a batch go into the working ledger (tools/status-report/track.py set bosses ...).</summary>
internal sealed class BossLedger(string track, string by, string kit) {
    /// <summary>Coverage: "partly" because only part was looked at, not because something is wrong.</summary>
    internal sealed record Entry(string Check, string Status, string Note, string Src, bool Coverage = false);

    private const string DefaultTrack = "/srv/workspace/repos/SSMP/tools/status-report/track.py";

    public static BossLedger? From(Args a) {
        if (!a.Flag("ledger")) return null;
        var by = a.Option("by") ?? throw new UsageException("--ledger needs --by A|B|C|D|main");
        var track = a.Option("track") ?? DefaultTrack;
        if (!File.Exists(track)) throw new CliError($"--ledger: {track} not found (--track PATH)");
        return new BossLedger(track, by, a.Option("kit") ?? "");
    }

    /// <summary>For --recheck: reads the ledger only. Null when track.py is not there.</summary>
    public static BossLedger? Reader(Args a) => File.Exists(a.Option("track") ?? DefaultTrack) ? new BossLedger(a.Option("track") ?? DefaultTrack, "", "") : null;

    public async Task<Dictionary<string, string>> Now(string boss) => await Track("show", "bosses", boss) is (true, var show) ? Current(show) : new();

    /// <summary>At most 110 characters and no internal names, as track.py asks. A longer note loses whole parts, never half of one.</summary>
    internal static string Plain(string note) {
        note = Regex.Replace(note.Replace("FSM", "state machine"), "_+", " ");
        if (note.Length <= 110) return note;
        var head = note[..111];
        var at = new[] { "; ", " (", ", " }.Max(mark => head.LastIndexOf(mark, StringComparison.Ordinal));
        if (at <= 30) at = head.LastIndexOf(' ');
        return at > 0 ? note[..at].TrimEnd(' ', ',', ';', ':') : note[..110];
    }

    /// <summary>
    /// A newer "ok" of the few things this looks at does not wipe out a fault somebody saw; a "partly" that only says "not all of it was seen" replaces no result at all.
    /// </summary>
    internal static bool MayWrite(string? current, string status, bool coverage = false) =>
        !(status == "ok" && current is "broken" or "partly") && !(coverage && current is "ok" or "broken" or "partly");

    /// <summary>check -> status from the output of `track.py show`.</summary>
    internal static Dictionary<string, string> Current(string show) =>
        Regex.Matches(show, @"^\s+(ok|partly|fixed|broken|untested|na)\s+(\w+)", RegexOptions.Multiline).ToDictionary(m => m.Groups[2].Value, m => m.Groups[1].Value);

    public async Task Write(string boss, List<Entry> entries) {
        if (entries.Count == 0) return;
        var (ok, show) = await Track("show", "bosses", boss);
        if (!ok) {
            Console.WriteLine($"ledger: {boss} not written: {show.Trim()}");
            return;
        }

        var current = Current(show);
        foreach (var e in entries) {
            var was = current.GetValueOrDefault(e.Check);
            if (!MayWrite(was, e.Status, e.Coverage)) {
                Console.WriteLine($"ledger: {boss} {e.Check} stays {was} (this run: {e.Status}, {e.Note}; {e.Src}); set it by hand if it should change");
                continue;
            }

            var args = new List<string> { "set", "bosses", boss, e.Check, e.Status, Plain(e.Note), "--src", e.Src, "--by", by };
            if (kit.Length > 0) args.AddRange(["--kit", kit]);
            var (done, output) = await Track(args.ToArray());
            Console.WriteLine($"ledger: {(done ? output.Trim() : $"{boss} {e.Check} not written: {output.Trim()}")}");
        }
    }

    private async Task<(bool, string)> Track(params string[] args) {
        var info = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(track);
        foreach (var x in args) info.ArgumentList.Add(x);
        try {
            using var p = Process.Start(info)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode == 0, p.ExitCode == 0 ? await output : await error);
        } catch (System.ComponentModel.Win32Exception e) {
            return (false, e.Message);
        }
    }
}
