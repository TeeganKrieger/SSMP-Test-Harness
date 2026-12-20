using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// world-snapshot: shard-level guard for a world-matrix session. action=take stores a snapshot of ALL PlayerData and ALL SceneData on every instance (plugin-side, in memory);
/// action=verify (last step) lists every synced key that differs from it now (excluding WorldModel.DriftKeys and game noise, see <see cref="WorldDiff"/>) and, with restore=true,
/// puts it back (world PlayerData through the server per player) and repeats the diff. Anything still different fails the step.
/// </summary>
internal sealed class WorldSnapshot(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    public async Task<int> Run() {
        var host = Hx.Var(vars, "hostInstance", "pc-a");
        var clients = Hx.ListVar(vars, "clients");
        var all = new List<string> { host };
        all.AddRange(clients);
        var action = Hx.Var(vars, "action", "take");
        var name = Hx.Var(vars, "name", "world-shard-" + host);
        var res = FlowContext.Result;
        var connected = await Hx.Connected(backend);
        foreach (var i in all) if (!connected.Contains(i)) throw new CliError($"instance {i} not connected");
        if (action == "take") {
            var bad = await WorldDiff.Take(backend, all, name);
            foreach (var b in bad) res.Issues.Add(b);
            res.Evidence = bad.Count == 0 ? $"snapshot '{name}' stored on {string.Join(", ", all)}" : $"snapshot '{name}' failed on {bad.Count} call(s)";
            output.WriteLine((bad.Count == 0 ? "PASS " : "FAIL ") + res.Evidence);
            return bad.Count == 0 ? 0 : 1;
        }

        if (action != "verify") throw new CliError("world-snapshot: action must be take or verify");
        var names = new Dictionary<string, string>();
        foreach (var i in all) names[i] = (string?) Hx.R(await Hx.Call(backend, i, "ssmp/status", null, 10000))?["username"] ?? i;
        var restore = Hx.BoolVar(vars, "restore", true);
        var d = await WorldDiff.Check(backend, host, names, all, name, WorldDiff.LoadMapping(), new HashSet<string>(), new HashSet<string>(), null, restore, Hx.IntVar(vars, "propagateMs", 3500), FlowContext.Ct);
        foreach (var er in d.Errors) res.Issues.Add("shard verification: " + er);
        foreach (var c in d.Changes.Take(40)) res.Issues.Add($"SHARD DIFF ({(d.Remaining.Contains(c) ? "NOT restored" : "restored")}): {c}");
        if (d.Changes.Count > 40) res.Issues.Add($"... and {d.Changes.Count - 40} more");
        res.Metrics["shardChanges"] = d.Changes.Count;
        res.Metrics["shardRemaining"] = d.Remaining.Count;
        var fail = d.Remaining.Count > 0 || d.Errors.Count > 0;
        res.Evidence = $"end-of-shard verification vs '{name}': {d.Changes.Count} key(s) differ, {d.Restored} restored, {d.Remaining.Count} still differ{(d.Errors.Count > 0 ? $", {d.Errors.Count} error(s)" : "")}";
        output.WriteLine((fail ? "FAIL " : "PASS ") + res.Evidence);
        foreach (var r in d.Remaining.Take(10)) output.WriteLine("  - " + r);
        return fail ? 1 : 0;
    }
}
