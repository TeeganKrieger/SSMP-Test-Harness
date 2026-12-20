using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Broad before/after check for the world-flag tests: the plugin keeps named in-memory snapshots of ALL PlayerData simple fields and ALL SceneData items
/// (playerdata/get + scenedata/get with diff=snapshot|changes). `Take` stores them on every instance, `Check` lists what differs now and (optionally) puts it back.
/// Catches what the journal cannot know: keys the game changes as a side effect of a planned key (or later, on a scene load), and values an instance had of its own.
/// Excluded (never reported): WorldModel.DriftKeys, game noise (<see cref="NoisePd"/>), keys the batch itself plans/verifies, PlayerData not synced per
/// save-data.json, SceneData items not synced per save-data.json, and SceneData entries that appeared/disappeared (scene loads rotate entries in and out).
/// </summary>
internal static class WorldDiff {
    /// <summary>PlayerData the game changes on its own (session s20 notes: timers, currentArea, crowds, FisherWalker*, counters): never an unplanned world change.</summary>
    public static readonly Regex NoisePd = new(
        "^(playTime|health|healthBlue|maxHealth.*|silk.*|geo|ShellShards|rosaries|version|.*Pos[XY]?|.*Position.*|respawn.*|.*[Tt]ime|.*Timer|.*TimeLeft|mapZone|date.*|lastSaved.*" +
        "|currentArea|FisherWalker.*|.*[Cc]rowd|.*EnemyGroup.*|enemyGroup.*|completionPercentage|disableInventory|CrawbellCrawsInside|TavernDiceGameBank|hazardRespawn.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public sealed record Mapping(Dictionary<string, bool> Pd, HashSet<string> Items);

    /// <summary>Synced PlayerData names (value = world class) and synced scene items ("scene|id|bool|int") from save-data.json; null when the file is missing.</summary>
    public static Mapping? LoadMapping(string? path = null) {
        path ??= WorldModel.DefaultSaveData;
        if (!File.Exists(path)) return null;
        var doc = JsonNode.Parse(File.ReadAllText(path).TrimStart('\uFEFF'))!;
        var pd = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (name, node) in doc["playerData"] as JsonObject ?? new JsonObject())
            if ((bool?) node?["Sync"] == true) pd[name] = (string?) node?["Class"] == "world";
        var items = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (arr, t) in new[] { ("persistentBoolItems", "bool"), ("persistentIntItems", "int") })
            foreach (var e in (doc[arr] as JsonArray ?? []).OfType<JsonObject>())
                if ((bool?) e["Value"]?["Sync"] == true) items.Add($"{(string?) e["Key"]?["sceneName"]}|{(string?) e["Key"]?["id"]}|{t}");
        return new Mapping(pd, items);
    }

    /// <summary>Stores the snapshots on every instance. Returns the problems ("instance: ...").</summary>
    public static async Task<List<string>> Take(IHarnessBackend backend, IEnumerable<string> instances, string name) {
        var bad = new List<string>();
        foreach (var i in instances) {
            var p = await Hx.Call(backend, i, "playerdata/get", new JsonObject { ["diff"] = "snapshot", ["snapshot"] = name }, 60000);
            if (!Hx.Ok(p)) bad.Add($"{i}: playerdata snapshot: {Hx.Err(p)}");
            var s = await Hx.Call(backend, i, "scenedata/get", new JsonObject { ["diff"] = "snapshot", ["snapshot"] = name }, 60000);
            if (!Hx.Ok(s)) bad.Add($"{i}: scenedata snapshot: {Hx.Err(s)}");
        }

        return bad;
    }

    public sealed record Result(List<string> Changes, int Restored, List<string> Remaining, List<string> Errors);

    private sealed record PdChange(string Instance, string Key, JsonNode Before, JsonNode? After);
    private sealed record SdChange(string Instance, string Scene, string Id, string Type, JsonNode Before, JsonNode? After);

    private static bool Scalar(JsonNode? n) => n is JsonValue v && (v.TryGetValue<bool>(out _) || v.TryGetValue<double>(out _));

    private static async Task<(List<PdChange> pd, List<SdChange> sd, List<string> errors)> Diff(IHarnessBackend backend, IEnumerable<string> instances, string name, Mapping? map,
        ISet<string> excludePd, ISet<string> excludeSd, ISet<string>? scenes) {
        var pds = new List<PdChange>();
        var sds = new List<SdChange>();
        var errors = new List<string>();
        foreach (var i in instances) {
            var p = await Hx.Call(backend, i, "playerdata/get", new JsonObject { ["diff"] = "changes", ["snapshot"] = name }, 60000);
            if (!Hx.Ok(p)) errors.Add($"{i}: playerdata diff: {Hx.Err(p)}");
            else foreach (var (k, v) in Hx.R(p)?["changes"] as JsonObject ?? new JsonObject()) {
                var b = v?["before"]; var a = v?["after"];
                if (!Scalar(b) || excludePd.Contains(k) || WorldModel.DriftKeys.Contains(k) || NoisePd.IsMatch(k)) continue;
                if (map != null && !map.Pd.ContainsKey(k)) continue;
                pds.Add(new PdChange(i, k, b!.DeepClone(), a?.DeepClone()));
            }

            var s = await Hx.Call(backend, i, "scenedata/get", new JsonObject { ["diff"] = "changes", ["snapshot"] = name, ["scene"] = "*" }, 60000);
            if (!Hx.Ok(s)) errors.Add($"{i}: scenedata diff: {Hx.Err(s)}");
            else foreach (var (k, v) in Hx.R(s)?["changes"] as JsonObject ?? new JsonObject()) {
                var b = v?["before"]; var a = v?["after"];
                if (!Scalar(b) || !Scalar(a) || excludeSd.Contains(k)) continue; // entries that appeared/vanished: scene loads
                var first = k.IndexOf('|'); var last = k.LastIndexOf('|');
                if (first < 0 || last <= first) continue;
                var scene = k[..first]; var id = k[(first + 1)..last]; var type = k[(last + 1)..];
                if (scenes != null && !scenes.Contains(scene)) continue;
                if (map != null && !map.Items.Contains(k)) continue;
                sds.Add(new SdChange(i, scene, id, type, b!.DeepClone(), a!.DeepClone()));
            }
        }

        return (pds, sds, errors);
    }

    private static string Desc(PdChange c) => $"{c.Instance}: PlayerData {c.Key} is {WorldFlagBatch.Fmt(WorldFlagBatch.Cv(c.After))}, was {WorldFlagBatch.Fmt(WorldFlagBatch.Cv(c.Before))}";
    private static string Desc(SdChange c) => $"{c.Instance}: SceneData {c.Scene}|{c.Id} ({c.Type}) is {WorldFlagBatch.Fmt(WorldFlagBatch.Cv(c.After))}, was {WorldFlagBatch.Fmt(WorldFlagBatch.Cv(c.Before))}";

    /// <summary>
    /// What differs from snapshot `name` now. With restore: world-class PlayerData goes back through the server (/worlddata set pd KEY VALUE PLAYER, so the host's world state and
    /// every client agree), personal PlayerData and SceneData items back through playerdata/set / scenedata/set on that instance; then the diff is repeated and `Remaining` lists
    /// what is still different.
    /// </summary>
    public static async Task<Result> Check(IHarnessBackend backend, string host, IReadOnlyDictionary<string, string> names, IEnumerable<string> instances, string name, Mapping? map,
        ISet<string> excludePd, ISet<string> excludeSd, ISet<string>? scenes, bool restore, int settleMs, CancellationToken ct) {
        var inst = instances.ToList();
        var (pd, sd, errors) = await Diff(backend, inst, name, map, excludePd, excludeSd, scenes);
        var changes = pd.Select(Desc).Concat(sd.Select(Desc)).ToList();
        if (!restore || (pd.Count == 0 && sd.Count == 0)) return new Result(changes, 0, changes.ToList(), errors);
        foreach (var c in pd) {
            var world = map?.Pd.GetValueOrDefault(c.Key) ?? false;
            if (world && names.TryGetValue(c.Instance, out var user)) {
                await Hx.Call(backend, host, "ssmp/command", new JsonObject { ["text"] = $"/worlddata set pd {c.Key} {WorldFlagBatch.Fmt(WorldFlagBatch.Cv(c.Before))} {user}" }, 10000);
            } else {
                await Hx.Call(backend, c.Instance, "playerdata/set", new JsonObject { ["values"] = new JsonObject { [c.Key] = c.Before.DeepClone() } }, 30000);
            }
        }

        foreach (var g in sd.GroupBy(c => (c.Instance, c.Scene, c.Type))) {
            var values = new JsonObject();
            // one call per (scene, type): a bool and an int item can share an id (the plugin picks the item type from the JSON type of the value)
            foreach (var c in g) values[c.Id] = c.Before.DeepClone();
            await Hx.Call(backend, g.Key.Instance, "scenedata/set", new JsonObject { ["scene"] = g.Key.Scene, ["values"] = values }, 30000);
        }

        await Task.Delay(settleMs, ct);
        var (pd2, sd2, errors2) = await Diff(backend, inst, name, map, excludePd, excludeSd, scenes);
        var remaining = pd2.Select(Desc).Concat(sd2.Select(Desc)).ToList();
        errors.AddRange(errors2.Where(e => !errors.Contains(e)));
        return new Result(changes, changes.Count(c => !remaining.Contains(c)), remaining, errors);
    }
}
