using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// "originals" scenario step: a DURABLE record of the original value of every PlayerData flag / SceneData item that a boss test is going to change
/// (defeatedFlag, encounteredFlag, blackThreadWorld-style world toggles, required flags, the arena's Battle Scene item), kept in
/// &lt;report dir&gt;/boss-originals/&lt;instance&gt;.json and restored exactly (set, then read back and compared) by boss-restore.
/// Why not just the in-game 'boss-start' snapshot: it lives in game memory (gone with a restart of the game) and every boss-start OVERWRITES it, so a start after
/// an aborted run snapshotted the already changed values as "original" (s24: DefeatedSwampShaman true -> false on the 100% save).
/// Rules: first writer wins per key (an existing journal entry is never replaced, so an aborted run's journal keeps the true original); the journal is deleted only
/// after the read-back matched; any mismatch / wrong slot / instance not in game FAILS the step and keeps the journal.
/// </summary>
public static class Originals {
    public static string PathFor(string instance) => Path.Combine(Program.ReportDir(), "boss-originals", instance + ".json");

    /// <summary>Journal merge: entries already in <paramref name="existing"/> win; returns the keys that were added and the keys kept from the older journal.</summary>
    public static (JsonObject Merged, List<string> Added, List<string> Kept) Merge(JsonObject? existing, JsonObject current, string section) {
        var merged = new JsonObject();
        var added = new List<string>();
        var kept = new List<string>();
        var old = existing?[section] as JsonObject ?? new JsonObject();
        foreach (var (k, v) in old) merged[k] = v?.DeepClone();
        foreach (var (k, v) in current) {
            if (merged.ContainsKey(k)) kept.Add(k);
            else { merged[k] = v?.DeepClone(); added.Add(k); }
        }

        return (merged, added, kept);
    }

    /// <summary>Same JSON value (bool/string exact, numbers numerically).</summary>
    public static bool SameValue(JsonNode? a, JsonNode? b) {
        if (a == null || b == null) return a == null && b == null;
        var na = Hx.Num(a);
        var nb = Hx.Num(b);
        if (na != null && nb != null && a is JsonValue va && b is JsonValue vb && !va.TryGetValue<bool>(out _) && !vb.TryGetValue<bool>(out _)) return Math.Abs(na.Value - nb.Value) < 1e-6;
        return a.ToJsonString() == b.ToJsonString();
    }

    private static async Task<JsonNode?> ReadFlag(IHarnessBackend b, string instance, string name) {
        var r = await Hx.Call(b, instance, "playerdata/get", new JsonObject { ["names"] = new JsonArray(name) }, 30000);
        if (!Hx.Ok(r)) throw new InvalidOperationException($"playerdata/get {name} on {instance}: {Hx.Err(r)}");
        return (Hx.R(r)?["values"] as JsonObject)?[name]?.DeepClone();
    }

    private static async Task<JsonNode?> ReadItem(IHarnessBackend b, string instance, string scene, string id) {
        var r = await Hx.Call(b, instance, "scenedata/get", new JsonObject { ["scene"] = scene, ["id"] = id }, 30000);
        if (!Hx.Ok(r)) throw new InvalidOperationException($"scenedata/get {scene}|{id} on {instance}: {Hx.Err(r)}");
        return Hx.R(r)?["storedValue"]?.DeepClone();
    }

    /// <summary>boss-start, before the first change: records the current values of flags and items (first writer wins).</summary>
    public static async Task<JsonObject> Record(IHarnessBackend b, string instance, IEnumerable<string> flags, IEnumerable<string> items, string tag, Action<string> log) {
        var path = PathFor(instance);
        JsonObject? existing = null;
        if (File.Exists(path)) {
            try { existing = JsonNode.Parse(File.ReadAllText(path)) as JsonObject; } catch (Exception e) { log($"unreadable journal {path} ({e.Message}): it is kept as {path}.bad and a new one is started"); File.Move(path, path + ".bad", true); }
        }

        var prof = await ReadFlag(b, instance, "profileID");
        var curFlags = new JsonObject();
        foreach (var f in flags.Where(f => f.Length > 0).Distinct(StringComparer.Ordinal)) {
            var v = await ReadFlag(b, instance, f);
            if (v != null) curFlags[f] = new JsonObject { ["value"] = v };
            else log($"{f}: not a PlayerData field here, not recorded");
        }

        var curItems = new JsonObject();
        foreach (var it in items.Where(i => i.Contains('|') && !i.EndsWith('|')).Distinct(StringComparer.Ordinal)) {
            var parts = it.Split('|', 2);
            var v = await ReadItem(b, instance, parts[0], parts[1]);
            curItems[it] = new JsonObject { ["value"] = v, ["existed"] = v != null };
        }

        var (mf, addedF, keptF) = Merge(existing, curFlags, "flags");
        var (mi, addedI, keptI) = Merge(existing, curItems, "items");
        var stale = new List<string>();
        foreach (var k in keptF) if (!SameValue(((JsonObject?) mf[k])?["value"], ((JsonObject?) curFlags[k])?["value"])) stale.Add($"{k}: original {((JsonObject?) mf[k])?["value"]?.ToJsonString()}, now {((JsonObject?) curFlags[k])?["value"]?.ToJsonString()}");
        foreach (var k in keptI) if (!SameValue(((JsonObject?) mi[k])?["value"], ((JsonObject?) curItems[k])?["value"])) stale.Add($"{k}: original {((JsonObject?) mi[k])?["value"]?.ToJsonString()}, now {((JsonObject?) curItems[k])?["value"]?.ToJsonString()}");
        var journal = new JsonObject {
            ["instance"] = instance, ["profileID"] = existing?["profileID"]?.DeepClone() ?? prof, ["firstRecorded"] = existing?["firstRecorded"]?.DeepClone() ?? DateTime.UtcNow.ToString("o"),
            ["lastTag"] = tag, ["flags"] = mf, ["items"] = mi
        };
        Hx.WriteAtomic(path, journal.ToJsonString(Json.Compact));
        if (existing != null) log($"journal of an earlier, unrestored run found: its original values are KEPT ({keptF.Count + keptI.Count} key(s)); {stale.Count} differ from the current (changed by the aborted run): {string.Join("; ", stale)}");
        log($"recorded originals on {instance} (slot {prof?.ToJsonString()}): {addedF.Count} flag(s) + {addedI.Count} item(s) new, {keptF.Count + keptI.Count} kept -> {path}");
        return new JsonObject { ["journal"] = path, ["added"] = addedF.Count + addedI.Count, ["kept"] = keptF.Count + keptI.Count, ["stale"] = new JsonArray(stale.Select(s => (JsonNode?) JsonValue.Create(s)).ToArray()), ["resumed"] = existing != null };
    }

    /// <summary>boss-restore: sets every journalled value back, reads it back, compares. Returns { ok, flags (name -> original), mismatches, notes }; the journal is deleted only when ok.</summary>
    public static async Task<JsonObject> Restore(IHarnessBackend b, string instance, Action<string> log) {
        var path = PathFor(instance);
        var result = new JsonObject { ["ok"] = true, ["flags"] = new JsonObject(), ["mismatches"] = new JsonArray(), ["notes"] = new JsonArray() };
        var mism = (JsonArray) result["mismatches"]!;
        var notes = (JsonArray) result["notes"]!;
        void Bad(string m) { result["ok"] = false; mism.Add(m); log("RESTORE FAILED: " + m); }
        if (!File.Exists(path)) { notes.Add("no journal: nothing recorded for " + instance); log("no originals journal for " + instance); return result; }
        JsonObject journal;
        try { journal = (JsonObject) JsonNode.Parse(File.ReadAllText(path))!; } catch (Exception e) { Bad($"journal {path} unreadable: {e.Message}"); return result; }
        var flags = journal["flags"] as JsonObject ?? new JsonObject();
        foreach (var (k, v) in flags) ((JsonObject) result["flags"]!)[k] = v?["value"]?.DeepClone();
        try {
            var prof = await ReadFlag(b, instance, "profileID");
            var jprof = journal["profileID"];
            if (jprof != null && prof != null && !SameValue(jprof, prof)) { Bad($"{instance} is in save slot {prof.ToJsonString()} but the journal belongs to slot {jprof.ToJsonString()}: nothing written (journal kept {path})"); return result; }
            if (flags.Count > 0) {
                var values = new JsonObject();
                foreach (var (k, v) in flags) values[k] = v?["value"]?.DeepClone();
                var set = await Hx.Call(b, instance, "playerdata/set", new JsonObject { ["values"] = values }, 30000);
                if (!Hx.Ok(set)) Bad($"playerdata/set on {instance}: {Hx.Err(set)}");
                foreach (var (k, v) in flags) {
                    var now = await ReadFlag(b, instance, k);
                    if (!SameValue(now, v?["value"])) Bad($"{k}: original {v?["value"]?.ToJsonString()}, after the restore {now?.ToJsonString()}");
                }
            }

            foreach (var (k, v) in journal["items"] as JsonObject ?? new JsonObject()) {
                var parts = k.Split('|', 2);
                if ((bool?) v?["existed"] != true) { notes.Add($"{k}: did not exist originally, left alone"); continue; }
                var set = await Hx.Call(b, instance, "scenedata/set", new JsonObject { ["scene"] = parts[0], ["values"] = new JsonObject { [parts[1]] = v!["value"]!.DeepClone() } }, 30000);
                if (!Hx.Ok(set)) { Bad($"scenedata/set {k} on {instance}: {Hx.Err(set)}"); continue; }
                var now = await ReadItem(b, instance, parts[0], parts[1]);
                if (!SameValue(now, v["value"])) Bad($"{k}: original {v["value"]?.ToJsonString()}, after the restore {now?.ToJsonString()}");
            }
        } catch (InvalidOperationException e) {
            Bad(e.Message + $" (journal kept {path}: run boss-restore again once the instance is in the game)");
        }

        if ((bool?) result["ok"] == true) { File.Delete(path); log($"restored and verified {flags.Count} flag(s) on {instance}; journal removed"); }
        else log($"journal KEPT: {path}");
        return result;
    }
}
