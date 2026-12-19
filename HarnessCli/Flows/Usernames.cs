using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Unique SSMP usernames per instance. Instances that share a settings file copy end up with the same username (e.g. the
/// host's), and a second player with an existing name is silently refused (connect times out). Explicit names win; an
/// instance whose settings name is empty or already taken by an earlier instance gets "Player&lt;n&gt;" (n = trailing
/// number of the instance name, pc-a = 1, pc-a-4 = 4; else its position) and it is saved through ssmp/username.
/// </summary>
public static class Usernames {
    public static string Default(string instance, int index) {
        var m = Regex.Match(instance, @"-(\d+)$");
        return "Player" + (m.Success ? m.Groups[1].Value : (index + 1).ToString());
    }

    public static async Task<JsonObject> Ensure(IHarnessBackend backend, IReadOnlyList<string> instances, IReadOnlyDictionary<string, string>? explicitNames = null) {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = new JsonArray();
        var final = new JsonObject();
        var errors = new List<string>();
        for (var i = 0; i < instances.Count; i++) {
            var inst = instances[i];
            var cur = await Hx.Call(backend, inst, "ssmp/username", null, 10000);
            if (!Hx.Ok(cur)) { errors.Add($"{inst}: {Hx.Err(cur)}"); continue; }
            var name = (string?) Hx.R(cur)?["username"] ?? "";
            string want = name;
            string? why = null;
            if (explicitNames != null && explicitNames.TryGetValue(inst, out var ex) && ex.Length > 0) {
                if (!string.Equals(ex, name, StringComparison.Ordinal)) { want = ex; why = "explicit"; }
            } else if (name.Length == 0 || taken.Contains(name)) {
                want = Default(inst, i);
                for (var n = 2; taken.Contains(want); n++) want = Default(inst, i) + "_" + n;
                why = name.Length == 0 ? "empty" : "duplicate of an earlier instance";
            }

            if (taken.Contains(want)) { errors.Add($"{inst}: username '{want}' is used twice"); continue; }
            if (why != null) {
                var set = await Hx.Call(backend, inst, "ssmp/username", new JsonObject { ["set"] = want }, 10000);
                if (!Hx.Ok(set) || (bool?) Hx.R(set)?["saved"] != true) { errors.Add($"{inst}: could not save username '{want}'"); continue; }
                changes.Add(new JsonObject { ["instance"] = inst, ["from"] = name, ["to"] = want, ["why"] = why });
            }

            taken.Add(want);
            final[inst] = want;
        }

        return new JsonObject { ["ok"] = errors.Count == 0, ["error"] = errors.Count == 0 ? null : string.Join("; ", errors), ["usernames"] = final, ["changed"] = changes };
    }

    /// <summary>Builtin flow ensure-usernames: --var instances=pc-a,pc-a-2,... [--var names=Host,,Third].</summary>
    public static async Task<int> RunFlow(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
        var inst = Hx.ListVar(vars, "instances");
        var names = (Hx.Var(vars, "names")).Split(',').Select(x => x.Trim()).ToList();
        var ex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < inst.Count && i < names.Count; i++) if (names[i].Length > 0) ex[inst[i]] = names[i];
        var r = await Ensure(backend, inst, ex);
        output.WriteLine($"usernames: {r["usernames"]?.ToJsonString()} changed: {r["changed"]?.ToJsonString()}");
        var res = FlowContext.Result;
        if ((bool?) r["ok"] != true) { res.Evidence = (string?) r["error"] ?? ""; res.Issues.Add(res.Evidence); output.WriteLine("FAILED: " + res.Evidence); return 1; }
        res.Evidence = $"{inst.Count} unique usernames, {((JsonArray) r["changed"]!).Count} changed";
        return 0;
    }
}
