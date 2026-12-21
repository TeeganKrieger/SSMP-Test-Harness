using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// Builtin flows save-snapshot and save-restore: the CLI side of the plugin commands save/snapshot and save/restore-snapshot (SaveSnapshotCommands).
/// The plugin enforces the save-folder rules; this side adds what only the CLI can see: a restore is refused unless EVERY connected instance is at the main menu,
/// not in a scene transition and neither connected to nor hosting an SSMP server (four instances share one save folder, and a game that is playing may
/// write its slot at any moment).
/// </summary>
public static class SaveSnapshots {
    public sealed record InstanceState(string Instance, string? GameState, bool? InTransition, bool? SsmpConnected, bool? Hosting);

    /// <summary>The reasons a restore must not run now; empty = every given instance is idle at the main menu.</summary>
    public static List<string> RestoreBlockers(IEnumerable<InstanceState> states) {
        var blockers = new List<string>();
        foreach (var s in states) {
            if (s.GameState == null) blockers.Add($"{s.Instance}: state unknown (status failed or no GameManager)");
            else if (s.GameState != "MAIN_MENU") blockers.Add($"{s.Instance}: game state {s.GameState}, not at the main menu");
            else if (s.InTransition == true) blockers.Add($"{s.Instance}: in a scene transition");
            else if (s.SsmpConnected == true) blockers.Add($"{s.Instance}: connected to an SSMP server");
            else if (s.Hosting == true) blockers.Add($"{s.Instance}: hosting an SSMP server");
        }

        return blockers;
    }

    /// <summary>"3,4" / "[3,4]" / "3 4" to a list of numbers; null when something is not a number. Validation of the range is the plugin's job (and SaveSnapshotPolicy's).</summary>
    public static List<int>? ParseSlots(string? text) {
        var parts = (text ?? "").Trim('[', ']', ' ').Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var r = new List<int>();
        foreach (var p in parts) {
            if (!int.TryParse(p, out var n)) return null;
            r.Add(n);
        }

        return r;
    }

    private static async Task<string?> PickInstance(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string flowInstance) {
        var connected = await Hx.Connected(backend);
        var want = Hx.Var(vars, "instance", flowInstance);
        if (want.Length > 0) return connected.Contains(want) ? want : null;
        return connected.Contains("pc-a") ? "pc-a" : connected.FirstOrDefault();
    }

    private static int Fail(TextWriter output, string message) {
        var res = FlowContext.Result;
        res.Evidence = message;
        res.Issues.Add(message);
        output.WriteLine("FAILED: " + message);
        return 1;
    }

    /// <summary>save-snapshot: --var name=NAME [--var slots=1,2] [--var replace=true] [--var instance=pc-a].</summary>
    public static async Task<int> RunSnapshot(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string flowInstance, TextWriter output) {
        var name = Hx.Var(vars, "name");
        if (SaveSnapshotPolicy.CheckName(name) is { } nameErr) return Fail(output, nameErr);
        var inst = await PickInstance(backend, vars, flowInstance);
        if (inst == null) return Fail(output, "no connected instance to run save/snapshot on (give --var instance=NAME)");
        var args = new JsonObject { ["name"] = name, ["replace"] = Hx.BoolVar(vars, "replace", false) };
        if (Hx.Var(vars, "slots").Length > 0) {
            var slots = ParseSlots(Hx.Var(vars, "slots"));
            if (slots == null) return Fail(output, $"slots '{Hx.Var(vars, "slots")}' is not a list of numbers");
            if (SaveSnapshotPolicy.CheckSlots(slots, out _) is { } slotErr) return Fail(output, slotErr);
            args["slots"] = new JsonArray(slots.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        }

        var r = await Hx.Call(backend, inst, "save/snapshot", args, 60000);
        if (!Hx.Ok(r)) return Fail(output, $"save/snapshot on {inst}: {Hx.Err(r)}");
        var res = Hx.R(r);
        output.WriteLine($"snapshot '{name}' taken by {inst}: {res?["files"]} file(s), {res?["bytes"]} bytes in {res?["dir"]}");
        FlowContext.Result.Evidence = $"snapshot {name}: {res?["files"]} files";
        return 0;
    }

    /// <summary>save-restore: --var name=NAME --var slots=3,4 [--var instance=pc-a] [--var dryRun=true].</summary>
    public static async Task<int> RunRestore(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string flowInstance, TextWriter output) {
        var name = Hx.Var(vars, "name");
        if (SaveSnapshotPolicy.CheckName(name) is { } nameErr) return Fail(output, nameErr);
        var slots = ParseSlots(Hx.Var(vars, "slots"));
        if (slots == null) return Fail(output, $"slots '{Hx.Var(vars, "slots")}' is not a list of numbers");
        if (SaveSnapshotPolicy.CheckSlots(slots, out _) is { } slotErr) return Fail(output, slotErr);
        var inst = await PickInstance(backend, vars, flowInstance);
        if (inst == null) return Fail(output, "no connected instance to run save/restore-snapshot on (give --var instance=NAME)");

        // every connected instance must be idle at the main menu: a game that is playing can write its slot at any time
        var states = new List<InstanceState>();
        foreach (var other in await Hx.Connected(backend)) {
            var st = await Hx.Call(backend, other, "status", null, 15000);
            if (!Hx.Ok(st)) { states.Add(new InstanceState(other, null, null, null, null)); continue; }
            var g = Hx.R(st)?["game"];
            var s = Hx.R(st)?["ssmp"];
            states.Add(new InstanceState(other, (string?) g?["gameState"], (bool?) g?["isInSceneTransition"], (bool?) s?["connected"], (bool?) s?["hostingServer"]));
        }

        var blockers = RestoreBlockers(states);
        if (blockers.Count > 0) return Fail(output, "restore refused, not every instance is idle at the main menu (use the to-main-menu flow first): " + string.Join("; ", blockers));
        var args = new JsonObject { ["name"] = name, ["slots"] = new JsonArray(slots.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["dryRun"] = Hx.BoolVar(vars, "dryRun", false) };
        var r = await Hx.Call(backend, inst, "save/restore-snapshot", args, 120000);
        if (!Hx.Ok(r)) return Fail(output, $"save/restore-snapshot on {inst}: {Hx.Err(r)}");
        var res = Hx.R(r);
        output.WriteLine($"restore '{name}' slots {string.Join(",", slots)} by {inst}: backup {res?["backup"] ?? "(none)"}, verified {res?["verified"]}, left in place {res?["leftInPlace"]?.ToJsonString()}");
        if ((bool?) res?["verified"] != true) return Fail(output, "restore did not verify: " + res?.ToJsonString());
        FlowContext.Result.Evidence = $"restored {name} slots {string.Join(",", slots)}; backup {res?["backup"]}";
        return 0;
    }
}
