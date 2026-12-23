using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// flag-map: load every room, run scene/flag-refs in it, one file per scene (resumable), then the reports. The game's save
/// writes are blocked for the whole tour; PlayerData and SceneData are compared, put back and dropped by returning to the
/// menu without saving.
/// </summary>
internal static class FlagMap {
    internal const string Usage = "harness flag-map --instance X[,Y] [--scenes all|NAME,PREFIX*] [--out DIR] [--slot N] [--settle-ms 800] [--fields a,b] [--ledger-file F] [--stay] | --analyse --out DIR";
    private const string Snapshot = "flagmap";
    private const double SecondsPerScene = 8.5;

    internal sealed record Room(string Name, List<string> Additive);

    /// <summary>Rooms to load, each with its additive scenes; slow rooms last. Additive scenes without a room are returned apart.</summary>
    internal static (List<Room> Rooms, List<string> Orphans) Plan(IReadOnlyCollection<string> loadable, string spec, IReadOnlySet<string> slow) {
        var names = loadable.ToHashSet(StringComparer.Ordinal);
        var rooms = names.Where(n => FlagRefs.AdditiveParent(n) is null).ToDictionary(n => n, n => new Room(n, new List<string>()), StringComparer.Ordinal);
        var orphans = new List<string>();
        foreach (var n in names.Where(n => FlagRefs.AdditiveParent(n) is not null).OrderBy(n => n, StringComparer.Ordinal)) {
            if (rooms.TryGetValue(FlagRefs.AdditiveParent(n)!, out var parent)) parent.Additive.Add(n);
            else if (FlagRefs.Selected(n, spec)) orphans.Add(n);
        }

        var list = rooms.Values.Where(r => FlagRefs.Selected(r.Name, spec) || r.Additive.Any(a => FlagRefs.Selected(a, spec)))
            .OrderBy(r => slow.Contains(r.Name)).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
        return (list, orphans);
    }

    public static async Task<int> Command(Args a) {
        var outDir = a.Option("out") ?? Path.Combine(Program.ReportDir(), "flag-map");
        var scenesDir = Path.Combine(outDir, "scenes");
        var ledger = a.Option("ledger-file") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/state/ssmp-harness/ledger.json");
        var fields = (a.Option("fields") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (a.Flag("analyse")) {
            Console.WriteLine(FlagMapReport.Write(outDir, ledger, fields, 0));
            return 0;
        }

        var instances = (a.Option("instance") ?? throw new UsageException(Usage)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var spec = a.Option("scenes") ?? "all";
        var settle = int.TryParse(a.Option("settle-ms"), out var s) ? s : 800;
        var slot = int.TryParse(a.Option("slot"), out var sl) ? sl : (int?) null;
        Directory.CreateDirectory(scenesDir);
        await using var backend = await Program.BackendFor(a);
        var connected = await Hx.Connected(backend);
        var missing = instances.Except(connected).ToList();
        if (missing.Count > 0) throw new CliError($"flag-map: not connected: {string.Join(", ", missing)}");

        var listed = await Hx.Call(backend, instances[0], "scenes/list", new JsonObject { ["source"] = "addressables", ["includeExcluded"] = false }, 30000);
        if (!Hx.Ok(listed)) throw new CliError("scenes/list: " + Hx.Err(listed));
        var loadable = (Hx.R(listed)!["scenes"] as JsonArray ?? []).Select(x => (string) x!["name"]!).ToList();
        var (rooms, orphans) = Plan(loadable, spec, SlowScenes.Load().Keys.ToHashSet());
        foreach (var o in orphans) WriteScene(scenesDir, o, new JsonObject { ["scene"] = o, ["status"] = "no-room", ["error"] = "additive scene without a room to load it on" });
        var todo = new ConcurrentQueue<Room>(rooms.Where(r => !Done(scenesDir, r.Name)));
        Console.WriteLine($"flag-map: {todo.Count} room(s) to scan of {rooms.Count} ({rooms.Sum(r => r.Additive.Count)} additive scenes with them) on {string.Join(", ", instances)}; " +
                          $"expected about {todo.Count * SecondsPerScene / instances.Count / 60:0} min; out {outDir}");
        if (todo.IsEmpty) {
            Console.WriteLine(FlagMapReport.Write(outDir, ledger, fields, rooms.Count + orphans.Count));
            return 0;
        }

        var problems = new ConcurrentBag<string>();
        var total = todo.Count;
        var done = 0;
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancel.Cancel(); Console.WriteLine("stopping after the current room ..."); };
        Console.CancelKeyPress += stop;
        try {
            await Task.WhenAll(instances.Select(async instance => {
                var hashes = await Prepare(backend, instance);
                try {
                    var first = true;
                    var watch = Stopwatch.StartNew();
                    while (!cancel.IsCancellationRequested && todo.TryDequeue(out var room)) {
                        var row = await Visit(backend, instance, room, settle, first);
                        if ((string?) row["status"] == "ok") first = false;
                        WriteScene(scenesDir, room.Name, row);
                        var n = Interlocked.Increment(ref done);
                        var r = row["result"];
                        Console.WriteLine($"[{n}/{total}] {instance} {room.Name,-28} {row["status"],-11} refs {(r?["refs"] as JsonArray)?.Count.ToString() ?? "-"} scan {r?["ms"]} ms" +
                                          $"{(row["error"] is { } er ? "  " + Hx.Trunc((string?) er, 80) : "")}  eta {watch.Elapsed.TotalSeconds / n * (total - n) / 60:0} min");
                        if ((string?) row["status"] == "ok") continue;
                        var stuck = await Stuck(backend, instance);
                        if (stuck == null) continue;
                        if (slot == null || !await Reload(backend, instance, slot.Value)) {
                            problems.Add($"{instance}: {stuck} after {room.Name} (marked failed). Restart that game and run the same command again{(slot == null ? ", or give --slot N so it reloads itself" : "")}.");
                            break;
                        }
                    }
                } finally {
                    await Finish(backend, instance, hashes, a.Flag("stay"), problems);
                }
            }));
        } finally {
            Console.CancelKeyPress -= stop;
        }

        Console.WriteLine(FlagMapReport.Write(outDir, ledger, fields, rooms.Count + orphans.Count));
        foreach (var p in problems) Console.Error.WriteLine("PROBLEM " + p);
        return problems.IsEmpty && todo.IsEmpty ? 0 : 1;
    }

    private static void WriteScene(string dir, string scene, JsonObject row) => Hx.WriteAtomic(Path.Combine(dir, scene + ".json"), row.ToJsonString());

    private static bool Done(string dir, string scene) {
        var f = Path.Combine(dir, scene + ".json");
        try {
            return File.Exists(f) && (string?) JsonNode.Parse(File.ReadAllText(f))?["status"] == "ok";
        } catch (System.Text.Json.JsonException) {
            return false;
        }
    }

    private static async Task<JsonObject> Must(IHarnessBackend b, string instance, string command, JsonObject args, int timeoutMs = 30000) {
        var r = await Hx.Call(b, instance, command, args, timeoutMs);
        return Hx.Ok(r) ? Hx.R(r) as JsonObject ?? new JsonObject() : throw new CliError($"flag-map: {instance} {command}: {Hx.Err(r)}");
    }

    /// <summary>Name and hash of the save files of a folder (settings and logs may change).</summary>
    private static async Task<string> SaveFiles(IHarnessBackend b, string instance, string folder) {
        var r = await Must(b, instance, "saves/hash", new JsonObject { ["folder"] = folder }, 120000);
        return string.Join(";", (r["files"] as JsonArray ?? []).Where(f => SaveFilePolicy.IsSaveFile((string) f!["name"]!)).Select(f => $"{f!["name"]} {f["sha256"]}"));
    }

    /// <summary>Block saving first, then remember what must be the same afterwards.</summary>
    private static async Task<Dictionary<string, string>> Prepare(IHarnessBackend b, string instance) {
        await Must(b, instance, "save/block", new JsonObject { ["on"] = true });
        var hashes = new Dictionary<string, string>();
        foreach (var folder in new[] { "default", "multiplayer" }) hashes[folder] = await SaveFiles(b, instance, folder);
        foreach (var kind in new[] { "playerdata", "scenedata" }) {
            // a snapshot left by an interrupted run is from before the tour: keep it
            var old = await Hx.Call(b, instance, kind + "/get", new JsonObject { ["diff"] = "changes", ["snapshot"] = Snapshot }, 30000);
            if (!Hx.Ok(old)) await Must(b, instance, kind + "/get", new JsonObject { ["diff"] = "snapshot", ["snapshot"] = Snapshot });
        }

        await Must(b, instance, "hero/godmode", new JsonObject { ["on"] = true });
        return hashes;
    }

    /// <summary>Report and undo what the tour changed, leave without saving, unblock. Saving stays blocked when that fails.</summary>
    private static async Task Finish(IHarnessBackend b, string instance, Dictionary<string, string> hashes, bool stay, ConcurrentBag<string> problems) {
        try {
            var pd = await Must(b, instance, "playerdata/restore", new JsonObject { ["snapshot"] = Snapshot }, 60000);
            var sd = await Must(b, instance, "scenedata/restore", new JsonObject { ["snapshot"] = Snapshot, ["scene"] = "*" }, 60000);
            var left = await Must(b, instance, "playerdata/restore", new JsonObject { ["snapshot"] = Snapshot, ["dryRun"] = true }, 60000);
            Console.WriteLine($"{instance}: the tour changed {pd["count"]} PlayerData field(s) and {sd["count"]} scene item(s) ({(sd["left"] as JsonArray)?.Count} new items); put back, {left["count"]} still differ");
            foreach (var line in (pd["lines"] as JsonArray ?? []).Take(15)) Console.WriteLine("  " + line);
            await Must(b, instance, "hero/godmode", new JsonObject { ["on"] = false });
            if (stay) {
                if ((int?) left["count"] > 0) {
                    problems.Add($"{instance}: {left["count"]} field(s) could not be put back; saving stays BLOCKED (menu/main save=false discards them, then save/block on=false)");
                    return;
                }
            } else await Must(b, instance, "menu/main", new JsonObject { ["save"] = false }, 90000);

            var off = await Must(b, instance, "save/block", new JsonObject { ["on"] = false });
            Console.WriteLine($"{instance}: saving on again ({off["blocked"]} save write(s) were skipped)");
            foreach (var (folder, before) in hashes) {
                var now = await SaveFiles(b, instance, folder);
                if (now != before) problems.Add($"{instance}: files of the {folder} save folder CHANGED during the tour; check them before doing anything else");
            }
        } catch (CliError e) {
            problems.Add($"{e.Message}; saving on {instance} stays BLOCKED until save/block on=false (or the game quits)");
        }
    }

    private static async Task<JsonObject> Visit(IHarnessBackend b, string instance, Room room, int settle, bool reset) {
        var row = new JsonObject { ["scene"] = room.Name, ["instance"] = instance };
        var timeout = SlowScenes.Load().ContainsKey(room.Name) ? 180000 : 60000;
        var load = await Hx.Call(b, instance, "scene/load", new JsonObject { ["scene"] = room.Name, ["gate"] = "left1", ["noRecipes"] = true }, timeout);
        var why = Hx.Ok(load) ? await Hx.WaitInScene(b, instance, room.Name, 15000) : Hx.Err(load);
        if (why != null) {
            // a room that does not give the hero control can still be read
            var st = await Hx.Call(b, instance, "status", null, 10000);
            if (!Hx.Ok(st) || (string?) Hx.R(st)?["game"]?["scene"] != room.Name) {
                row["status"] = "load-failed";
                row["error"] = why;
                return row;
            }

            row["note"] = why;
        }

        await Task.Delay(settle);
        var args = new JsonObject { ["additive"] = new JsonArray(room.Additive.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["reset"] = reset };
        var scan = await Hx.Call(b, instance, "scene/flag-refs", args, 120000);
        if (!Hx.Ok(scan)) {
            row["status"] = "scan-failed";
            row["error"] = Hx.Err(scan);
            return row;
        }

        row["status"] = "ok";
        row["result"] = Hx.R(scan)!.DeepClone();
        return row;
    }

    private static async Task<string?> Stuck(IHarnessBackend b, string instance) {
        var st = await Hx.Call(b, instance, "status", null, 15000);
        if (!Hx.Ok(st)) return "no answer";
        var g = Hx.R(st)?["game"];
        var state = (string?) g?["gameState"];
        return state == "MAIN_MENU" ? "at the main menu" : (bool?) g?["isInSceneTransition"] == true || state is "EXITING_LEVEL" or "LOADING" or "ENTERING_LEVEL" ? "stuck in " + state : null;
    }

    private static async Task<bool> Reload(IHarnessBackend b, string instance, int slot) {
        await Hx.Call(b, instance, "menu/main", new JsonObject { ["save"] = false }, 90000);
        var load = await Hx.Call(b, instance, "save/load", new JsonObject { ["slot"] = slot, ["ensureMultiplayer"] = true }, 120000);
        if (!Hx.Ok(load)) return false;
        await Hx.Call(b, instance, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
        return await Stuck(b, instance) == null;
    }
}
