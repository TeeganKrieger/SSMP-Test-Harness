using System.Text;
using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>Turns the per-scene files of `harness flag-map` into the field table and the answers (no game needed, selftested).</summary>
internal static class FlagMapReport {
    internal sealed record Use(string Field, string Mode, string? Value, string Scene, string Path, string Component, string State, string Source);

    /// <summary>The questions that started this: flags of boss entries with no known room.</summary>
    internal static readonly string[] OpenFields = [
        "defeatedCoralBridgeGuard1", "defeatedCoralBridgeGuard2", "coralBridgeGuard2Stationed", "defeatedZapGuard1", "dicePilgrimDefeated", "dicePilgrimState",
        "killedRoostingCrowman", "defeatedMossEvolver", "wokeMossEvolver", "encounteredKelpPirateCrew", "defeatedKelpPirateCrew"
    ];

    public static (List<Use> Uses, HashSet<string> Fields, List<string> Scanned, List<string> Failed) Read(IEnumerable<JsonObject> sceneFiles) {
        var uses = new List<Use>();
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var scanned = new List<string>();
        var failed = new List<string>();
        var seen = new HashSet<Use>();
        foreach (var file in sceneFiles) {
            var scene = (string?) file["scene"] ?? "?";
            if ((string?) file["status"] != "ok") {
                failed.Add($"{scene}: {(string?) file["error"] ?? (string?) file["status"]}");
                continue;
            }

            scanned.Add(scene);
            var r = file["result"] as JsonObject ?? new JsonObject();
            foreach (var f in r["fields"] as JsonArray ?? []) fields.Add((string) f!);
            foreach (var a in r["additiveLoaded"] as JsonArray ?? []) scanned.Add((string) a!);
            foreach (var a in r["additiveFailed"] as JsonArray ?? []) failed.Add($"{(string) a!} (additive on {scene})");
            if ((bool?) r["truncated"] == true) failed.Add($"{scene}: result truncated, some uses are missing");
            foreach (var x in (r["refs"] as JsonArray ?? []).OfType<JsonObject>()) {
                var use = new Use((string) x["f"]!, (string?) x["m"] ?? "ref", (string?) x["v"], (string?) x["sc"] ?? scene, (string?) x["p"] ?? "", (string?) x["c"] ?? "", (string?) x["st"] ?? "",
                    (string?) x["src"] ?? "scene");
                if (seen.Add(use)) uses.Add(use);
            }
        }

        return (uses, fields, scanned, failed);
    }

    private static string Where(Use u) => $"{(u.Source == "prefab" ? "prefab (seen in " + u.Scene + ")" : u.Scene)}: {u.Path} [{u.Component}{(u.State.Length > 0 ? " / " + u.State : "")}] {u.Mode}{(u.Value != null ? " " + u.Value : "")}";

    private static string List(IEnumerable<string> names, int max) {
        var all = names.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        return string.Join(", ", all.Take(max)) + (all.Count > max ? $" (+{all.Count - max})" : "");
    }

    public static string Table(List<Use> uses) {
        var sb = new StringBuilder("# PlayerData field -> rooms\n\nprefab = named only by a loaded prefab or asset (scene = where it was first seen). Every object is in flag-map.json.\n\n| Field | Read in | Written in | Named in (mode unknown) | Prefab/asset |\n| --- | --- | --- | --- | --- |\n");
        foreach (var g in uses.GroupBy(u => u.Field).OrderBy(g => g.Key, StringComparer.Ordinal)) {
            string In(string mode) => List(g.Where(u => u.Source != "prefab" && u.Mode == mode).Select(u => u.Scene), 8);
            sb.AppendLine($"| {g.Key} | {In("read")} | {In("write")} | {In("ref")} | {List(g.Where(u => u.Source == "prefab").Select(u => u.Path), 3)} |");
        }

        return sb.ToString();
    }

    public static List<string> Unused(HashSet<string> fields, List<Use> uses) {
        var used = uses.Select(u => u.Field).ToHashSet();
        return fields.Where(f => !used.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    /// <summary>The world flags of the results ledger (they were tested by value only, without a room); failed = only those not passing.</summary>
    public static List<string> WorldFlags(JsonObject ledger, bool failedOnly) =>
        (ledger["units"] as JsonObject ?? new JsonObject())
        .Where(kv => kv.Key.StartsWith("world:world:", StringComparison.Ordinal) && (!failedOnly || (bool?) kv.Value?["pass"] != true))
        .Select(kv => kv.Key["world:world:".Length..]).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();

    /// <summary>Per field: every use; "has a room" = a scene object (not only a prefab) names it.</summary>
    public static string Answers(string title, IReadOnlyList<string> wanted, List<Use> uses, bool complete) {
        var sb = new StringBuilder($"## {title}\n\n");
        var withRoom = wanted.Count(f => uses.Any(u => u.Field == f && u.Source != "prefab"));
        sb.AppendLine($"{withRoom} of {wanted.Count} field(s) are named by an object of a scanned room.{(complete ? "" : " The tour is NOT complete: a missing field proves nothing yet.")}\n");
        foreach (var f in wanted) {
            var u = uses.Where(x => x.Field == f).ToList();
            sb.AppendLine($"- **{f}**: {(u.Count == 0 ? "no scene or prefab names it" : u.All(x => x.Source == "prefab") ? "prefab/asset only" : "rooms: " + List(u.Where(x => x.Source != "prefab").Select(x => x.Scene), 6))}");
            foreach (var x in u.Take(8)) sb.AppendLine($"  - {Where(x)}");
        }

        return sb.ToString();
    }

    /// <summary>Writes flag-map.json, flag-map.md, unused.md, answers.md into <paramref name="dir"/> from dir/scenes/*.json; returns the summary line.</summary>
    public static string Write(string dir, string? ledgerPath, IReadOnlyList<string> extraFields, int expected) {
        var files = Directory.GetFiles(Path.Combine(dir, "scenes"), "*.json").OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => JsonNode.Parse(File.ReadAllText(f)) as JsonObject).OfType<JsonObject>().ToList();
        var (uses, fields, scanned, failed) = Read(files);
        // the tour notes how many files a full run of its selection has, so that --analyse knows a partial one
        var note = Path.Combine(dir, "expected.txt");
        if (expected > 0) Hx.WriteAtomic(note, expected.ToString());
        else if (File.Exists(note)) int.TryParse(File.ReadAllText(note), out expected);
        var complete = failed.Count == 0 && files.Count >= expected;
        var json = new JsonObject {
            ["scanned"] = new JsonArray(scanned.Select(s => (JsonNode) JsonValue.Create(s)!).ToArray()),
            ["failed"] = new JsonArray(failed.Select(s => (JsonNode) JsonValue.Create(s)!).ToArray()),
            ["fields"] = new JsonObject(uses.GroupBy(u => u.Field).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create(g.Key, (JsonNode?) new JsonArray(g.Select(u => (JsonNode) new JsonObject {
                ["scene"] = u.Scene, ["path"] = u.Path, ["component"] = u.Component, ["state"] = u.State, ["mode"] = u.Mode, ["value"] = u.Value, ["source"] = u.Source
            }).ToArray()))))
        };
        Hx.WriteAtomic(Path.Combine(dir, "flag-map.json"), json.ToJsonString());
        Hx.WriteAtomic(Path.Combine(dir, "flag-map.md"), Table(uses));
        var unused = Unused(fields, uses);
        Hx.WriteAtomic(Path.Combine(dir, "unused.md"), $"# {unused.Count} of {fields.Count} PlayerData fields that no scanned scene or prefab names\n\nThe game's C# code may still use them.{(complete ? "" : " Tour not complete.")}\n\n{string.Join("\n", unused.Select(f => "- " + f))}\n");
        var answers = new StringBuilder($"# Answers ({scanned.Count} scenes scanned, {failed.Count} failed{(complete ? "" : ", NOT complete")})\n\n");
        answers.AppendLine(Answers("Boss entries without a room", OpenFields, uses, complete));
        if (ledgerPath != null && File.Exists(ledgerPath) && JsonNode.Parse(File.ReadAllText(ledgerPath)) is JsonObject ledger)
        {
            answers.AppendLine(Answers("World flags of the results ledger that failed", WorldFlags(ledger, true), uses, complete));
            answers.AppendLine(Answers("All world flags of the results ledger", WorldFlags(ledger, false), uses, complete));
        }
        if (extraFields.Count > 0) answers.AppendLine(Answers("Asked with --fields", extraFields, uses, complete));
        answers.AppendLine("## Failed scenes\n\n" + string.Join("\n", failed.Select(f => "- " + f)));
        Hx.WriteAtomic(Path.Combine(dir, "answers.md"), answers.ToString());
        return $"{scanned.Count} scene(s), {uses.Select(u => u.Field).Distinct().Count()} field(s) used, {unused.Count} unused, {failed.Count} failed -> {Path.Combine(dir, "answers.md")}";
    }
}
