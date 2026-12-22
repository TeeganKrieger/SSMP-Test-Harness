using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>A command was refused because a default-folder save changed and nobody acknowledged it yet.</summary>
internal sealed class SaveAlertException(string message) : Exception(message);

/// <summary>
/// Persistent alert: a save in a DEFAULT (single-player) folder changed. While it exists, flows, sessions and every
/// command that is not in <see cref="SaveFilePolicy.IsHarmless"/> are refused, until <c>harness saves ack</c>.
/// Shared by the daemon and the CLI through a file in the report dir.
/// </summary>
internal static class SaveAlert {
    public const int ExitCode = 7;
    public const string Code = "save_alert";
    private static readonly object Gate = new();

    private static string StateFile => Path.Combine(Program.ReportDir(), "save-alert.json");

    public static bool Active => File.Exists(StateFile);

    /// <summary>The state; an unreadable file still counts as an alert (empty state).</summary>
    public static JsonObject Read() {
        try {
            return JsonNode.Parse(File.ReadAllText(StateFile)) as JsonObject ?? new JsonObject();
        } catch {
            return new JsonObject();
        }
    }

    public static string Message() {
        var machines = Read()["machines"] as JsonObject ?? new JsonObject();
        var changes = machines.Select(m => $"{m.Key}: {string.Join("; ", (m.Value as JsonArray ?? []).Select(c => (string?) c))}");
        return "SAVE ALERT: a single-player (default folder) save changed, so this is refused. " +
               $"{string.Join(" | ", changes)}. Check the saves (`harness saves backups` lists copies; restore by hand). " +
               "If the change is expected (you restored a slot or played single-player), or after you fixed it, run " +
               "`harness saves ack --reason \"...\"`.";
    }

    /// <summary>The changes (SaveIntegrity.Compare lines) that concern save files.</summary>
    public static List<string> Relevant(IEnumerable<string> changes) => changes.Where(line => {
        var sp = line.IndexOf(' ');
        var rest = sp < 0 ? line : line[(sp + 1)..];
        var at = rest.IndexOf(" (", StringComparison.Ordinal);
        return SaveFilePolicy.IsSaveFile((at < 0 ? rest : rest[..at]).Trim());
    }).ToList();

    /// <summary>Raises or extends the alert. Prints and logs only changes that are not in it yet.</summary>
    public static void Trip(TextWriter w, string where, string machine, IEnumerable<string> changes) {
        lock (Gate) {
            var state = Active ? Read() : new JsonObject { ["since"] = DateTime.UtcNow.ToString("o"), ["where"] = where };
            var machines = state["machines"] as JsonObject ?? new JsonObject();
            state["machines"] = machines;
            var known = machines[machine] as JsonArray ?? new JsonArray();
            machines[machine] = known;
            var seen = known.Select(c => (string?) c).ToHashSet();
            var fresh = Relevant(changes).Where(c => !seen.Contains(c)).ToList();
            if (fresh.Count == 0) return;
            foreach (var c in fresh) known.Add((JsonNode) JsonValue.Create(c)!);
            Write(StateFile, state.ToJsonString(Json.Pretty));
            SaveWatch.Warn(w, where, machine, fresh);
        }
    }

    private static void Write(string file, string text) {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".tmp", text);
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>
    /// Takes the current files of every alerted machine as the new baseline, records who/when/why and ends the alert.
    /// Needs a connected game on each of those machines.
    /// </summary>
    public static async Task<int> Ack(IHarnessBackend backend, string reason, TextWriter w) {
        if (!Active) {
            w.WriteLine("no save alert to acknowledge");
            return 0;
        }

        var state = Read();
        var connected = (await backend.Instances()).OfType<JsonObject>()
            .GroupBy(SaveWatch.MachineOf)
            .ToDictionary(g => g.Key, g => (string) g.First()["instance"]!);
        var machines = (state["machines"] as JsonObject)?.Select(m => m.Key).ToList() ?? [];
        if (machines.Count == 0) machines = connected.Keys.ToList();
        var missing = machines.Where(m => !connected.ContainsKey(m)).ToList();
        if (missing.Count > 0 || machines.Count == 0) {
            w.WriteLine($"cannot acknowledge: no game connected on {(missing.Count > 0 ? string.Join(", ", missing) : "any machine")} " +
                        "to take the new baseline from (start one and repeat; the alert stays)");
            return ExitCode;
        }

        var baselines = new Dictionary<string, JsonObject>();
        foreach (var machine in machines) {
            var doc = await SaveWatch.Snapshot(c => backend.Call(connected[machine], "saves/hash", c, 120000), machine);
            if (doc == null) {
                w.WriteLine($"cannot acknowledge: saves/hash failed on {connected[machine]} (the alert stays)");
                return ExitCode;
            }

            baselines[machine] = doc;
        }

        lock (Gate) {
            foreach (var (machine, doc) in baselines) Write(SaveIntegrity.BaselineFile(machine, "default"), doc.ToJsonString(Json.Pretty));
            File.AppendAllText(Path.Combine(Program.ReportDir(), "save-acks.log"), new JsonObject {
                ["at"] = DateTime.UtcNow.ToString("o"), ["who"] = $"{Environment.UserName}@{Environment.MachineName}",
                ["reason"] = reason, ["alert"] = state.DeepClone()
            }.ToJsonString(Json.Compact) + "\n");
            File.Delete(StateFile);
        }

        w.WriteLine($"save alert acknowledged; new baseline for {string.Join(", ", machines)}");
        return 0;
    }
}

/// <summary>Turns a refusal of the daemon into an exception, so code loops stop as well as flows.</summary>
internal sealed class SaveAlertBackend(IHarnessBackend inner) : IHarnessBackend {
    public string Description => inner.Description;
    public Task<JsonArray> Instances() => inner.Instances();
    public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => inner.Events(source, since, limit, kind, allProcesses);
    public Task<long> LatestEventSeq() => inner.LatestEventSeq();
    public Task<JsonObject> EventTally() => inner.EventTally();
    public Task<JsonObject> SsmpServer(string action, JsonObject? args) => inner.SsmpServer(action, args);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public async Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
        var resp = await inner.Call(instance, command, args, timeoutMs);
        if ((string?) resp["error"]?["code"] == SaveAlert.Code) throw new SaveAlertException((string?) resp["error"]!["message"] ?? SaveAlert.Message());
        return resp;
    }
}
