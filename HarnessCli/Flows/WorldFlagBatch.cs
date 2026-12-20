using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// world-flag-batch: a batch of flags in one step. mode=world: bool PlayerData flags of class "world": set on the server
/// (host's /worlddata set pd) to the opposite of the first client's value, assert on every client and on a late joiner
/// (the first client leaves and rejoins), then put them back. mode=personal: personal flags changed locally on the host must NOT
/// reach the clients. mode=items: persistent scene items (keys "Scene|id") via /worlddata set scene "id".
/// Server-wide sets affect every pair: run these batches one after the other (the session plan does not pool them).
/// </summary>
internal sealed class WorldFlagBatch(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    private string V(string n, string d = "") => Hx.Var(vars, n, d);

    public async Task<int> Run() {
        var host = V("hostInstance", "pc-a");
        var clients = Hx.ListVar(vars, "clients");
        if (clients.Count == 0) clients = [V("clientInstance", "pc-a-2")];
        var mode = V("mode", "world");
        var keys = Hx.ListVar(vars, "keys");
        if (keys.Count == 0) throw new CliError("world-flag-batch needs --var keys=a,b,c");
        var rejoin = Hx.BoolVar(vars, "rejoin", mode != "personal");
        var res = FlowContext.Result;
        var batchSw = System.Diagnostics.Stopwatch.StartNew();
        var connected = await Hx.Connected(backend);
        var all = new List<string> { host };
        all.AddRange(clients);
        foreach (var i in all) if (!connected.Contains(i)) throw new CliError($"instance {i} not connected");
        var names = new Dictionary<string, string>();
        foreach (var i in all) names[i] = (string?) Hx.R(await Hx.Call(backend, i, "ssmp/status", null, 10000))?["username"] ?? i;

        // ---- baseline of the first client (and everyone) ----
        var baseline = new Dictionary<string, Dictionary<string, bool?>>();
        foreach (var i in all) baseline[i] = await Read(i, mode, keys);
        var probe = clients[0];
        // Items of scenes that are not loaded have no SceneData entry yet (value null): load the item's scene on the probe first, then read again.
        // What is still unreadable afterwards is "skipped (not in scene)", reported separately and not a failure.
        var notInScene = new List<string>();
        if (mode == "items" && Hx.BoolVar(vars, "loadItemScenes", true)) {
            var maxLoads = Hx.IntVar(vars, "maxSceneLoads", 8);
            var missing = keys.Where(k => baseline[probe].GetValueOrDefault(k) == null).GroupBy(k => k.Split('|', 2)[0]).Take(maxLoads).ToList();
            foreach (var g in missing) {
                var ld = await Hx.Call(backend, probe, "scene/load", new JsonObject { ["scene"] = g.Key, ["gate"] = V("itemSceneGate", "left1") }, 60000);
                if (!Hx.Ok(ld) || await Hx.WaitInScene(backend, probe, g.Key, 30000) != null) continue;
                await Task.Delay(1500, FlowContext.Ct);
                var again = await Read(probe, mode, g.ToList());
                foreach (var (k, v) in again) if (v != null) baseline[probe][k] = v;
            }
        }

        var target = new Dictionary<string, bool>();
        var skipped = new List<string>();
        foreach (var k in keys) {
            if (baseline[probe].TryGetValue(k, out var b) && b != null) target[k] = !b.Value;
            else if (mode == "items") notInScene.Add(k);
            else skipped.Add(k);
        }

        var failures = new List<string>();
        void Fail(string s) { failures.Add(s); }
        if (skipped.Count > 0) failures.Add($"unreadable on {probe} (not a bool PlayerData field / item not found): {string.Join(", ", skipped.Take(8))}{(skipped.Count > 8 ? " ..." : "")}");
        var liveOk = 0;
        var lateOk = 0;
        var seq = await backend.LatestEventSeq();

        // ---- change ----
        if (mode == "personal") {
            await Hx.Call(backend, host, "undo/mark", new JsonObject { ["name"] = "wfb" }, 10000);
            var values = new JsonObject();
            foreach (var (k, v) in target) values[k] = v;
            var set = await Hx.Call(backend, host, "playerdata/set", new JsonObject { ["values"] = values }, 20000);
            if (!Hx.Ok(set)) { Fail("host playerdata/set: " + Hx.Err(set)); target.Clear(); }
        } else {
            foreach (var (k, v) in target) {
                foreach (var i in mode == "world" ? all : [host]) {
                    var cmd = mode == "world" ? $"/worlddata set pd {k} {(v ? "true" : "false")} {names[i]}" : SceneCmd(k, v);
                    var r = await Hx.Call(backend, host, "ssmp/command", new JsonObject { ["text"] = cmd }, 10000);
                    if (!Hx.Ok(r)) Fail($"{k}: {cmd}: {Hx.Err(r)}");
                }
            }
        }

        await Task.Delay(Hx.IntVar(vars, "propagateMs", 3500), FlowContext.Ct);
        // ---- assert live ----
        var liveBad = new HashSet<string>();
        foreach (var c in clients) {
            var now = await Read(c, mode, keys);
            foreach (var (k, t) in target) {
                var cur = now.GetValueOrDefault(k);
                var ok = mode == "personal" ? cur == baseline[c].GetValueOrDefault(k) : cur == t;
                if (!ok) { liveBad.Add(k); Fail($"{k}: {(mode == "personal" ? "PERSONAL flag changed on" : "not propagated to")} {c} (is {cur}, expected {(mode == "personal" ? baseline[c].GetValueOrDefault(k) : t)})"); }
            }
        }

        liveOk = target.Count - liveBad.Count;

        // ---- late joiner ----
        var lateBad = new HashSet<string>();
        var lateDone = false;
        if (rejoin && target.Count > 0) {
            var slot = V("rejoinSlot", "2");
            var fv = new Dictionary<string, string> { ["instance"] = probe, ["slot"] = slot, ["username"] = names[probe], ["address"] = V("address", "127.0.0.1"), ["port"] = V("port", "26960") };
            var r1 = await Program.RunFlowInline(backend, "to-main-menu", new Dictionary<string, string> { ["instance"] = probe }, TextWriter.Null);
            var r2 = r1 == "passed" ? await Program.RunFlowInline(backend, "join", fv, TextWriter.Null) : "skipped";
            if (r1 != "passed" || r2 != "passed") Fail($"late join of {probe} failed (to-main-menu {r1}, join {r2})");
            else {
                lateDone = true;
                await Task.Delay(2500, FlowContext.Ct);
                var now = await Read(probe, mode, keys);
                var classes = SaveClasses.Load(null, null);
                foreach (var (k, t) in target) {
                    var cur = now.GetValueOrDefault(k);
                    var (expected, rule) = LateExpectation(mode, k, baseline[probe].GetValueOrDefault(k), t, classes);
                    if (cur != expected) { lateBad.Add(k); Fail($"{k}: late joiner {probe} has {cur}, expected {expected} ({rule})"); }
                }
            }
        }

        lateOk = lateDone ? target.Count - lateBad.Count : 0;

        // ---- restore ----
        if (Hx.BoolVar(vars, "restore", true)) {
            if (mode == "personal") await Hx.Call(backend, host, "playerdata/undo", new JsonObject { ["snapshot"] = "wfb" }, 20000);
            else {
                foreach (var (k, _) in target) {
                    var orig = baseline[probe][k]!.Value;
                    foreach (var i in mode == "world" ? all : [host]) {
                        var cmd = mode == "world" ? $"/worlddata set pd {k} {(orig ? "true" : "false")} {names[i]}" : SceneCmd(k, orig);
                        await Hx.Call(backend, host, "ssmp/command", new JsonObject { ["text"] = cmd }, 10000);
                    }
                }
            }
        }

        // Per-flag outcomes for the results ledger: a flag passes when it reached every client live (and, with a rejoin, the late joiner).
        var perKeyMs = batchSw.ElapsedMilliseconds / Math.Max(1, keys.Count);
        foreach (var k in keys) {
            var mine = failures.Where(f => f.StartsWith(k + ":", StringComparison.Ordinal)).ToList();
            if (notInScene.Contains(k)) continue; // skipped (not in scene): no unit, so the ledger does not count it as passed
            var readable = target.ContainsKey(k);
            var pass = readable && mine.Count == 0 && (!rejoin || lateDone);
            var u = new UnitOutcome {
                Id = $"world:{mode}:{k}", Name = k, Pass = pass, DurationMs = perKeyMs,
                Evidence = pass ? $"{mode}: live ok{(rejoin ? ", late-join ok" : "")}" : !readable ? $"{mode}: unreadable on {probe}" : mine.Count > 0 ? mine[0] : "late join did not run",
                Checks = new JsonArray(
                    new JsonObject { ["name"] = "live", ["pass"] = readable && !liveBad.Contains(k), ["skipped"] = false, ["detail"] = readable ? (liveBad.Contains(k) ? "not as expected on a client" : "as expected on every client") : "unreadable" },
                    new JsonObject { ["name"] = "late-join", ["pass"] = !rejoin || (lateDone && !lateBad.Contains(k)), ["skipped"] = !rejoin, ["detail"] = !rejoin ? "no rejoin in this batch" : lateDone ? (lateBad.Contains(k) ? "late joiner differs" : "late joiner ok") : "rejoin failed or did not run" })
            };
            foreach (var m in mine.Take(3)) u.Issues.Add(m);
            res.Units.Add(u);
        }

        var errs = await Hx.NewErrors(backend, host, seq, 3);
        foreach (var e in errs) res.Issues.Add("host log: " + e);
        res.Evidence = $"{mode} batch {keys.Count} keys: live {liveOk}/{target.Count}{(rejoin ? $", late-join {(lateDone ? $"{lateOk}/{target.Count}" : "not run")}" : "")}{(skipped.Count > 0 ? $", {skipped.Count} unreadable" : "")}{(notInScene.Count > 0 ? $", {notInScene.Count} skipped (not in scene)" : "")}";
        if (notInScene.Count > 0) res.Metrics["skippedNotInScene"] = new JsonArray(notInScene.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        res.Metrics["keys"] = keys.Count;
        res.Metrics["liveOk"] = liveOk;
        res.Metrics["lateOk"] = lateOk;
        foreach (var f in failures.Take(30)) res.Issues.Add(f);
        if (failures.Count > 30) res.Issues.Add($"... and {failures.Count - 30} more");
        output.WriteLine($"{(failures.Count == 0 ? "PASS" : "FAIL")} {res.Evidence}");
        foreach (var f in failures.Take(10)) output.WriteLine("  - " + f);
        return failures.Count == 0 ? 0 : 1;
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

    /// <summary>The value the late joiner's SAVE must hold after it saved (or/bundle/union/max: own saved || server). Not checkable without reading the save file (no plugin command for it yet).</summary>
    internal static bool? SavedMergeExpectation(string? merge, bool? saved, bool server) =>
        merge is "or" or "bundle" or "union" or "max" ? saved == true || server : null;

    private static string SceneCmd(string key, bool value) {
        var p = key.Split('|', 2);
        return $"/worlddata set {p[0]} \"{p[1]}\" {(value ? "true" : "false")}";
    }

    private async Task<Dictionary<string, bool?>> Read(string instance, string mode, List<string> keys) {
        var d = new Dictionary<string, bool?>();
        if (mode == "items") {
            foreach (var k in keys) {
                var p = k.Split('|', 2);
                var r = await Hx.Call(backend, instance, "scenedata/get", new JsonObject { ["scene"] = p[0], ["id"] = p[1] }, 15000);
                d[k] = Hx.Ok(r) && Hx.R(r)?["value"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
            }

            return d;
        }

        var g = await Hx.Call(backend, instance, "playerdata/get", new JsonObject { ["names"] = new JsonArray(keys.Select(k => (JsonNode) JsonValue.Create(k)!).ToArray()) }, 20000);
        var vals = Hx.R(g)?["values"] as JsonObject;
        foreach (var k in keys) d[k] = vals?[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        return d;
    }
}
