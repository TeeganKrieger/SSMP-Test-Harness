using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Save watchdog: re-hashes a PC's DEFAULT (single-player) save folder against the save-integrity baseline and prints a red
/// warning on any change. Used by the daemon (at startup / when an instance appears, then periodically) and by the CLI after
/// every flow. Silent when there is no baseline.
/// </summary>
internal static class SaveWatch {
    private const string Red = "\u001b[1;31m";
    private const string Reset = "\u001b[0m";

    /// <summary>Changes in the default folder vs the baseline; null when there is no baseline or the hash failed.</summary>
    public static async Task<List<string>?> Diff(Func<string, Task<JsonObject>> call, string machine, string label = "default") {
        var file = SaveIntegrity.BaselineFile(machine, label);
        if (!File.Exists(file)) return null;
        var baseline = JsonNode.Parse(await File.ReadAllTextAsync(file));
        var r = await call("saves/hash");
        if ((bool?) r["ok"] != true) return null;
        return SaveIntegrity.Compare(baseline?["folders"]?["default"], r["result"]);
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

    /// <summary>One check per machine of the given instances; returns the fingerprint of the warning (or "").</summary>
    public static async Task<string> CheckInstance(IHarnessBackend backend, string instance, TextWriter w, string where) {
        var info = (await backend.Instances()).OfType<JsonObject>().FirstOrDefault(i => (string?) i["instance"] == instance);
        var machine = (string?) info?["hello"]?["machine"] ?? instance;
        var changes = await Diff(c => backend.Call(instance, c, new JsonObject { ["folder"] = "default" }, 120000), machine);
        if (changes is not { Count: > 0 }) return "";
        Warn(w, where, machine, changes);
        return string.Join("|", changes);
    }

    /// <summary>Daemon loop: first check as soon as a machine connects (and at startup), then every 30 s.</summary>
    public static async Task RunDaemon(Daemon.Hub hub, Action<string> log, CancellationToken ct) {
        var last = new Dictionary<string, (DateTime At, string Fp)>();
        log("save watchdog active: default save folder re-hashed vs the save-integrity baseline every 30 s (red warning on change)");
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(5000, ct);
                foreach (var inst in hub.Instances().OfType<JsonObject>()) {
                    var machine = (string?) inst["hello"]?["machine"] ?? (string?) inst["instance"] ?? "?";
                    if (last.TryGetValue(machine, out var l) && DateTime.UtcNow - l.At < TimeSpan.FromSeconds(30)) continue;
                    var name = (string?) inst["instance"];
                    if (name == null) continue;
                    var changes = await Diff(c => hub.Call(name, c, new JsonObject { ["folder"] = "default" }, 120000), machine);
                    var fp = changes is { Count: > 0 } ? string.Join("|", changes) : "";
                    if (fp.Length > 0 && (!last.TryGetValue(machine, out var prev) || prev.Fp != fp)) Warn(Console.Out, "watchdog", machine, changes!);
                    last[machine] = (DateTime.UtcNow, fp);
                }
            } catch (OperationCanceledException) {
                return;
            } catch (Exception e) {
                log($"save watchdog error: {e.Message}");
            }
        }
    }
}
