using System.Globalization;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// world-flag-batch: a batch of synced keys in one step (values bool | int | float, parallel var `types`).
///  mode=world: PlayerData world keys: set on the server (/worlddata set pd, per player) to a changed value, assert on every client live and on a late joiner
///    (the first client leaves and rejoins), then restore every player's own before-value.
///  mode=personal: PlayerData personal keys: set locally on the host (playerdata/set); the clients must keep their own value, also after the first client rejoins.
///  mode=items: persistent scene items of class world (keys "Scene|id"): server /worlddata set; clients live + late joiner = server value. Keys are grouped by scene:
///    a scene is loaded at most once per batch and instance (only where SceneData has no entry yet).
///  mode=pitems: personal-class scene items: scenedata/set on the host only; clients unaffected live and after the rejoin.
/// With a rejoin and saveMerge (default true) the late joiner also SAVES (to-main-menu) and its slot file is read back with the plugin's read-only save/read:
/// per key the written value must equal the design's merge (own || server for or/bundle-adopted/items bools, max, session value, own for bundle not adopted,
/// the live value for personal) = the `save-merge` check; after the restore the joiner saves once more and the file is verified again (`save-restore` check).
/// Every changed key's before-value is journalled to disk first (world-journal/HOST.json) and restored exactly afterwards; a journal left by a crashed run is restored
/// before the next batch starts. Server-wide sets affect every pair: run these batches one after the other (the session plan does not pool them).
/// </summary>
internal sealed class WorldFlagBatch(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    private string V(string n, string d = "") => Hx.Var(vars, n, d);
    private static bool IsItems(string mode) => mode is "items" or "pitems";
    private static bool IsLocal(string mode) => mode is "personal" or "pitems";

    /// <summary>A key whose own value a client keeps: personal ones, except the host's rolls (those are expected like the host's value).</summary>
    internal static bool KeepsOwn(string mode, string key) => IsLocal(mode) && !(mode == "personal" && WorldModel.SharedRolls.Contains(key));

    /// <summary>Why a saved file gives no verdict for this key (null: it does).</summary>
    internal static string? NoSaveVerdict(string mode, string key) => !IsItems(mode) && WorldModel.TimePassesKeys.Contains(key)
        ? "no verdict: the game's TimePasses changes this field at the quit to the menu" : null;

    /// <summary>Members of the enum keys (numbers), filled by the reads: a changed value has to be another member, not +1.</summary>
    private readonly Dictionary<string, List<double>> enumMembers = new(StringComparer.Ordinal);

    internal static object? NextMember(object? cur, IReadOnlyList<double> members) =>
        cur is double d && members.Where(m => !Eq(m, d)).ToList() is { Count: > 0 } others ? others.FirstOrDefault(m => m > d, others[0]) : null;

    // ---- values: bool or double (int/float) ----
    internal static object? Cv(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<double>(out var d) ? d : null) : null;
    internal static bool Eq(object? a, object? b) => a is bool x && b is bool y ? x == y : a is double p && b is double q ? Math.Abs(p - q) < 1e-3 : a == null && b == null;
    internal static string Fmt(object? v) => v is bool b ? (b ? "true" : "false") : v is double d ? d.ToString("R", CultureInfo.InvariantCulture) : "null";
    internal static JsonNode? ToJson(object? v, string vtype) => v is bool b ? JsonValue.Create(b) : v is double d ? (vtype == "int" ? JsonValue.Create((int) Math.Round(d)) : JsonValue.Create(d)) : null;
    /// <summary>A different value of the same type: bool toggled, int +1 (-1 at the top of the item range), float +1.</summary>
    internal static object? Next(object? cur, string vtype) => cur switch { bool b => !b, double d when vtype == "int" => d >= 250 ? d - 1 : d + 1, double d => d + 1, _ => null };

    /// <summary>Value type per key (bool | int | float), set from the plan's `types` (and the journal): scene item reads/writes key on (scene, id, type).</summary>
    private readonly Dictionary<string, string> keyTypes = new(StringComparer.Ordinal);

    /// <summary>Item key "Scene|id" or, for the int twin of a bool item with the same id, "Scene|id|int" (also "|bool"): (scene, id).</summary>
    internal static (string scene, string id) ItemParts(string key) {
        var p = key.Split('|', 2);
        var id = p.Length > 1 ? p[1] : "";
        foreach (var t in new[] { "|bool", "|int" }) if (id.EndsWith(t, StringComparison.Ordinal)) { id = id[..^t.Length]; break; }
        return (p[0], id);
    }

    private static string JournalPath(string host) => Path.Combine(Program.ReportDir(), "world-journal", host + ".json");

    private sealed class Entry {
        public string Key = "", VType = "bool";
        public object? Target;
        public Dictionary<string, object?> Before = new();
    }

    public async Task<int> Run() {
        var host = V("hostInstance", "pc-a");
        var clients = Hx.ListVar(vars, "clients");
        if (clients.Count == 0) clients = [V("clientInstance", "pc-a-2")];
        var mode = V("mode", "world");
        var keys = Hx.ListVar(vars, "keys");
        if (keys.Count == 0) throw new CliError("world-flag-batch needs --var keys=a,b,c");
        var types = Hx.ListVar(vars, "types");
        // no (or too short) `types`: the twin suffix of an item key ("Scene|id|int") still names its type; reading the bool twin of an int item is how a restore goes wrong
        string TypeOf(int i) => i < types.Count ? types[i] : keys[i].EndsWith("|int", StringComparison.Ordinal) ? "int" : "bool";
        var vtypes = keys.Select((k, i) => (k, t: TypeOf(i))).ToDictionary(x => x.k, x => x.t, StringComparer.Ordinal);
        // timer-like PlayerData keys drift on their own: no exact comparison (plans generated before the exclusion may still list them)
        var drift = IsItems(mode) ? [] : keys.Where(WorldModel.DriftKeys.Contains).ToList();
        if (drift.Count > 0) {
            keys = keys.Where(k => !drift.Contains(k)).ToList();
            FlowContext.Result.Issues.Add($"not compared (timer-like, changes on its own): {string.Join(", ", drift)}");
            if (keys.Count == 0) { output.WriteLine("PASS nothing to compare: only timer-like keys"); return 0; }
        }

        foreach (var (k, t) in vtypes) keyTypes[k] = t;
        var rejoin = Hx.BoolVar(vars, "rejoin", !IsLocal(mode));
        var res = FlowContext.Result;
        var batchSw = System.Diagnostics.Stopwatch.StartNew();
        var connected = await Hx.Connected(backend);
        var all = new List<string> { host };
        all.AddRange(clients);
        foreach (var i in all) if (!connected.Contains(i)) throw new CliError($"instance {i} not connected");
        var names = new Dictionary<string, string>();
        foreach (var i in all) names[i] = (string?) Hx.R(await Hx.Call(backend, i, "ssmp/status", null, 10000))?["username"] ?? i;
        if (Hx.BoolVar(vars, "ownServer", false)) {
            var seen = (int?) Hx.R(await Hx.Call(backend, host, "ssmp/status", null, 10000))?["playerCount"];
            if (seen > clients.Count)
                throw new CliError($"{host}'s server has {seen} other players, the batch names {clients.Count}: its server-wide sets would reach games outside this pair (one server per pair)");
        }

        // The late joiner saves into rejoinSlot: that must be the slot it plays now, else the batch writes into another game's save. Before anything is written.
        if (rejoin) {
            var want = int.TryParse(V("rejoinSlot", "2"), out var w) ? w : 0;
            var has = await SlotLocks.LoadedSlot(backend, clients[0]);
            if (has != want)
                throw new CliError($"rejoinSlot={V("rejoinSlot", "2")}, but {clients[0]} has {(has == null ? "no slot" : $"slot {has}")} loaded: the batch would load and save another save. " +
                                   "Give the slot the probe plays in (nothing was written)");
            if (await new SlotLocks().HostPort(backend, host) is { } hosted && V("port", "26960") != hosted.ToString(CultureInfo.InvariantCulture))
                throw new CliError($"port={V("port", "26960")}, but {host} hosts on {hosted}: the late joiner would join another pair's server (nothing was written)");
        }

        var failures = new List<string>();
        void Fail(string s) { failures.Add(s); }
        var gate = V("itemSceneGate", "left1");
        var loaded = new HashSet<string>(StringComparer.Ordinal); // "instance|scene" loaded in this batch
        var probe = clients[0];

        // ---- a journal left by a crashed batch: restore it first (exact before-values) ----
        var jpath = JournalPath(host);
        if (File.Exists(jpath)) {
            try {
                var old = (JsonObject) JsonNode.Parse(File.ReadAllText(jpath))!;
                var bad = await RestoreJournal(old, host, names);
                res.Issues.Add($"recovered an unrestored batch from {jpath} ({(old["entries"] as JsonArray)?.Count} key(s), mode {old["mode"]}): {(bad.Count == 0 ? "restored exactly" : "RESTORE MISMATCH " + string.Join("; ", bad.Take(5)))}");
                if (bad.Count == 0) File.Delete(jpath); else failures.Add("journal restore mismatch: " + string.Join("; ", bad.Take(5)));
            } catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidCastException) {
                failures.Add($"could not recover journal {jpath}: {e.Message}");
            }
        }

        // ---- baselines ----
        var baseline = new Dictionary<string, Dictionary<string, object?>>();
        foreach (var i in all) baseline[i] = await Read(i, mode, keys);
        var notInScene = new List<string>();
        var prime = new WorldPrime.Outcome(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        if (IsItems(mode)) {
            // The host's baseline is the before-value that must be restored: where it has no entry, the room is visited and left, which is what writes it.
            var missing = keys.Where(k => baseline[host][k] == null).ToList();
            var values = new Dictionary<string, object?>();
            prime = await WorldPrime.Visit(backend, host, missing, k => keyTypes.GetValueOrDefault(k, "bool"), ks => Read(host, mode, ks), values,
                PlanGen.UnloadableScenes(), Hx.IntVar(vars, "settleMs", 2000));
            foreach (var (k, v) in values) baseline[host][k] = v;
        }

        // broad before-snapshot on every instance: all PlayerData + all SceneData; diffed after the restore (unplanned side effects)
        var diffCheck = Hx.BoolVar(vars, "diffCheck", true) && Hx.BoolVar(vars, "restore", true);
        var snapName = "wfb-" + host;
        if (diffCheck) foreach (var p in await WorldDiff.Take(backend, all, snapName)) { res.Issues.Add("before-snapshot: " + p); diffCheck = false; }

        var slot = V("rejoinSlot", "2");
        var saveMerge = rejoin && Hx.BoolVar(vars, "saveMerge", true);
        var adopt = Hx.BoolVar(vars, "adoptStory", false);
        var saveClasses = SaveClasses.Load(null, null);
        SaveSnap? file0 = null, preFile = null, postFile = null, finalFile = null;
        Dictionary<string, object?>? lateNow = null;
        if (saveMerge) file0 = await ReadSave(probe, slot, mode, keys, "batch start");

        var entries = new List<Entry>();
        var skipped = new List<string>();
        foreach (var k in keys) {
            var b = baseline[host][k];
            if (b == null) { if (IsItems(mode)) notInScene.Add(k); else skipped.Add(k); continue; }
            var e = new Entry { Key = k, VType = vtypes[k], Target = enumMembers.TryGetValue(k, out var members) ? NextMember(b, members) : Next(b, vtypes[k]) };
            if (e.Target == null) { skipped.Add(k); continue; }
            foreach (var i in all) e.Before[i] = baseline[i].GetValueOrDefault(k);
            entries.Add(e);
        }

        if (skipped.Count > 0) failures.Add($"unreadable on {host} (not a bool/int/float PlayerData field): {string.Join(", ", skipped.Take(8))}{(skipped.Count > 8 ? " ..." : "")}");
        var target = entries.ToDictionary(e => e.Key, e => e.Target, StringComparer.Ordinal);
        var liveOk = 0;
        var lateOk = 0;
        var seq = await backend.LatestEventSeq();

        // ---- journal (before any change) ----
        var journal = new JsonObject {
            ["mode"] = mode, ["host"] = host, ["at"] = DateTime.UtcNow.ToString("o"),
            ["entries"] = new JsonArray(entries.Select(e => (JsonNode) new JsonObject {
                ["key"] = e.Key, ["type"] = e.VType,
                ["before"] = new JsonObject(e.Before.Select(kv => KeyValuePair.Create(kv.Key, ToJson(kv.Value, e.VType))))
            }).ToArray())
        };
        if (entries.Count > 0 && Hx.BoolVar(vars, "restore", true)) Hx.WriteAtomic(jpath, journal.ToJsonString(Json.Compact));

        // ---- change ----
        if (entries.Count > 0) {
            if (mode == "personal") {
                var values = new JsonObject();
                foreach (var e in entries) values[e.Key] = ToJson(e.Target, e.VType);
                var set = await Hx.Call(backend, host, "playerdata/set", new JsonObject { ["values"] = values }, 30000);
                if (!Hx.Ok(set)) { Fail("host playerdata/set: " + Hx.Err(set)); target.Clear(); }
            } else if (mode == "pitems") {
                foreach (var g in entries.GroupBy(e => (scene: ItemParts(e.Key).scene, type: e.VType))) {
                    var values = new JsonObject();
                    foreach (var e in g) values[ItemParts(e.Key).id] = ToJson(e.Target, e.VType);
                    var set = await Hx.Call(backend, host, "scenedata/set", new JsonObject { ["scene"] = g.Key.scene, ["values"] = values, ["live"] = false }, 30000);
                    if (!Hx.Ok(set)) { foreach (var e in g) { Fail($"{e.Key}: host scenedata/set: {Hx.Err(set)}"); target.Remove(e.Key); } }
                }
            } else {
                foreach (var e in entries) {
                    foreach (var i in mode == "world" ? all : [host]) {
                        var cmd = mode == "world" ? $"/worlddata set pd {e.Key} {Fmt(e.Target)} {names[i]}" : SceneCmd(e.Key, Fmt(e.Target));
                        var r = await Hx.Call(backend, host, "ssmp/command", new JsonObject { ["text"] = cmd }, 10000);
                        if (!Hx.Ok(r)) Fail($"{e.Key}: {cmd}: {Hx.Err(r)}");
                        await Task.Delay(CommandGapMs, FlowContext.Ct);
                    }
                }
            }
        }

        await Task.Delay(Hx.IntVar(vars, "propagateMs", 3500), FlowContext.Ct);
        // ---- assert live: host took the set; every client has the server value (world) or kept its own (personal) ----
        var liveBad = new HashSet<string>();
        var hostNow = await Read(host, mode, keys);
        foreach (var (k, t) in target) {
            if (!Eq(hostNow.GetValueOrDefault(k), t)) { liveBad.Add(k); Fail($"{k}: host did not take the set (is {Fmt(hostNow.GetValueOrDefault(k))}, expected {Fmt(t)})"); }
        }

        foreach (var c in clients) {
            var now = await Read(c, mode, keys);
            if (mode == "items") {
                // a client that has no SceneData entry for the item yet: load the scene once, then read again
                foreach (var g in target.Keys.Where(k => now.GetValueOrDefault(k) == null).GroupBy(k => ItemParts(k).scene).ToList()) {
                    if (!await LoadScene(c, g.Key, gate, loaded)) continue;
                    foreach (var (k, v) in await Read(c, mode, g.ToList())) now[k] = v;
                }
            }

            foreach (var (k, t) in target) {
                var cur = now.GetValueOrDefault(k);
                var want = KeepsOwn(mode, k) ? baseline[c].GetValueOrDefault(k) : t;
                if (!Eq(cur, want)) { liveBad.Add(k); Fail($"{k}: {(KeepsOwn(mode, k) ? "PERSONAL value changed on" : "not propagated to")} {c} (is {Fmt(cur)}, expected {Fmt(want)})"); }
            }
        }

        liveOk = target.Count - liveBad.Count;

        // ---- late joiner ----
        var lateBad = new HashSet<string>();
        var lateDone = false;
        if (rejoin && target.Count > 0) {
            var fv = new Dictionary<string, string> { ["instance"] = probe, ["slot"] = slot, ["username"] = names[probe], ["address"] = V("address", "127.0.0.1"), ["port"] = V("port", "26960") };
            var r1 = await Program.RunFlowInline(backend, "to-main-menu", new Dictionary<string, string> { ["instance"] = probe }, TextWriter.Null);
            if (r1 == "passed" && saveMerge) preFile = await ReadSave(probe, slot, mode, keys, "after leaving, before the late join");
            var r2 = r1 == "passed" ? await JoinWithRetry(probe, fv, "late join") : "skipped";
            if (r1 != "passed" || r2 != "passed") Fail($"late join of {probe} failed (to-main-menu {r1}, join {r2})");
            else {
                lateDone = true;
                await Task.Delay(2500, FlowContext.Ct);
                var now = await Read(probe, mode, keys);
                if (mode == "items") {
                    foreach (var g in target.Keys.Where(k => now.GetValueOrDefault(k) == null).GroupBy(k => ItemParts(k).scene).ToList()) {
                        loaded.Remove(probe + "|" + g.Key); // a new game session: the scene may be loaded again
                        if (!await LoadScene(probe, g.Key, gate, loaded)) continue;
                        foreach (var (k, v) in await Read(probe, mode, g.ToList())) now[k] = v;
                    }
                }

                lateNow = now;
                foreach (var (k, t) in target) {
                    var cur = now.GetValueOrDefault(k);
                    var expected = KeepsOwn(mode, k) ? baseline[probe].GetValueOrDefault(k) : t;
                    var rule = KeepsOwn(mode, k) ? "personal: own value" : WorldModel.SharedRolls.Contains(k) ? "the host's roll" : "live value after join = host world (ApplyHostWorld)";
                    if (!Eq(cur, expected)) { lateBad.Add(k); Fail($"{k}: late joiner {probe} has {Fmt(cur)}, expected {Fmt(expected)} ({rule})"); }
                }

                // The joiner saves (normal game save on the way to the main menu), then its slot file is read: the merge must be in the file.
                if (saveMerge) {
                    var r3 = await Program.RunFlowInline(backend, "to-main-menu", new Dictionary<string, string> { ["instance"] = probe }, TextWriter.Null);
                    if (r3 == "passed") postFile = await ReadSave(probe, slot, mode, keys, "after the late-join save");
                    else Fail($"save of {probe} (to-main-menu) failed: {r3}");
                    var r4 = await JoinWithRetry(probe, fv, "rejoin after save");
                    if (r4 != "passed") Fail($"rejoin of {probe} after the save check failed: {r4}");
                    else await Task.Delay(2500, FlowContext.Ct);
                }
            }
        }

        lateOk = lateDone ? target.Count - lateBad.Count : 0;

        // ---- restore: every key back to the journalled before-value, then verify exactly ----
        var restoreBad = new List<string>();
        if (entries.Count > 0 && Hx.BoolVar(vars, "restore", true)) {
            restoreBad = await RestoreJournal(journal, host, names);
            if (restoreBad.Count > 0) { await Task.Delay(1500, FlowContext.Ct); restoreBad = await RestoreJournal(journal, host, names); }
            if (restoreBad.Count == 0) { try { File.Delete(jpath); } catch (IOException) { } }
            else foreach (var rb in restoreBad.Take(10)) Fail("RESTORE MISMATCH (journal kept at " + jpath + "): " + rb);
        }

        // ---- everything else that differs from the before-snapshot (side effects of a planned key, values the game reset, per-player values) ----
        if (diffCheck && entries.Count > 0) {
            var planned = entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            var excPd = IsItems(mode) ? new HashSet<string>() : planned;
            var excSd = IsItems(mode) ? entries.Select(e => { var (sc, id) = ItemParts(e.Key); return $"{sc}|{id}|{e.VType}"; }).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
            var scenes = IsItems(mode) ? entries.Select(e => ItemParts(e.Key).scene).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
            var d = await WorldDiff.Check(backend, host, names, all, snapName, WorldDiff.LoadMapping(), excPd, excSd, scenes, Hx.BoolVar(vars, "unplannedRestore", true), Hx.IntVar(vars, "propagateMs", 3500), FlowContext.Ct);
            foreach (var er in d.Errors) res.Issues.Add("unplanned-change check: " + er);
            foreach (var c in d.Changes.Take(15)) res.Issues.Add($"UNPLANNED CHANGE ({(d.Remaining.Contains(c) ? "NOT restored" : "restored")}): {c}");
            if (d.Changes.Count > 15) res.Issues.Add($"... and {d.Changes.Count - 15} more unplanned change(s)");
            res.Metrics["unplannedChanges"] = d.Changes.Count;
            foreach (var r in d.Remaining.Take(10)) Fail("unplanned change not restored: " + r);
        }

        // ---- save-merge verdicts per key (file after the late-join save) ----
        var saveVerdict = new Dictionary<string, (bool pass, bool skipped, string detail)>(StringComparer.Ordinal);
        string? MergeOf(string k) => mode == "world" && saveClasses.PlayerData.TryGetValue(k, out var f) ? f.Merge : null;
        if (saveMerge && lateDone) {
            foreach (var k in target.Keys) {
                var merge = MergeOf(k);
                var rule = IsLocal(mode) ? "personal: live" : mode == "items" ? "item: or/max" : merge ?? "unknown";
                if (NoSaveVerdict(mode, k) is { } why) { saveVerdict[k] = (true, true, why); continue; }
                if (postFile == null || preFile == null && file0 == null) { saveVerdict[k] = (false, true, "save file not readable (save/read failed)"); continue; }
                var own = (preFile ?? file0)!.Values.GetValueOrDefault(k);
                var got = postFile.Values.GetValueOrDefault(k);
                var live = lateNow?.GetValueOrDefault(k);
                var exp = SavedExpectation(mode, merge, adopt, own, target[k], live);
                if (exp == null) { saveVerdict[k] = (true, true, $"no expectation for rule {rule}"); continue; }
                if (got == null) {
                    saveVerdict[k] = own == null ? (true, true, "absent from the file before and after (item not in the joiner's save)") : (false, false, $"{k} missing from the saved file (own {Fmt(own)})");
                    if (!saveVerdict[k].pass) Fail($"{k}: saved file lacks the key (own {Fmt(own)})");
                    continue;
                }
                var ok = Eq(got, exp);
                saveVerdict[k] = (ok, false, ok ? $"saved {Fmt(got)} = {rule}(own {Fmt(own)}, server {Fmt(target[k])}{(IsLocal(mode) ? $", live {Fmt(live)}" : "")})" : $"saved {Fmt(got)}, expected {Fmt(exp)} = {rule}(own {Fmt(own)}, server {Fmt(target[k])}{(IsLocal(mode) ? $", live {Fmt(live)}" : "")}, adopt {adopt})");
                if (!ok) Fail($"{k}: save-merge: {saveVerdict[k].detail}");
            }
        }

        // ---- restore on disk: the live values are restored (above); the joiner saves again and the file is verified. Or/max merges cannot lower an own value on disk by design. ----
        var restoreVerdict = new Dictionary<string, (bool pass, bool skipped, string detail)>(StringComparer.Ordinal);
        if (saveMerge && lateDone && postFile != null && entries.Count > 0 && Hx.BoolVar(vars, "restore", true) && Hx.BoolVar(vars, "saveRestoreCheck", true)) {
            var r5 = await Program.RunFlowInline(backend, "to-main-menu", new Dictionary<string, string> { ["instance"] = probe }, TextWriter.Null);
            if (r5 == "passed") finalFile = await ReadSave(probe, slot, mode, keys, "after the restore save");
            else Fail($"save of {probe} after the restore failed: {r5}");
            var fv2 = new Dictionary<string, string> { ["instance"] = probe, ["slot"] = slot, ["username"] = names[probe], ["address"] = V("address", "127.0.0.1"), ["port"] = V("port", "26960") };
            var r6 = await JoinWithRetry(probe, fv2, "rejoin after restore");
            if (r6 != "passed") Fail($"rejoin of {probe} after the restore save failed: {r6}");
            else await Task.Delay(2500, FlowContext.Ct);
            var changedOnDisk = new List<string>();
            foreach (var e in entries) {
                var k = e.Key;
                if (finalFile == null) { restoreVerdict[k] = (false, true, "save file not readable"); continue; }
                if (NoSaveVerdict(mode, k) is { } why) { restoreVerdict[k] = (true, true, why); continue; }
                var merge = MergeOf(k);
                var before = e.Before.GetValueOrDefault(IsLocal(mode) ? probe : host);
                var exp = SavedExpectation(mode, merge, adopt, postFile.Values.GetValueOrDefault(k), before, KeepsOwn(mode, k) ? baseline[probe].GetValueOrDefault(k) : before);
                var got = finalFile.Values.GetValueOrDefault(k);
                var orig = file0?.Values.GetValueOrDefault(k);
                var diffOrig = file0 != null && !Eq(got, orig);
                if (diffOrig) changedOnDisk.Add(k);
                if (exp == null || got == null) { restoreVerdict[k] = (true, true, exp == null ? "no expectation" : "absent in the file"); continue; }
                var ok = Eq(got, exp);
                restoreVerdict[k] = (ok, false, $"{(ok ? "on disk" : "ON DISK MISMATCH")} {Fmt(got)}, expected {Fmt(exp)} (merge of the restored live value {Fmt(before)}){(diffOrig ? $"; differs from the file at batch start ({Fmt(orig)}): an or/max/session merge cannot undo it" : "")}");
                if (!ok) Fail($"{k}: save-restore: {restoreVerdict[k].detail}");
            }

            if (changedOnDisk.Count > 0)
                res.Issues.Add($"NOTE: the joiner's slot {slot} file on disk differs from its state at the batch start for {changedOnDisk.Count} key(s) ({string.Join(", ", changedOnDisk.Take(5))}{(changedOnDisk.Count > 5 ? " ..." : "")}); the own-save merge cannot lower values, recopy the test slot from its backup before reusing it as a pristine save");
        }

        // Per-key outcomes for the results ledger: a key passes when it behaved as expected live (and, with a rejoin, on the late joiner) and was restored.
        var perKeyMs = batchSw.ElapsedMilliseconds / Math.Max(1, keys.Count);
        foreach (var k in keys) {
            var mine = failures.Where(f => f.StartsWith(k + ":", StringComparison.Ordinal)).ToList();
            var hadNoEntry = notInScene.Contains(k);
            var readable = target.ContainsKey(k) || hadNoEntry;
            var restored = !restoreBad.Any(r => r.StartsWith(k + ":", StringComparison.Ordinal));
            var sv = saveVerdict.GetValueOrDefault(k);
            var rv = restoreVerdict.GetValueOrDefault(k);
            var haveSv = saveVerdict.ContainsKey(k);
            var haveRv = restoreVerdict.ContainsKey(k);
            var absent = prime.NotInRoom.TryGetValue(k, out var roomItems);
            var through = prime.ThroughSaveData.Contains(k) ? " (through the save data: the room's object wrote no entry)" : "";
            var noEntry = absent ? "does not exist in the game any more / runtime only: no persistent object of this name in the room, inactive ones included, and no entry after leaving it" +
                                   " (seen in this save state only)"
                : prime.RoomNotLoaded.Contains(k) ? "the room could not be loaded or left (nothing is said about the item)"
                : "no SceneData entry and none from visiting the room";
            var pass = hadNoEntry || (target.ContainsKey(k) && mine.Count == 0 && (!rejoin || lateDone) && restored);
            var u = new UnitOutcome {
                Id = $"world:{mode}:{k}", Name = k, Pass = pass, DurationMs = perKeyMs,
                Verdict = hadNoEntry && absent ? "not-testable" : null,
                Details = hadNoEntry && absent ? new JsonObject { ["reason"] = "not-in-room", ["roomItems"] = new JsonArray(roomItems!.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()) } : null,
                Evidence = hadNoEntry ? $"{mode}: skipped, {noEntry}" :
                    pass ? $"{mode}: live ok{(rejoin ? ", late-join ok" : "")}, restored{through}" : !target.ContainsKey(k) ? $"{mode}: unreadable/not set on {host}" : mine.Count > 0 ? mine[0] : !restored ? "restore mismatch" : "late join did not run",
                Checks = new JsonArray(
                    new JsonObject { ["name"] = "live", ["pass"] = readable && !liveBad.Contains(k), ["skipped"] = hadNoEntry, ["detail"] = hadNoEntry ? noEntry : liveBad.Contains(k) ? "not as expected" : IsLocal(mode) ? "other player unaffected" : "as expected on every client" },
                    new JsonObject { ["name"] = "late-join", ["pass"] = !rejoin || hadNoEntry || (lateDone && !lateBad.Contains(k)), ["skipped"] = !rejoin || hadNoEntry, ["detail"] = !rejoin ? "no rejoin in this batch" : lateDone ? (lateBad.Contains(k) ? "late joiner differs" : "late joiner ok") : "rejoin failed or did not run" },
                    new JsonObject { ["name"] = "save-merge", ["pass"] = !haveSv || sv.pass, ["skipped"] = !haveSv || sv.skipped, ["detail"] = haveSv ? sv.detail : saveMerge ? "not run (late join did not complete)" : "saveMerge off or no rejoin" },
                    new JsonObject { ["name"] = "save-restore", ["pass"] = !haveRv || rv.pass, ["skipped"] = !haveRv || rv.skipped, ["detail"] = haveRv ? rv.detail : "not run" },
                    new JsonObject { ["name"] = "restore", ["pass"] = restored, ["skipped"] = hadNoEntry || !Hx.BoolVar(vars, "restore", true), ["detail"] = restored ? "restored exactly" : "restore mismatch" })
            };
            foreach (var m in mine.Take(3)) u.Issues.Add(m);
            res.Units.Add(u);
        }

        var errs = await Hx.NewErrors(backend, host, seq, 3);
        foreach (var e in errs) res.Issues.Add("host log: " + e);
        res.Evidence = $"{mode} batch {keys.Count} keys: live {liveOk}/{target.Count}{(rejoin ? $", late-join {(lateDone ? $"{lateOk}/{target.Count}" : "not run")}" : "")}, restore {(restoreBad.Count == 0 ? "exact" : "MISMATCH")}{(saveMerge ? $", save-merge {saveVerdict.Count(x => x.Value.pass && !x.Value.skipped)}/{saveVerdict.Count(x => !x.Value.skipped)}" : "")}{(skipped.Count > 0 ? $", {skipped.Count} unreadable" : "")}{(notInScene.Count > 0 ? $", {notInScene.Count} skipped (no entry)" : "")}";
        if (notInScene.Count > 0) res.Metrics["skippedNotInScene"] = new JsonArray(notInScene.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        res.Metrics["keys"] = keys.Count;
        res.Metrics["liveOk"] = liveOk;
        res.Metrics["lateOk"] = lateOk;
        if (saveMerge) {
            res.Metrics["saveMergeOk"] = saveVerdict.Count(x => x.Value.pass && !x.Value.skipped);
            res.Metrics["saveMergeBad"] = saveVerdict.Count(x => !x.Value.pass && !x.Value.skipped);
            res.Metrics["saveRestoreBad"] = restoreVerdict.Count(x => !x.Value.pass && !x.Value.skipped);
            res.Metrics["saveSha"] = new JsonObject { ["batchStart"] = file0?.Sha, ["beforeJoin"] = preFile?.Sha, ["afterSave"] = postFile?.Sha, ["afterRestore"] = finalFile?.Sha };
        }
        foreach (var f in failures.Take(30)) res.Issues.Add(f);
        if (failures.Count > 30) res.Issues.Add($"... and {failures.Count - 30} more");
        output.WriteLine($"{(failures.Count == 0 ? "PASS" : "FAIL")} {res.Evidence}");
        foreach (var f in failures.Take(10)) output.WriteLine("  - " + f);
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// The join flow right after to-main-menu failed twice in a live run (menu not settled / save-folder swap pending is the suspect). Wait until the instance really is at the
    /// main menu, offline (bounded), then join; on failure log the instance state as evidence and retry (at most 3 attempts, growing pause). Returns the last result.
    /// </summary>
    private async Task<string> JoinWithRetry(string instance, Dictionary<string, string> joinVars, string what) {
        string r = "";
        for (var attempt = 1; attempt <= 3; attempt++) {
            var settled = await WaitMenuSettled(instance, 20000);
            if (settled != null) FlowContext.Result.Issues.Add($"{what} of {instance}, attempt {attempt}: menu not settled before join ({settled})");
            r = await Program.RunFlowInline(backend, "join", new Dictionary<string, string>(joinVars), TextWriter.Null);
            if (r == "passed") {
                if (attempt > 1) FlowContext.Result.Issues.Add($"{what} of {instance} passed on attempt {attempt} (earlier attempt(s) failed, see issues above)");
                return r;
            }

            var st = Hx.R(await Hx.Call(backend, instance, "status", null, 10000));
            FlowContext.Result.Issues.Add($"{what} of {instance}, attempt {attempt}/3 failed ({r}); state: {(string?) st?["game"]?["gameState"]} scene {(string?) st?["game"]?["scene"]}, connected {st?["ssmp"]?["connected"]?.ToString()}, saveFolder {(string?) st?["ssmp"]?["saveFolder"] ?? (string?) st?["game"]?["saveFolder"]}");
            await Task.Delay(5000 * attempt, FlowContext.Ct);
        }

        return r;
    }

    /// <summary>Waits (bounded) until the instance is at the main menu with no SSMP session, then a short settle; null = settled, else what was seen last.</summary>
    private async Task<string?> WaitMenuSettled(string instance, int timeoutMs) {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var last = "no status";
        while (DateTime.UtcNow < deadline) {
            var st = await Hx.Call(backend, instance, "status", null, 10000);
            if (Hx.Ok(st)) {
                var g = Hx.R(st)?["game"];
                var gs = (string?) g?["gameState"];
                var conn = (bool?) Hx.R(st)?["ssmp"]?["connected"] == true;
                last = $"{gs}{(conn ? ", still connected" : "")}{((bool?) g?["isInSceneTransition"] == true ? ", transition" : "")}";
                if (gs == "MAIN_MENU" && !conn && (bool?) g?["isInSceneTransition"] != true) { await Task.Delay(2000, FlowContext.Ct); return null; }
            } else last = Hx.Err(st);
            await Task.Delay(1000, FlowContext.Ct);
        }

        return last;
    }

    /// <summary>Loads the scene of an item on an instance (once per batch) so its SceneData entry exists / is readable.</summary>
    private async Task<bool> LoadScene(string instance, string scene, string gate, HashSet<string> loaded) {
        if (!loaded.Add(instance + "|" + scene)) return true;
        var ld = await Hx.Call(backend, instance, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate, ["noRecipes"] = true }, 60000);
        if (!Hx.Ok(ld) || await Hx.WaitInScene(backend, instance, scene, 30000) != null) return false;
        await Task.Delay(1500, FlowContext.Ct);
        return true;
    }

    /// <summary>Puts every journalled key back to its before-value (world PlayerData: each player's own value; items: the host's/server value; personal: the host's) and verifies the host (and, for per-player values, every player). Returns the mismatches ("key: ...").</summary>
    private async Task<List<string>> RestoreJournal(JsonObject journal, string host, Dictionary<string, string> names) {
        var mode = (string?) journal["mode"] ?? "world";
        var entries = (journal["entries"] as JsonArray ?? []).OfType<JsonObject>().Select(e => (key: (string) e["key"]!, type: (string?) e["type"] ?? "bool", before: e["before"] as JsonObject ?? new JsonObject())).ToList();
        var bad = new List<string>();
        if (entries.Count == 0) return bad;
        foreach (var e in entries) keyTypes[e.key] = e.type;
        object? B(JsonObject before, string inst) => Cv(before[inst]);
        if (mode == "personal") {
            var values = new JsonObject();
            foreach (var e in entries) values[e.key] = e.before[host]?.DeepClone();
            await Hx.Call(backend, host, "playerdata/set", new JsonObject { ["values"] = values }, 30000);
        } else if (mode == "pitems") {
            foreach (var g in entries.GroupBy(e => (scene: ItemParts(e.key).scene, type: e.type))) { // twins (bool+int, same id) go in separate calls
                var values = new JsonObject();
                foreach (var e in g) values[ItemParts(e.key).id] = e.before[host]?.DeepClone();
                await Hx.Call(backend, host, "scenedata/set", new JsonObject { ["scene"] = g.Key.scene, ["values"] = values, ["live"] = false }, 30000);
            }
        } else {
            foreach (var e in entries) {
                if (mode == "world") {
                    foreach (var (inst, _) in e.before) {
                        if (!names.TryGetValue(inst, out var user) || B(e.before, inst) == null) continue;
                        await Hx.Call(backend, host, "ssmp/command", new JsonObject { ["text"] = $"/worlddata set pd {e.key} {Fmt(B(e.before, inst))} {user}" }, 10000);
                        await Task.Delay(CommandGapMs);
                    }
                } else await Hx.Call(backend, host, "ssmp/command", new JsonObject { ["text"] = SceneCmd(e.key, Fmt(B(e.before, host))) }, 10000);
                await Task.Delay(CommandGapMs);
            }

            if (mode == "items") {
                // The server command above sets ONE value on every instance. Each player's own save can hold a different value (slot 2 is a copy of slot 1 that
                // diverged): put every other instance back to ITS journalled value, locally (scenedata/set), or it keeps the host's.
                await Task.Delay(Hx.IntVar(vars, "propagateMs", 3500), FlowContext.Ct);
                foreach (var inst in names.Keys.Where(n => n != host)) {
                    foreach (var g in entries.Where(e => B(e.before, inst) != null).GroupBy(e => (scene: ItemParts(e.key).scene, type: e.type))) {
                        var values = new JsonObject();
                        foreach (var e in g) values[ItemParts(e.key).id] = e.before[inst]?.DeepClone();
                        await Hx.Call(backend, inst, "scenedata/set", new JsonObject { ["scene"] = g.Key.scene, ["values"] = values }, 30000);
                    }
                }
            }
        }

        await Task.Delay(Hx.IntVar(vars, "propagateMs", 3500), FlowContext.Ct);
        var keys = entries.Select(e => e.key).ToList();
        var insts = mode is "world" or "items" ? names.Keys.ToList() : [host];
        foreach (var inst in insts) {
            var now = await Read(inst, mode, keys);
            foreach (var e in entries) {
                var want = B(e.before, inst);
                if (want != null && !Eq(now.GetValueOrDefault(e.key), want)) bad.Add($"{e.key}: {inst} is {Fmt(now.GetValueOrDefault(e.key))}, before-value was {Fmt(want)}");
            }
        }

        return bad;
    }

    /// <summary>
    /// What the rejoining player must show LIVE after the join. By design SaveManager.ApplyHostWorld overwrites the live world values with the host's
    /// (server) values, for world flags and scene items alike (merge or/bundle/union/max too); the own-save OR merge (WorldMerge.MergeItem / MergePlayerData)
    /// only applies when the save is WRITTEN, see <see cref="SavedMergeNote"/>. Personal flags keep their own saved value.
    /// </summary>
    internal static (bool? expected, string rule) LateExpectation(string mode, string key, bool? saved, bool server, SaveClasses? classes) {
        if (mode == "personal") return (saved, "personal: own value");
        string? merge = mode == "items" ? "or" : classes != null && classes.PlayerData.TryGetValue(key, out var f) ? f.Merge : null;
        return (server, $"live value after join = host world (ApplyHostWorld); merge {merge ?? "unknown"} applies only when the save is written");
    }

    /// <summary>The value the late joiner's SAVE must hold after it saved (or/bundle/union/max: own saved || server). Checked against the slot file read with the plugin's save/read (see SavedExpectation for the full rule table).</summary>
    internal static bool? SavedMergeExpectation(string? merge, bool? saved, bool server) =>
        merge is "or" or "bundle" or "union" or "max" ? saved == true || server : null;

    /// <summary>
    /// The value a joiner's SAVE must hold per the merge table of the own-saves design (4.1): or/union = own || server (numbers: max), max = max, session = the session
    /// (server) value, bundle = own, or own || server when adopted, personal / pitems = the live value. null = no expectation (unknown rule, or the needed own value is unknown).
    /// An own value that is missing counts as false/0 for or/max.
    /// </summary>
    internal static object? SavedExpectation(string mode, string? merge, bool adopt, object? own, object? server, object? live) {
        if (mode is "personal" or "pitems") return live;
        if (mode == "items") merge = "or";
        object? Or() {
            if (server is bool sb) return (own as bool? ?? false) || sb;
            if (server is double sd) return Math.Max(own as double? ?? 0, sd);
            return null;
        }
        switch (merge) {
            case "or": case "union": case "max": return Or();
            case "session": return server;
            case "bundle": return adopt ? Or() : own;
            default: return null;
        }
    }

    private sealed class JsonStrEq : IEqualityComparer<JsonNode> {
        public bool Equals(JsonNode? a, JsonNode? b) => (string?) a == (string?) b;
        public int GetHashCode(JsonNode n) => ((string?) n)?.GetHashCode() ?? 0;
    }

    private sealed record SaveSnap(Dictionary<string, object?> Values, string? Sha, string? Mtime);

    /// <summary>The joiner's slot file via the plugin's read-only save/read (multiplayer folder only). Null (and a note in the issues) when unreadable.</summary>
    private async Task<SaveSnap?> ReadSave(string instance, string slot, string mode, List<string> keys, string what) {
        var args = new JsonObject { ["slot"] = int.Parse(slot, CultureInfo.InvariantCulture) };
        if (IsItems(mode)) {
            args["scenes"] = new JsonArray(keys.Select(k => ItemParts(k).scene).Distinct().Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
            args["ids"] = new JsonArray(keys.Select(k => { var (sc, id) = ItemParts(k); return (JsonNode) JsonValue.Create($"{sc}|{id}")!; }).Distinct(new JsonStrEq()).ToArray());
        } else {
            args["names"] = new JsonArray(keys.Select(k => (JsonNode) JsonValue.Create(k)!).ToArray());
            args["enumNumbers"] = true;
        }
        var r = await Hx.Call(backend, instance, "save/read", args, 60000);
        if (!Hx.Ok(r)) { FlowContext.Result.Issues.Add($"save/read ({what}) on {instance}: {Hx.Err(r)}"); return null; }
        var res = Hx.R(r);
        if ((bool?) res?["exists"] != true) { FlowContext.Result.Issues.Add($"save/read ({what}): slot {slot} file does not exist on {instance}"); return null; }
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        var src = (res?[IsItems(mode) ? "items" : "values"] as JsonObject) ?? new JsonObject();
        var typed = IsItems(mode) ? res?["itemsTyped"] as JsonObject : null; // older plugins: no typed map, the untyped one (last type wins)
        foreach (var k in keys) {
            if (typed != null) { var (sc, id) = ItemParts(k); d[k] = Cv(typed[$"{sc}|{id}|{keyTypes.GetValueOrDefault(k, "bool")}"]); }
            else d[k] = Cv(src[k]);
        }
        return new SaveSnap(d, (string?) res?["sha256"], (string?) res?["mtimeUtc"]);
    }

    // Up to kit 45 the mod sends one chat command per packet; faster ones overwrite each other
    private const int CommandGapMs = 120;

    private static string SceneCmd(string key, string value) {
        var (scene, id) = ItemParts(key);
        // The int of an object with a bool of the same ID (mod from kit 46 on)
        if (key.EndsWith("|int") && !id.EndsWith("|int")) id += "|int";
        return $"/worlddata set {scene} \"{id}\" {value}";
    }

    private async Task<Dictionary<string, object?>> Read(string instance, string mode, List<string> keys) {
        var d = new Dictionary<string, object?>();
        if (IsItems(mode)) {
            // one call per scene (all its items), not one per key
            foreach (var g in keys.GroupBy(k => ItemParts(k).scene)) {
                var r = await Hx.Call(backend, instance, "scenedata/get", new JsonObject { ["scene"] = g.Key }, 30000);
                // keyed on (id, type): a scene can hold a bool and an int item with the same id (Under_18 "Lava Box")
                var map = new Dictionary<(string id, string type), object?>();
                if (Hx.Ok(r) && Hx.R(r)?["items"] is JsonArray items)
                    foreach (var it in items.OfType<JsonObject>()) map[((string?) it["id"] ?? "", (string?) it["type"] ?? "bool")] = Cv(it["value"]);
                foreach (var k in g) d[k] = map.GetValueOrDefault((ItemParts(k).id, keyTypes.GetValueOrDefault(k, "bool")));
            }

            return d;
        }

        var gr = await Hx.Call(backend, instance, "playerdata/get", new JsonObject { ["names"] = new JsonArray(keys.Select(k => (JsonNode) JsonValue.Create(k)!).ToArray()), ["enumNumbers"] = true }, 30000);
        if (Hx.R(gr)?["enums"] is JsonObject enums)
            foreach (var (k, v) in enums) enumMembers[k] = (v as JsonArray ?? []).Select(x => Cv(x) as double?).OfType<double>().ToList();
        var vals = Hx.R(gr)?["values"] as JsonObject;
        foreach (var k in keys) d[k] = Cv(vals?[k]);
        return d;
    }
}
