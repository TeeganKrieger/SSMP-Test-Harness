using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>
/// The world units a sweep still owes: failed, skipped (every check), never run, or run when the key's entry in SSMP's save-data.json was another one. A unit
/// proven not to exist (verdict not-testable) is not run again.
/// </summary>
internal static class WorldGaps {
    private const string SaveDataPath = "SSMP/Resource/save-data.json";

    /// <summary>Unit to why it is owed.</summary>
    public static Dictionary<string, string> Select(IReadOnlyList<WorldKey> keys, LedgerStore ledger, IChangeSource? src, string saveData) {
        var now = Entries(File.ReadAllText(saveData));
        var then = new Dictionary<string, Dictionary<string, string>?>(StringComparer.Ordinal);
        Dictionary<string, string>? At(string commit) {
            if (!then.TryGetValue(commit, out var e)) then[commit] = e = src?.FileAt(commit.Replace("-dirty", ""), SaveDataPath) is { } text ? Entries(text) : null;
            return e;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in keys) {
            var rec = ledger.Get(k.Unit);
            if (rec == null) result[k.Unit] = "never run";
            else if ((string?) rec["verdict"] == "not-testable") continue;
            else if ((bool?) rec["pass"] != true) result[k.Unit] = "failed";
            else if (rec["checks"] is JsonObject { Count: > 0 } checks && checks.All(c => (bool?) c.Value?["skipped"] == true)) result[k.Unit] = "skipped";
            else if ((string?) rec["ssmp"] is { } commit && At(commit) is { } old && old.GetValueOrDefault(EntryName(k)) != now.GetValueOrDefault(EntryName(k)))
                result[k.Unit] = "entry changed in save-data.json";
        }

        return result;
    }

    private static string EntryName(WorldKey k) {
        if (k.Scene == null) return "pd|" + k.Key;
        var (scene, id) = WorldFlagBatch.ItemParts(k.Key);
        return $"{scene}|{id}|{k.VType}";
    }

    private static Dictionary<string, string> Entries(string text) {
        var doc = JsonNode.Parse(text.TrimStart('\uFEFF'))!;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, node) in doc["playerData"] as JsonObject ?? new JsonObject()) result["pd|" + name] = node?.ToJsonString() ?? "";
        foreach (var (array, type) in new[] { ("persistentBoolItems", "bool"), ("persistentIntItems", "int") })
            foreach (var e in (doc[array] as JsonArray ?? []).OfType<JsonObject>())
                result[$"{(string?) e["Key"]?["sceneName"]}|{(string?) e["Key"]?["id"]}|{type}"] = e["Value"]?.ToJsonString() ?? "";
        return result;
    }

    /// <summary>Which of n parts a key is in: by its room (PlayerData: its name), the same on every run whatever the ledger says by then.</summary>
    public static int Part(WorldKey k, int n) {
        var hash = 2166136261u;
        foreach (var c in k.Scene ?? k.Key) hash = (hash ^ c) * 16777619u;
        return (int) (hash % (uint) n) + 1;
    }
}
