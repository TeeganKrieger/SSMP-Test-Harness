using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// save-integrity: mode=baseline stores SHA-256 hashes of the PC's save folders (saves/hash default + multiplayer)
/// server-side; mode=verify hashes again and compares. Any changed / added / removed file in the DEFAULT
/// (single-player) folder fails; multiplayer-folder changes are listed as info. Bracket a session with it:
/// `harness flow save-integrity --var mode=baseline` first, `--var mode=verify` last. mode=ensure: verify against the existing baseline,
/// create one (loudly) only if none exists; generated plans use it so a plan never silently resets the baseline.
/// </summary>
internal sealed class SaveIntegrity(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string instance, TextWriter output) {
    private string Var(string name, string def = "") => vars.TryGetValue(name, out var v) && v.Length > 0 ? v : def;

    public async Task<int> Run() {
        var mode = Var("mode", "verify");
        var label = Var("name", "default");
        var info = (await backend.Instances()).OfType<JsonObject>().FirstOrDefault(i => (string?) i["instance"] == instance);
        var machine = (string?) info?["hello"]?["machine"] ?? instance;
        var dir = Path.Combine(Program.ReportDir(), "save-baselines");
        Directory.CreateDirectory(dir);
        var file = BaselineFile(machine, label);
        var now = new JsonObject();
        foreach (var folder in new[] { "default", "multiplayer" }) {
            var r = await backend.Call(instance, "saves/hash", new JsonObject { ["folder"] = folder }, 120000);
            if ((bool?) r["ok"] != true) {
                if (folder == "multiplayer") {
                    now[folder] = new JsonObject { ["error"] = r["error"]?.DeepClone() };
                    continue;
                }

                output.WriteLine($"error: saves/hash {folder} on {instance}: {r["error"]?.ToJsonString(Json.Compact)}");
                return 2;
            }

            now[folder] = r["result"]!.DeepClone();
        }

        // mode=ensure (what generated plans use): NEVER silently re-take an existing baseline. Existing baseline -> verify against it; none -> create one, loudly.
        if (mode == "ensure") {
            if (File.Exists(file)) mode = "verify";
            else {
                output.WriteLine($"!!! NO EXISTING save-integrity baseline for {machine} ({file}): creating one NOW from the CURRENT save folders. Anything changed before this point is NOT detected.");
                mode = "baseline";
            }
        }

        if (mode == "baseline") {
            var doc = new JsonObject {
                ["machine"] = machine, ["instance"] = instance, ["takenAt"] = DateTime.UtcNow.ToString("o"), ["folders"] = now
            };
            await File.WriteAllTextAsync(file, doc.ToJsonString(Json.Pretty));
            output.WriteLine($"BASELINE save-integrity on {instance} ({machine}): default {Count(now["default"])} file(s), " +
                             $"multiplayer {Count(now["multiplayer"])} file(s) -> {file}");
            return 0;
        }

        if (mode != "verify") throw new CliError("mode must be baseline, verify or ensure");
        if (!File.Exists(file)) throw new CliError($"No baseline {file}; run with --var mode=baseline first");
        var baseline = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        var def = Compare(baseline["folders"]?["default"], now["default"]);
        var mp = Compare(baseline["folders"]?["multiplayer"], now["multiplayer"]);
        // shared.dat is game-wide data the game rewrites on any save: a change confined to it is a warning (alerts log), not a failure. user*.dat / restore points still fail.
        var sharedOnly = def.Where(IsSharedDatChange).ToList();
        def = def.Where(l => !IsSharedDatChange(l)).ToList();
        var failed = def.Count > 0;
        output.WriteLine($"{(failed ? "FAILED" : "PASSED")} save-integrity on {instance} ({machine}) vs baseline of {baseline["takenAt"]}");
        if (sharedOnly.Count > 0) {
            output.WriteLine($"  WARNING: default folder shared.dat changed (game-wide data, not a slot file{(failed ? "" : "; not failing")}): {string.Join("; ", sharedOnly)}");
            SaveWatch.Warn(output, "save-integrity verify: shared.dat only" + (failed ? " (plus slot/other changes)" : ", not aborting"), machine, sharedOnly);
        }

        foreach (var l in def) output.WriteLine($"  DEFAULT (single-player) folder: {l}");
        foreach (var l in mp) output.WriteLine($"  multiplayer folder (info): {l}");
        if (!failed && mp.Count == 0 && sharedOnly.Count == 0) output.WriteLine("  no changes in either folder");
        var report = Path.Combine(Program.ReportDir(), $"save-integrity-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
        await File.WriteAllTextAsync(report, new JsonObject {
            ["result"] = failed ? "failed" : "passed", ["baseline"] = file, ["defaultChanges"] = new JsonArray(def.Select(x => (JsonNode) x).ToArray()), ["sharedDatWarnings"] = new JsonArray(sharedOnly.Select(x => (JsonNode) x).ToArray()),
            ["multiplayerChanges"] = new JsonArray(mp.Select(x => (JsonNode) x).ToArray()), ["now"] = now
        }.ToJsonString(Json.Pretty));
        output.WriteLine($"  report: {report}");
        return failed ? 1 : 0;
    }

    /// <summary>"changed shared.dat (...)" / "added shared.dat (...)" (exactly the file shared.dat in the folder root; a removal still fails).</summary>
    internal static bool IsSharedDatChange(string line) {
        var sp = line.IndexOf(' ');
        if (sp < 0 || line[..sp] is not ("changed" or "added")) return false;
        var rest = line[(sp + 1)..];
        var name = rest.Contains(" (") ? rest[..rest.IndexOf(" (", StringComparison.Ordinal)] : rest;
        return string.Equals(name.Trim(), "shared.dat", StringComparison.OrdinalIgnoreCase);
    }

    private static int Count(JsonNode? folder) => (folder?["files"] as JsonArray)?.Count ?? 0;

    internal static string BaselineFile(string machine, string label) =>
        Path.Combine(Program.ReportDir(), "save-baselines", $"{Safe(machine)}-{Safe(label)}.json");

    internal static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    /// <summary>"changed NAME (size a -> b)", "added NAME", "removed NAME", by relative name and SHA-256.</summary>
    internal static List<string> Compare(JsonNode? before, JsonNode? after) {
        var b = Files(before);
        var a = Files(after);
        var lines = new List<string>();
        foreach (var (name, f) in a) {
            if (!b.TryGetValue(name, out var old)) lines.Add($"added {name} ({f["size"]} bytes, {f["mtime"]})");
            else if ((string?) old["sha256"] != (string?) f["sha256"]) {
                lines.Add($"changed {name} (size {old["size"]} -> {f["size"]}, mtime {old["mtime"]} -> {f["mtime"]})");
            }
        }

        foreach (var name in b.Keys.Where(n => !a.ContainsKey(n))) lines.Add($"removed {name}");
        return lines;
    }

    private static Dictionary<string, JsonObject> Files(JsonNode? folder) =>
        (folder?["files"] as JsonArray ?? []).OfType<JsonObject>()
        .Where(f => (string?) f["name"] != null)
        .GroupBy(f => (string) f["name"]!, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
}
