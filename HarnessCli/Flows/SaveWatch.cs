using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// Save watchdog: re-hashes a PC's DEFAULT (single-player) save folder against the save-integrity baseline and raises the
/// <see cref="SaveAlert"/> on a changed save. Used by the daemon (when an instance appears, before its first command that
/// is not harmless, after disconnect/quit, periodically) and by the CLI after every flow. Creates the baseline if there
/// is none.
/// </summary>
internal static class SaveWatch {
    private const string Red = "\u001b[1;31m";
    private const string Reset = "\u001b[0m";

    public static string MachineOf(JsonObject instance) =>
        (string?) instance["hello"]?["machine"] ?? (string?) instance["instance"] ?? "?";

    /// <summary>A baseline document of the current folders; null when the default folder could not be hashed.</summary>
    public static async Task<JsonObject?> Snapshot(Func<JsonObject, Task<JsonObject>> hash, string machine) {
        var folders = new JsonObject();
        foreach (var folder in new[] { "default", "multiplayer" }) {
            var r = await hash(new JsonObject { ["folder"] = folder });
            if ((bool?) r["ok"] == true) folders[folder] = r["result"]!.DeepClone();
            else if (folder == "default") return null;
        }

        return new JsonObject { ["machine"] = machine, ["takenAt"] = DateTime.UtcNow.ToString("o"), ["folders"] = folders };
    }

    /// <summary>One check of a machine through one of its instances; raises the alert on changed saves.</summary>
    /// <returns>False if the folder could not be checked.</returns>
    public static async Task<bool> Check(Func<JsonObject, Task<JsonObject>> hash, string machine, TextWriter w, string where) {
        var file = SaveIntegrity.BaselineFile(machine, "default");
        if (!File.Exists(file)) {
            var doc = await Snapshot(hash, machine);
            if (doc == null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, doc.ToJsonString(Json.Pretty));
            w.WriteLine($"!!! no save-integrity baseline for {machine}: created one from the CURRENT saves ({file})");
            return true;
        }

        var r = await hash(new JsonObject { ["folder"] = "default" });
        if ((bool?) r["ok"] != true) return false;
        var baseline = JsonNode.Parse(await File.ReadAllTextAsync(file));
        var changes = SaveIntegrity.Compare(baseline?["folders"]?["default"], r["result"]);
        if (changes.Count == 0) return true;
        var saves = SaveAlert.Relevant(changes);
        if (saves.Count > 0 && SaveExpect.Slot(machine) is { } slot) {
            switch (SaveExpect.Judge(slot, saves, baseline?["folders"]?["default"], r["result"])) {
                case SaveExpect.Verdict.Pending:
                    return true;
                case SaveExpect.Verdict.Expected:
                    // Used up: the files as they are now are the new baseline
                    SaveExpect.Clear(machine);
                    baseline!["folders"]!["default"] = r["result"]!.DeepClone();
                    await File.WriteAllTextAsync(file, baseline.ToJsonString(Json.Pretty));
                    var line = $"expected export to single-player slot {slot} on {machine} ({where}): {string.Join("; ", saves)}";
                    w.WriteLine(line);
                    File.AppendAllText(Path.Combine(Program.ReportDir(), "save-acks.log"), $"{DateTime.UtcNow:o} {line}\n");
                    return true;
                default:
                    SaveExpect.Clear(machine);
                    break;
            }
        }

        SaveAlert.Trip(w, where, machine, changes);
        return true;
    }

    public static void Warn(TextWriter w, string where, string machine, List<string> changes) {
        var text = $"{Red}!!! SAVE INTEGRITY: DEFAULT (single-player) save folder on {machine} CHANGED ({where}):{Reset}\n" +
                   string.Join("\n", changes.Select(c => $"{Red}!!!   {c}{Reset}"));
        w.WriteLine(text);
        try {
            File.AppendAllText(Path.Combine(Program.ReportDir(), "save-integrity-alerts.log"),
                $"{DateTime.UtcNow:o} {machine} {where}: {string.Join("; ", changes)}\n");
        } catch {
            // best effort
        }
    }

    /// <summary>One check per machine of the connected instances.</summary>
    public static async Task CheckAll(IHarnessBackend backend, TextWriter w, string where) {
        foreach (var group in (await backend.Instances()).OfType<JsonObject>().GroupBy(MachineOf)) {
            var name = (string?) group.First()["instance"];
            if (name == null) continue;
            await Check(a => backend.Call(name, "saves/hash", a, 120000), group.Key, w, where);
        }
    }

    /// <summary>
    /// The daemon's check before it forwards a command (Hub.Guard): null lets it through. A game process is checked
    /// before its first command that is not harmless; quit is checked before, disconnect after (see Hub.After).
    /// </summary>
    public static Func<string, string, Task<JsonObject?>> Guard(Daemon.Hub hub) {
        var checkedProcesses = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        return async (instance, command) => {
            var name = command.Trim().Trim('/').Replace('.', '/').ToLowerInvariant();
            if (name == "saves/hash") return null;
            var harmless = SaveFilePolicy.IsHarmless(command);
            var info = hub.Instances().OfType<JsonObject>().FirstOrDefault(i => string.Equals((string?) i["instance"], instance, StringComparison.OrdinalIgnoreCase));
            var process = (string?) info?["processId"] ?? instance;
            if (info != null && (name == "game/quit" || (!harmless && !checkedProcesses.ContainsKey(process)))) {
                if (await CheckVia(hub, info, name == "game/quit" ? "before quit" : "before first action")) {
                    checkedProcesses[process] = true;
                } else if (!harmless) {
                    return Daemon.Hub.Error("save_check_failed",
                        "the single-player saves could not be checked before the first action of this game: refused, try again");
                }
            }

            return !harmless && SaveAlert.Active ? Daemon.Hub.Error(SaveAlert.Code, SaveAlert.Message()) : null;
        };
    }

    private static async Task<bool> CheckVia(Daemon.Hub hub, JsonObject info, string where) {
        var name = (string?) info["instance"];
        if (name == null) return false;
        try {
            return await Check(a => hub.Call(name, "saves/hash", a, 120000), MachineOf(info), Console.Out, where);
        } catch (Exception e) {
            Console.Error.WriteLine($"save check error: {e.Message}");
            return false;
        }
    }

    public static void Attach(Daemon.Hub hub) {
        hub.Guard = Guard(hub);
        hub.After = async (instance, command) => {
            if (command.Trim().Trim('/').Replace('.', '/').ToLowerInvariant() != "ssmp/disconnect") return;
            var info = hub.Instances().OfType<JsonObject>().FirstOrDefault(i => string.Equals((string?) i["instance"], instance, StringComparison.OrdinalIgnoreCase));
            if (info != null) await CheckVia(hub, info, "after disconnect");
        };
    }

    /// <summary>Daemon loop: a machine is checked when its set of games changes (start, quit, crash) and every 30 s.</summary>
    public static async Task RunDaemon(Daemon.Hub hub, Action<string> log, CancellationToken ct) {
        var last = new Dictionary<string, (DateTime At, string Games)>();
        log("save watchdog active: default save folder re-hashed vs the save-integrity baseline every 30 s; a changed save raises a save alert");
        if (SaveAlert.Active) log(SaveAlert.Message());
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(5000, ct);
                foreach (var group in hub.Instances().OfType<JsonObject>().ToList().GroupBy(MachineOf)) {
                    var games = string.Join(",", group.Select(i => (string?) i["processId"]).OrderBy(p => p));
                    if (last.TryGetValue(group.Key, out var l) && l.Games == games && DateTime.UtcNow - l.At < TimeSpan.FromSeconds(30)) continue;
                    await CheckVia(hub, group.First(), "watchdog");
                    last[group.Key] = (DateTime.UtcNow, games);
                }
            } catch (OperationCanceledException) {
                return;
            } catch (Exception e) {
                log($"save watchdog error: {e.Message}");
            }
        }
    }
}
