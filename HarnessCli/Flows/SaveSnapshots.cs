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
    public sealed record InstanceState(string Instance, string? GameState, bool? InTransition, bool? SsmpConnected, bool? Hosting, int? Slot = null);

    /// <summary>The reasons a restore must not run now; empty = every given instance is idle at the main menu.</summary>
    /// <param name="slots">The slots that are written. A game in play that is known to have another one loaded is no blocker: two groups of games with their
    /// own slots can be updated one without the other. A slot that is not known blocks.</param>
    public static List<string> RestoreBlockers(IEnumerable<InstanceState> states, IReadOnlyCollection<int>? slots = null) {
        var blockers = new List<string>();
        foreach (var s in states) {
            if (slots != null && s.GameState is ("PLAYING" or "PAUSED" or "CUTSCENE") && s.InTransition == false && s.Slot is >= 1 and <= 8 && !slots.Contains(s.Slot.Value)) continue;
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

    /// <summary>State of every connected instance as the restore / empty-slot pre-flight sees it.</summary>
    /// <remarks>With <paramref name="slots"/> a game that is busy (between two rooms) is looked at again for up to 40 s: seen once playing in another slot, it stays accepted.
    /// Those at the main menu are all looked at again at the end.</remarks>
    public static async Task<List<string>> IdleBlockers(IHarnessBackend backend, IReadOnlyCollection<int>? slots = null) {
        if (slots == null) return await BlockersOf(backend, await Hx.Connected(backend), null);
        var elsewhere = new HashSet<string>();
        var blockers = new List<string>();
        for (var i = 0; i < 40; i++) {
            blockers.Clear();
            foreach (var one in await Hx.Connected(backend)) {
                if (elsewhere.Contains(one)) continue;
                var why = await BlockersOf(backend, new[] { one }, slots);
                if (why.Count > 0) { blockers.AddRange(why); continue; }
                // clear with the slots, but not without them: it plays, in another slot
                if ((await BlockersOf(backend, new[] { one }, null)).Count > 0) elsewhere.Add(one);
            }

            if (blockers.Count == 0) break;
            await Task.Delay(1000);
        }

        return blockers;
    }

    private static async Task<List<string>> BlockersOf(IHarnessBackend backend, IEnumerable<string> instances, IReadOnlyCollection<int>? slots) {
        var states = new List<InstanceState>();
        foreach (var other in instances) {
            var st = await Hx.Call(backend, other, "status", null, 15000);
            if (!Hx.Ok(st)) { states.Add(new InstanceState(other, null, null, null, null)); continue; }
            var g = Hx.R(st)?["game"];
            var s = Hx.R(st)?["ssmp"];
            int? loaded = null;
            if (slots != null && (string?) g?["gameState"] is ("PLAYING" or "PAUSED" or "CUTSCENE")) {
                var p = await Hx.Call(backend, other, "reflect/get", new JsonObject { ["type"] = "GameManager", ["member"] = "instance.profileID" }, 15000);
                if (Hx.Ok(p) && int.TryParse(Hx.R(p)?["value"]?.ToString(), out var id)) loaded = id;
            }

            states.Add(new InstanceState(other, (string?) g?["gameState"], (bool?) g?["isInSceneTransition"], (bool?) s?["connected"], (bool?) s?["hostingServer"], loaded));
        }

        return RestoreBlockers(states, slots);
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
            if (SaveSnapshotPolicy.CheckSlots(slots, out _, true) is { } slotErr) return Fail(output, slotErr);
            args["slots"] = new JsonArray(slots.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        }

        if (await OpenForHiddenSlots(backend, inst, ParseSlots(Hx.Var(vars, "slots")), output) is { } openErr) return Fail(output, openErr);
        var r = await Hx.Call(backend, inst, "save/snapshot", args, 60000);
        if (!Hx.Ok(r)) return Fail(output, $"save/snapshot on {inst}: {Hx.Err(r)}");
        var res = Hx.R(r);
        output.WriteLine($"snapshot '{name}' taken by {inst}: {res?["files"]} file(s), {res?["bytes"]} bytes in {res?["dir"]}");
        if (res?["notIncluded"] is JsonArray left) output.WriteLine($"NOTE: hidden slots {left.ToJsonString()} hold files and are NOT in this snapshot (name them in --var slots=...)");
        FlowContext.Result.Evidence = $"snapshot {name}: {res?["files"]} files";
        return 0;
    }

    /// <summary>
    /// The hidden slots 5..8 exist only while the multiplayer save folder is active, which at the main menu means SSMP's multiplayer menu is open: open it and
    /// wait for the folder. Null = fine (also when no hidden slot is named). The plugin still decides at every call.
    /// </summary>
    public static async Task<string?> OpenForHiddenSlots(IHarnessBackend backend, string instance, IEnumerable<int>? slots, TextWriter output) {
        if (slots?.Any(SaveSnapshotPolicy.IsHiddenSlot) != true) return null;
        async Task<bool> Active() {
            var st = await Hx.Call(backend, instance, "status", null, 10000);
            return Hx.Ok(st) && (string?) Hx.R(st)?["ssmp"]?["saveFolder"] == "multiplayer";
        }

        if (await Active()) return null;
        output.WriteLine($"hidden slot 5..8 named: opening SSMP's multiplayer menu on {instance} (switches to the multiplayer save folder)");
        var r = await Hx.Call(backend, instance, "ssmp/open-menu", null, 20000);
        if (!Hx.Ok(r)) return $"ssmp/open-menu on {instance} (needed for slots 5..8): {Hx.Err(r)}";
        for (var i = 0; i < 40; i++) {
            if (await Active()) return null;
            await Task.Delay(500);
        }

        return $"the multiplayer save folder did not become active on {instance} (needed for slots 5..8)";
    }

    /// <summary>save-restore: --var name=NAME --var slots=3,4 [--var fromSlots=3,4 (other source only for targets 5..8)] [--var instance=pc-a] [--var dryRun=true].</summary>
    public static async Task<int> RunRestore(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string flowInstance, TextWriter output) {
        var name = Hx.Var(vars, "name");
        if (SaveSnapshotPolicy.CheckName(name) is { } nameErr) return Fail(output, nameErr);
        var slots = ParseSlots(Hx.Var(vars, "slots"));
        if (slots == null) return Fail(output, $"slots '{Hx.Var(vars, "slots")}' is not a list of numbers");
        var from = Hx.Var(vars, "fromSlots").Length > 0 ? ParseSlots(Hx.Var(vars, "fromSlots")) : null;
        if (Hx.Var(vars, "fromSlots").Length > 0 && from == null) return Fail(output, $"fromSlots '{Hx.Var(vars, "fromSlots")}' is not a list of numbers");
        if (SaveSnapshotPolicy.CheckRestoreMap(slots, from, true, out _) is { } slotErr) return Fail(output, slotErr);
        var inst = await PickInstance(backend, vars, flowInstance);
        if (inst == null) return Fail(output, "no connected instance to run save/restore-snapshot on (give --var instance=NAME)");

        // idle at the main menu, or playing in a slot that is not touched: a game that is playing can write its slot at any time
        var blockers = await IdleBlockers(backend, slots);
        if (blockers.Count > 0) return Fail(output, "restore refused, not every instance is idle at the main menu (use the to-main-menu flow first): " + string.Join("; ", blockers));
        var args = new JsonObject { ["name"] = name, ["slots"] = new JsonArray(slots.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["dryRun"] = Hx.BoolVar(vars, "dryRun", false) };
        if (Hx.BoolVar(vars, "moveExtra", false)) args["moveExtra"] = true;
        if (from != null) args["fromSlots"] = new JsonArray(from.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        if (await OpenForHiddenSlots(backend, inst, slots.Concat(from ?? []), output) is { } openErr) return Fail(output, openErr);
        var r = await Hx.Call(backend, inst, "save/restore-snapshot", args, 120000);
        if (!Hx.Ok(r)) return Fail(output, $"save/restore-snapshot on {inst}: {Hx.Err(r)}");
        var res = Hx.R(r);
        output.WriteLine($"restore '{name}' slots {string.Join(",", slots)} by {inst}: backup {res?["backup"] ?? "(none)"}, verified {res?["verified"]}, left in place {res?["leftInPlace"]?.ToJsonString()}{(res?["movedExtra"] is JsonArray me ? $", moved away {me.Count} extra file(s) to {res["extraDir"]}" : "")}");
        if ((bool?) res?["verified"] != true) return Fail(output, "restore did not verify: " + res?.ToJsonString());
        FlowContext.Result.Evidence = $"restored {name} slots {string.Join(",", slots)}; backup {res?["backup"]}";
        return 0;
    }
}

public static class SaveEmptySlot {
    /// <summary>The refusal for a slot list, null = fine. Slot 1 (a copy of the 100% save) only with the explicit allowSlot1.</summary>
    public static string? Check(string? slotsText, bool allowSlot1, out List<int> slots) {
        slots = new List<int>();
        var parsed = SaveSnapshots.ParseSlots(slotsText);
        if (parsed == null) return $"slots '{slotsText}' is not a list of numbers";
        var err = SaveSnapshotPolicy.CheckEmptySlots(parsed, allowSlot1, out var ordered, true);
        slots = ordered;
        return err;
    }

    /// <summary>save-empty-slot: --var slots=3,4 [--var allowSlot1=true] [--var dryRun=true] [--var instance=pc-a].</summary>
    public static async Task<int> Run(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string flowInstance, TextWriter output) {
        var err = Check(Hx.Var(vars, "slots"), Hx.BoolVar(vars, "allowSlot1", false), out var slots);
        if (err != null) { output.WriteLine("FAILED: " + err); FlowContext.Result.Issues.Add(err); FlowContext.Result.Evidence = err; return 1; }
        var inst = Hx.Var(vars, "instance", flowInstance.Length > 0 ? flowInstance : "pc-a");
        var blockers = await SaveSnapshots.IdleBlockers(backend);
        if (blockers.Count > 0) {
            var msg = "empty-slot refused, not every instance is idle at the main menu (use the to-main-menu flow first): " + string.Join("; ", blockers);
            output.WriteLine("FAILED: " + msg); FlowContext.Result.Issues.Add(msg); FlowContext.Result.Evidence = msg;
            return 1;
        }

        var args = new JsonObject { ["slots"] = new JsonArray(slots.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["allowSlot1"] = Hx.BoolVar(vars, "allowSlot1", false), ["dryRun"] = Hx.BoolVar(vars, "dryRun", false) };
        if (await SaveSnapshots.OpenForHiddenSlots(backend, inst, slots, output) is { } openErr) { output.WriteLine("FAILED: " + openErr); FlowContext.Result.Issues.Add(openErr); FlowContext.Result.Evidence = openErr; return 1; }
        var r = await Hx.Call(backend, inst, "save/empty-slot", args, 120000);
        if (!Hx.Ok(r)) { var msg = $"save/empty-slot on {inst}: {Hx.Err(r)}"; output.WriteLine("FAILED: " + msg); FlowContext.Result.Issues.Add(msg); FlowContext.Result.Evidence = msg; return 1; }
        var res = Hx.R(r);
        output.WriteLine($"empty-slot {string.Join(",", slots)} on {inst}: snapshot {res?["snapshot"] ?? "(none: nothing to move)"}, moved to {res?["movedTo"] ?? "(nowhere)"}, emptied {res?["emptiedSlots"]?.ToJsonString()}, already empty {res?["alreadyEmpty"]?.ToJsonString()}");
        FlowContext.Result.Evidence = $"emptied slots {res?["emptiedSlots"]?.ToJsonString()}; snapshot {res?["snapshot"]}";
        return 0;
    }
}
