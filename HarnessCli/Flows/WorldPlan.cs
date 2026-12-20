using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>One synced key the world matrix covers. Mode = ledger kind: world (PlayerData, world class), personal (PlayerData, personal class),
/// items (persistent scene item, world class), pitems (persistent scene item, personal class). VType = bool | int | float.</summary>
internal sealed record WorldKey(string Mode, string Key, string VType, string? Scene = null) {
    public string Unit => $"world:{Mode}:{Key}";
}

/// <summary>A key (or a whole group of keys) that is NOT in the plan, always with the reason: nothing is dropped silently.</summary>
internal sealed record WorldExclusion(string Section, string Key, string Reason);

/// <summary>A batch = one flow step: keys of one mode (items: whole scenes, each scene loaded once per batch). Index is stable over tiers (shards and resume use it).</summary>
internal sealed record WorldChunk(string Mode, string Label, int Index, List<WorldKey> Keys);

/// <summary>
/// Every synced key from SSMP's SSMP/Resource/save-data.json (the real sync mapping: playerData fields, persistentBoolItems, persistentIntItems) turned into
/// plannable units, plus the exclusions with their reasons. Shared by `gen-plan world-matrix` and `harness coverage`.
/// </summary>
internal sealed class WorldModel {
    public const string DefaultSaveData = "/srv/workspace/repos/SSMP/SSMP/SSMP/Resource/save-data.json";
    public static readonly string[] Modes = ["world", "personal", "items", "pitems"];
    public static string ModeTitle(string m) => m switch { "world" => "PlayerData world", "personal" => "PlayerData personal", "items" => "scene items world", "pitems" => "scene items personal", _ => m };

    /// <summary>PlayerData keys the game changes on its own over time (timers/play time): an exact before/after comparison gives false failures, so they are not planned and
    /// not compared by world-flag-batch. Explicit list: add a key here when a personal/world check fails only because it drifted.</summary>
    public static readonly HashSet<string> DriftKeys = new(StringComparer.Ordinal) { "CrawbellTimer", "GrowstoneTimer", "grubFarmerTimer", "splinterQueenSproutTimer", "playTime" };

    public List<WorldKey> Keys { get; } = new();
    public List<WorldExclusion> Excluded { get; } = new();
    public string Source { get; private set; } = "";
    /// <summary>All entries in the mapping per section (synced or not), for the reconciliation line.</summary>
    public Dictionary<string, int> MappingCounts { get; } = new();

    public static string DefaultPath(string? repo) => repo != null ? Path.Combine(repo, "SSMP", "Resource", "save-data.json") : DefaultSaveData;

    public static WorldModel Load(string path, SaveClasses? classes, bool includeSession) {
        var m = new WorldModel { Source = path };
        var doc = JsonNode.Parse(File.ReadAllText(path).TrimStart('\uFEFF'))!;
        var pd = doc["playerData"] as JsonObject ?? new JsonObject();
        m.MappingCounts["playerData"] = pd.Count;
        foreach (var (name, node) in pd) {
            var o = node as JsonObject;
            var vt = (string?) o?["VarType"] ?? "?";
            var cls = (string?) o?["Class"] ?? "personal";
            var mode = cls == "world" ? "world" : "personal";
            if ((bool?) o?["Sync"] != true) { m.Excluded.Add(new("playerData", name, "Sync=false in save-data.json (not synced)")); continue; }
            if (DriftKeys.Contains(name)) { m.Excluded.Add(new("playerData", name, "timer-like key the game changes on its own over time (WorldModel.DriftKeys): exact comparison would fail spuriously")); continue; }
            var t = vt switch { "System.Boolean" => "bool", "System.Int32" => "int", "System.Single" => "float", _ => null };
            if (t == null) { m.Excluded.Add(new("playerData", name, $"type {vt} is not a scalar bool/int/float: needs a dedicated check (set via playerdata/set not supported)")); continue; }
            if (mode == "world" && !includeSession && classes != null && classes.PlayerData.TryGetValue(name, out var f) && f.Merge == "session") {
                m.Excluded.Add(new("playerData", name, "merge=session: session-scoped world value, not carried to a late joiner (opt in with --include-session)"));
                continue;
            }

            m.Keys.Add(new WorldKey(mode, name, t));
        }

        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (arr, t) in new[] { ("persistentBoolItems", "bool"), ("persistentIntItems", "int") }) {
            var list = (doc[arr] as JsonArray ?? []).OfType<JsonObject>().ToList();
            m.MappingCounts[arr] = list.Count;
            foreach (var e in list) {
                var scene = (string?) e["Key"]?["sceneName"] ?? "";
                var id = (string?) e["Key"]?["id"] ?? "";
                var v = e["Value"] as JsonObject;
                var plain = $"{scene}|{id}";
                var key = plain;
                if ((bool?) v?["Sync"] != true) { m.Excluded.Add(new(arr, key, "Sync=false in save-data.json (not synced)")); continue; }
                if (id.Contains('"') || id.Contains(',') || scene.Length == 0) { m.Excluded.Add(new(arr, key, "id contains a quote/comma or the scene is empty: cannot be passed through the flow/server command")); continue; }
                // bool+int twins (same scene|id, e.g. Under_18|Lava Box): the first type keeps the plain key, the twin is "Scene|id|int" (WorldFlagBatch.ItemParts); reads key on (scene, id, type)
                if (!seenItems.Add(plain)) {
                    key = $"{plain}|{t}";
                    if (!seenItems.Add(key)) { m.Excluded.Add(new(arr, plain, "duplicate scene|id|type entry in the mapping")); continue; }
                }
                m.Keys.Add(new WorldKey((string?) v?["Class"] == "world" ? "items" : "pitems", key, t, scene));
            }
        }

        foreach (var (name, n) in new[] { ("geoRocks", doc["geoRocks"] as JsonArray), ("stringListVariables", doc["stringListVariables"] as JsonArray), ("vectorListVariables", doc["vectorListVariables"] as JsonArray), ("intListVariables", doc["intListVariables"] as JsonArray) }) {
            if (n == null) continue;
            m.MappingCounts[name] = n.Count;
            if (n.Count > 0) m.Excluded.Add(new(name, $"({n.Count} entries)", name == "geoRocks" ? "geo rocks: value = hits left, needs a hit-the-rock check, not a flag toggle" : "list variable: needs a dedicated list-sync check"));
        }

        m.Keys.Sort((x, y) => { var c = string.CompareOrdinal(x.Mode, y.Mode); return c != 0 ? c : string.CompareOrdinal(x.Key, y.Key); });
        return m;
    }

    /// <summary>Stable batches over ALL keys of the given modes. PlayerData: fixed-size chunks of the sorted names. Items: whole scenes up to itemBatch keys (a bigger scene is split).</summary>
    public List<WorldChunk> Chunks(IEnumerable<string> modes, int worldBatch, int personalBatch, int itemBatch) {
        var res = new List<WorldChunk>();
        foreach (var mode in Modes.Where(modes.Contains)) {
            var keys = Keys.Where(k => k.Mode == mode).ToList();
            var label = mode switch { "world" => "pd-world", "personal" => "pd-personal", "items" => "items-world", _ => "items-personal" };
            var groups = new List<List<WorldKey>>();
            if (mode is "world" or "personal") {
                var n = Math.Max(1, mode == "world" ? worldBatch : personalBatch);
                for (var i = 0; i < keys.Count; i += n) groups.Add(keys.Skip(i).Take(n).ToList());
            } else {
                var cap = Math.Max(1, itemBatch);
                var cur = new List<WorldKey>();
                foreach (var sc in keys.GroupBy(k => k.Scene!).OrderBy(g => g.Key, StringComparer.Ordinal)) {
                    var ks = sc.OrderBy(k => k.Key, StringComparer.Ordinal).ToList();
                    if (cur.Count > 0 && cur.Count + ks.Count > cap) { groups.Add(cur); cur = new(); }
                    for (var i = 0; i < ks.Count; i += cap) {
                        var piece = ks.Skip(i).Take(cap).ToList();
                        if (cur.Count > 0 && cur.Count + piece.Count > cap) { groups.Add(cur); cur = new(); }
                        cur.AddRange(piece);
                    }
                }

                if (cur.Count > 0) groups.Add(cur);
            }

            for (var i = 0; i < groups.Count; i++) res.Add(new WorldChunk(mode, label, i, groups[i]));
        }

        return res;
    }

    /// <summary>Seconds one key takes: its ledger average, else the per-mode default (tiers.json worldSecondsPerKey).</summary>
    public static (double secs, bool known) Seconds(WorldKey k, LedgerStore ledger, TierConfig cfg) {
        if (Hx.Num(ledger.Get(k.Unit)?["avgMs"]) is { } ms && ms > 0) return (ms / 1000.0, true);
        var d = Hx.Num(cfg.Doc["worldSecondsPerKey"]?[k.Mode]) ?? k.Mode switch { "world" => 3.0, "personal" => 0.4, "items" => 1.5, _ => 0.5 };
        return (d, false);
    }

    /// <summary>Estimated seconds of a set of chunks: per key (ledger/default), plus the batch overhead, the late-join rejoin and scene loads where no ledger timing exists yet.</summary>
    public static double EstimateSeconds(IEnumerable<WorldChunk> chunks, LedgerStore ledger, TierConfig cfg, int rejoinEvery, int clientCount) {
        double total = 0;
        var sceneLoad = Hx.Num(cfg.Doc["worldSceneLoadSeconds"]) ?? 10;
        foreach (var c in chunks) {
            var parts = c.Keys.Select(k => Seconds(k, ledger, cfg)).ToList();
            total += parts.Sum(p => p.secs);
            var unknown = parts.Count(p => !p.known) / (double) Math.Max(1, parts.Count);
            total += unknown * (cfg.WorldBatchOverheadSeconds + (rejoinEvery > 0 && c.Index % rejoinEvery == 0 ? cfg.WorldRejoinSeconds : 0));
            // items: every scene is loaded once per batch on the clients that have no SceneData entry yet (worst case), once on the host when its save lacks the entry.
            if (c.Mode is "items") total += unknown * c.Keys.Select(k => k.Scene).Distinct().Count() * sceneLoad * Math.Max(1, clientCount) * 0.5;
        }

        return total;
    }
}
