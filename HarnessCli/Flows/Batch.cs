using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>What the batch runner needs of one boss's row.</summary>
internal interface IBatchRow {
    string Boss { get; set; }
    /// <summary>"ok", "running", "error: ...", "skipped: ...", or what did not work.</summary>
    string Result { get; set; }
    double Minutes { get; set; }
    bool Restored { get; set; }
    /// <summary>What the baseline compare had to put back after boss-restore.</summary>
    List<string> RestoredExtra { get; set; }
}

/// <summary>
/// The runner of late-batch and fight-batch: each boss is run, then put back (also after a failure). The state file is written after every step, so the same
/// command goes on where it stopped: bosses with a result are not run again (errors and unfinished ones are; other results than "ok" with retryFailed). A boss
/// that cannot be put back ends the batch: the next one would start from changed values.
/// Ctrl+C or kill stops the run and still puts the running boss back. While a boss is changed its data stands in DIR/open-restore.json: a run that finds that
/// file (the last one was killed hard) puts the boss back first, whatever its --bosses list says.
/// </summary>
internal static class Batch<T> where T : class, IBatchRow, new() {
    public const string OpenRestore = "open-restore.json";

    public static async Task<List<T>> Run(List<(JsonObject boss, string? skip)> bosses, string dir, string stateFile, bool retryFailed,
        Func<JsonObject, T, Task> run, Func<JsonObject, Task<bool>> restore, Func<List<T>, string> summary, Func<T, Task>? finished = null, Func<List<string>>? extra = null) {
        Directory.CreateDirectory(dir);
        var open = Path.Combine(dir, OpenRestore);
        var file = Path.Combine(dir, stateFile);
        var rows = File.Exists(file) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(file))! : new List<T>();

        void Save() {
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(file + ".tmp", file, true);
            var extras = string.Concat(rows.SelectMany(r => r.RestoredExtra.Select(x => $"- {r.Boss}: {Hx.Md(x)}\n")));
            File.WriteAllText(Path.Combine(dir, "summary.md"), summary(rows) + (extras.Length > 0 ? "\n## Restored extra\n\n" + extras : ""));
        }

        async Task<bool> PutBack(JsonObject boss, T row) {
            try {
                row.Restored = await restore(boss);
            } catch (Exception e) when (e is not (SaveAlertException or OperationCanceledException)) {
                Console.Error.WriteLine($"batch: boss-restore of {row.Boss}: {e.Message}");
                row.Restored = false;
            }

            if (extra != null) row.RestoredExtra.AddRange(extra());
            Save();
            if (row.Restored) File.Delete(open);
            if (!row.Restored) Console.Error.WriteLine($"batch: {row.Boss} could not be put back; stopping. Fix it (boss-restore), then run the same command again.");
            return row.Restored;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(FlowContext.Ct);
        void Stop(string how) {
            Console.Error.WriteLine($"batch: {how}: stopping and putting the boss back (again to quit at once; the next run with the same --out finishes it)");
            stop.Cancel();
        }

        // a second Ctrl+C is left to kill the process
        ConsoleCancelEventHandler interrupt = (_, e) => { e.Cancel = !stop.IsCancellationRequested; Stop("Ctrl+C"); };
        Console.CancelKeyPress += interrupt;
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; Stop("SIGTERM"); });
        var outer = FlowContext.Ct;

        try {
        // first what an earlier run left changed
        if (File.Exists(open) && JsonNode.Parse(File.ReadAllText(open)) is JsonObject pending && pending["id"]?.ToString() is { Length: > 0 } pendingId) {
            Console.WriteLine($"batch: {pendingId} was not put back by the last run; doing that first");
            var left = rows.FirstOrDefault(r => r.Boss == pendingId);
            if (left == null) rows.Add(left = new T { Boss = pendingId, Result = "error: the run was killed", Restored = false });
            if (!await PutBack(pending, left)) return rows;
        }

        foreach (var (boss, _) in bosses) {
            var left = rows.FirstOrDefault(r => r.Boss == boss["id"]!.ToString());
            if (left is { Restored: false } && !await PutBack(boss, left)) return rows;
        }

        foreach (var (boss, skip) in bosses) {
            var id = boss["id"]!.ToString();
            var row = rows.FirstOrDefault(r => r.Boss == id);
            var done = row != null && row.Result != "running" && !row.Result.StartsWith("error", StringComparison.Ordinal) && !row.Result.StartsWith("skipped", StringComparison.Ordinal) &&
                       !(retryFailed && row.Result != "ok");
            if (done) continue;
            if (File.Exists(Path.Combine(dir, BatchControl.StopFile))) {
                Console.WriteLine($"batch: stop asked for: ending before {id} (the same command with the same --out goes on)");
                break;
            }

            if (row == null) rows.Add(row = new T { Boss = id });
            if (skip != null) {
                row.Result = "skipped: " + skip;
                Save();
                continue;
            }

            Console.WriteLine($"=== batch: {id} ===");
            (row.Result, row.Restored) = ("running", false);
            Save();
            File.WriteAllText(open, boss.ToJsonString());
            var clock = Stopwatch.StartNew();
            try {
                FlowContext.Ct = stop.Token;
                var running = run(boss, row);
                // a call that does not watch the token is not waited for longer than this
                var stopped = Task.Delay(Timeout.Infinite, stop.Token).ContinueWith(_ => Task.Delay(TimeSpan.FromSeconds(20)), TaskScheduler.Default).Unwrap();
                if (await Task.WhenAny(running, stopped) == running) await running;
            } catch (Exception e) when (e is not SaveAlertException && (e is not OperationCanceledException || stop.IsCancellationRequested)) {
                Console.Error.WriteLine($"batch: {id}: {e.Message}");
                row.Result = "error: " + e.Message;
            }

            // the put-back itself is not cancelled
            FlowContext.Ct = outer;
            if (stop.IsCancellationRequested) row.Result = "error: stopped";
            var restored = await PutBack(boss, row);
            row.Minutes = Math.Round(clock.Elapsed.TotalMinutes, 1);
            Save();
            if (finished != null && !stop.IsCancellationRequested) await finished(row);
            if (!restored || stop.IsCancellationRequested) break;
        }

        return rows;
        } finally {
            Console.CancelKeyPress -= interrupt;
            FlowContext.Ct = outer;
        }
    }
}

/// <summary>Counts the calls that did not get through (the daemon request failed), so that a batch can tell a broken line from a result and try once more.</summary>
internal sealed class TransportWatch(IHarnessBackend inner) : IHarnessBackend {
    public int Errors { get; private set; }

    private async Task<TR> Watch<TR>(Func<Task<TR>> call) {
        try {
            return await call();
        } catch (Exception e) when (e is HttpRequestException or IOException or Daemon.HubException) {
            Errors++;
            throw;
        }
    }

    public string Description => inner.Description;
    public Task<JsonArray> Instances() => Watch(inner.Instances);
    public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) => Watch(() => inner.Call(instance, command, args, timeoutMs));
    public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Watch(() => inner.Events(source, since, limit, kind, allProcesses));
    public Task<long> LatestEventSeq() => Watch(inner.LatestEventSeq);
    public Task<JsonObject> EventTally() => Watch(inner.EventTally);
    public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Watch(() => inner.SsmpServer(action, args));
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    /// <summary>The run of a late-batch boss with one more try (after putting it back) when a request failed and the result is not ok.</summary>
    public Func<JsonObject, Task<RoomDiff.LateOutcome>> Retrying(Func<JsonObject, Task<RoomDiff.LateOutcome>> run, Func<JsonObject, Task<bool>> restore) => boss =>
        Once(() => run(boss), o => o.Result == "ok", () => restore(boss));

    /// <summary>Runs; if a request failed during it and it did not come out well (or threw), puts back and runs once more.</summary>
    public async Task<TR> Once<TR>(Func<Task<TR>> run, Func<TR, bool> good, Func<Task<bool>> restore) {
        var before = Errors;
        try {
            var result = await run();
            if (good(result) || Errors == before) return result;
        } catch (Exception e) when (e is not (SaveAlertException or OperationCanceledException) && (Errors != before || e is HttpRequestException)) {
            Console.WriteLine($"batch: {e.Message}");
        }

        FlowContext.Ct.ThrowIfCancellationRequested();
        Console.WriteLine("batch: a request did not get through; putting back and trying once more");
        if (!await restore()) throw new CliError("not put back after a failed request");
        return await run();
    }
}
