using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>`harness sound-check`: log what two games play (plugin sound/record + sound/read) and compare (<see cref="SoundCompare"/>).</summary>
internal static class SoundCheck {
    private const string Usage = "usage: harness sound-check --host INSTANCE --client INSTANCE --seconds N [--mark LABEL] [--rtt MS] [--out DIR]\n" +
                                 "       harness sound-check --replay DIR [--mark LABEL] [--rtt MS]";
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };
    private static readonly string[] Files = ["host", "client"];

    public static async Task<int> Command(Args a) {
        var cfg = Config(a);
        var label = a.Option("mark") ?? "sound";
        if (a.Option("replay") is { } old) return Print(Judge(old, label, cfg), old, label);
        var host = a.Option("host") ?? throw new UsageException(Usage);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        if (!double.TryParse(a.Option("seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0) throw new UsageException(Usage);
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"sound-{DateTime.Now:yyyyMMdd-HHmmss}");
        await using var backend = await Program.BackendFor(a);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        await using var recorder = await SoundRecorder.Start(backend, host, client, dir, cfg);
        if (recorder.Error != null) {
            Console.Error.WriteLine($"sound-check: {recorder.Error}");
            return 2;
        }

        try {
            await Task.Delay(TimeSpan.FromSeconds(seconds), cts.Token);
        } catch (OperationCanceledException) {
            // ctrl-c: what is there is judged
        }

        return Print(await recorder.Finish(label), dir, label);
    }

    private static SoundConfig Config(Args a) {
        var cfg = new SoundConfig();
        if (double.TryParse(a.Option("rtt"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rtt) && rtt >= 0) cfg.TolSec = 0.3 + rtt / 1000;
        return cfg;
    }

    private static int Print(SoundResult r, string dir, string label) {
        Console.WriteLine($"sound-check {label}: {r.Verdict}");
        foreach (var n in r.Notes.Take(10)) Console.WriteLine($"  note: {n}");
        Console.WriteLine($"  {Hx.F(Math.Round(r.SecondsBoth))} s compared, {r.Judged} sounds judged; left out: {r.Personal} of a player or UI, {r.AtPlayer} at the own hero, {r.OutOfEarshot} out of the other's earshot");
        Console.WriteLine($"  {Path.Combine(dir, "verdict.md")}");
        return r.ExitCode;
    }

    internal static void Write(string file, IEnumerable<SoundEvent> events) {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var w = new StreamWriter(new GZipStream(File.Create(file), CompressionLevel.Optimal));
        foreach (var e in events) w.WriteLine(JsonSerializer.Serialize(e, Options));
    }

    private static List<SoundEvent> Read(string file) {
        if (!File.Exists(file)) throw new UsageException($"sound-check: {file} not found");
        using var r = new StreamReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress));
        var res = new List<SoundEvent>();
        while (r.ReadLine() is { } line)
            if (line.Length > 0 && JsonSerializer.Deserialize<SoundEvent>(line, Options) is { } e) res.Add(e);
        return res;
    }

    /// <summary>Judges the recording in a folder and writes verdict.md and verdict.json there.</summary>
    internal static SoundResult Judge(string dir, string label, SoundConfig cfg) {
        var sides = Files.Select(f => Read(Path.Combine(dir, f + ".jsonl.gz"))).ToArray();
        // games of one PC share a clock; only a real difference is taken off (as visual-check does)
        try {
            var clocks = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "meta.json")))?["clocks"];
            if ((double?) clocks?["host"] is { } h && (double?) clocks["client"] is { } c && Math.Abs(c - h) > 100) {
                var d = (long) Math.Round(c - h);
                foreach (var e in sides[1]) {
                    e.t -= d;
                    if (e.t1 != 0) e.t1 -= d;
                }
            }
        } catch (Exception e) when (e is IOException or JsonException) {
            // no meta: one clock
        }

        var res = SoundCompare.Run(sides[0], sides[1], cfg);
        var md = new StringBuilder("# Sound check\n\n| what | verdict |\n|---|---|\n");
        md.Append($"| {Hx.Md(label)} | {Hx.Md(res.Verdict)} |\n\n");
        md.Append($"{Hx.F(Math.Round(res.SecondsBoth))} s compared, {res.Judged} sounds judged; tolerance {Hx.F(cfg.TolSec)} s. Left out: {res.Personal} of a player or UI, {res.AtPlayer} at the own hero, {res.OutOfEarshot} out of the other game's earshot.\n");
        if (res.Notes.Count > 0) md.Append("\n## Notes, no verdict\n\n" + string.Concat(res.Notes.Select(n => $"- {Hx.Md(n)}\n")));
        md.Append("\nNot judged: what a mixer itself does to the loudness (only which snapshot it was set to), how it sounds, the players' own and UI sounds, sounds at the own hero.\n");
        File.WriteAllText(Path.Combine(dir, "verdict.md"), md.ToString());
        File.WriteAllText(Path.Combine(dir, "verdict.json"), new JsonObject {
            ["label"] = label, ["verdict"] = res.Verdict, ["exit"] = res.ExitCode, ["differs"] = new JsonArray(res.Differs.Select(d => (JsonNode) d).ToArray()),
            ["notes"] = new JsonArray(res.Notes.Select(d => (JsonNode) d).ToArray()), ["secondsCompared"] = res.SecondsBoth, ["judged"] = res.Judged
        }.ToJsonString());
        return res;
    }
}

/// <summary>A running sound log of two games: <see cref="Start"/>, then <see cref="Finish"/> for the verdict.</summary>
internal sealed class SoundRecorder : IAsyncDisposable {
    private readonly IHarnessBackend _backend;
    private readonly string[] _instances;
    private readonly string _dir;
    private readonly SoundConfig _cfg;
    private readonly List<SoundEvent>[] _events = [new(), new()];
    private readonly long[] _next = new long[2];
    private readonly CancellationTokenSource _stop = new();
    private Task _reading = Task.CompletedTask;
    private bool _running;

    public string? Error { get; private set; }

    private SoundRecorder(IHarnessBackend backend, string host, string client, string dir, SoundConfig cfg) =>
        (_backend, _instances, _dir, _cfg) = (backend, [host, client], dir, cfg);

    public static async Task<SoundRecorder> Start(IHarnessBackend backend, string host, string client, string dir, SoundConfig? cfg = null) {
        var r = new SoundRecorder(backend, host, client, dir, cfg ?? new SoundConfig());
        Directory.CreateDirectory(dir);
        var clocks = new JsonObject();
        for (var i = 0; i < 2; i++) {
            (double rtt, double offset)? best = null;
            for (var k = 0; k < 4; k++) {
                var sent = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var answer = await Hx.Call(backend, r._instances[i], "sound/record", new JsonObject { ["action"] = k == 0 ? "start" : "status" }, 10000);
                var got = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!Hx.Ok(answer)) {
                    r.Error = $"{r._instances[i]}: {Hx.Err(answer)}";
                    await r.StopBoth();
                    return r;
                }

                r._running = true;
                if (k > 0 && Hx.Long(Hx.R(answer)?["now"]) is { } now && (best == null || got - sent < best.Value.rtt)) best = (got - sent, now - (sent + got) / 2.0);
            }

            if (best is { } b) clocks[Files(i)] = Math.Round(b.offset);
        }

        File.WriteAllText(Path.Combine(dir, "meta.json"), new JsonObject { ["host"] = host, ["client"] = client, ["clocks"] = clocks }.ToJsonString());
        r._reading = r.Loop();
        return r;
    }

    private static string Files(int i) => i == 0 ? "host" : "client";

    private async Task Loop() {
        while (!_stop.IsCancellationRequested) {
            for (var i = 0; i < 2; i++) await ReadSide(i);
            try {
                await Task.Delay(1000, _stop.Token);
            } catch (OperationCanceledException) {
                return;
            }
        }
    }

    private async Task ReadSide(int i) {
        while (true) {
            var r = await Hx.Call(_backend, _instances[i], "sound/read", new JsonObject { ["since"] = _next[i], ["limit"] = 500 }, 15000);
            // a game that is loading answers again later
            if (!Hx.Ok(r) || Hx.R(r) is not { } res) return;
            foreach (var e in res["events"] as JsonArray ?? [])
                if (e.Deserialize<SoundEvent>(new JsonSerializerOptions { IncludeFields = true }) is { } s) _events[i].Add(s);
            _next[i] = Hx.Long(res["next"]) ?? _next[i];
            if ((bool?) res["more"] != true) return;
        }
    }

    private async Task StopBoth() {
        foreach (var inst in _instances) await Hx.Call(_backend, inst, "sound/record", new JsonObject { ["action"] = "stop" }, 10000);
        _running = false;
    }

    public async Task<SoundResult> Finish(string label) {
        _stop.Cancel();
        await _reading;
        await StopBoth();
        for (var i = 0; i < 2; i++) {
            await ReadSide(i);
            SoundCheck.Write(Path.Combine(_dir, Files(i) + ".jsonl.gz"), _events[i]);
        }

        return SoundCheck.Judge(_dir, label, _cfg);
    }

    public async ValueTask DisposeAsync() {
        if (!_running) return;
        _stop.Cancel();
        await _reading;
        await StopBoth();
    }
}
