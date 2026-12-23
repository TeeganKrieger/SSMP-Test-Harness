using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// The SceneData entry of a persistent item, got the game's own way. An item does not write its entry when its room loads but when the room is left
/// (GameManager.SaveLevelState -> PersistentItem.SaveState), so each room with a missing entry is loaded, looked at and left. What still has no entry is
/// either in the room but never writes one (dontSave, its save condition not met, never switched on): then it is tested through the save data, which is
/// what SSMP's apply writes too (SaveManager: SceneData SetValue, with or without an entry) - or it is not in the room at all.
/// </summary>
internal static class WorldPrime {
    /// <summary>Key to why it has no entry.</summary>
    internal sealed record Outcome(HashSet<string> ThroughSaveData, Dictionary<string, List<string>> NotInRoom, HashSet<string> RoomNotLoaded);

    public const string Away = "Bay_01", OtherAway = "Bone_04";

    /// <summary>Rooms whose loading or leaving can hang a game (session 5: memory rooms), and those the harness cannot load.</summary>
    internal static bool Avoid(string scene, ICollection<string> unloadable) => scene.StartsWith("Memory_", StringComparison.Ordinal) || unloadable.Contains(scene);

    private static async Task<bool> Load(IHarnessBackend b, string instance, string scene) {
        var timeout = SlowScenes.Load().ContainsKey(scene) ? 180000 : 60000;
        var r = await Hx.Call(b, instance, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = "left1", ["noRecipes"] = true }, timeout);
        return Hx.Ok(r) && await Hx.WaitInScene(b, instance, scene, 30000) == null;
    }

    /// <summary>
    /// keys: those of one game without an entry, "Scene|id[|type]". read: their stored values (null = no entry). settleMs: how long a loaded room runs before
    /// it is looked at and left. God mode is on while rooms are visited (an enemy must not kill the hero), then as it was.
    /// </summary>
    public static async Task<Outcome> Visit(IHarnessBackend b, string instance, IReadOnlyList<string> keys, Func<string, string> typeOf,
        Func<List<string>, Task<Dictionary<string, object?>>> read, Dictionary<string, object?> values, ICollection<string> unloadable, int settleMs) {
        var outcome = new Outcome(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        if (keys.Count == 0) return outcome;
        var god = await Hx.Call(b, instance, "hero/godmode", null, 10000);
        var wasGod = Hx.Ok(god) && (bool?) Hx.R(god)?["god"] == true;
        await Hx.Call(b, instance, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
        try {
            foreach (var room in keys.GroupBy(k => WorldFlagBatch.ItemParts(k).scene)) {
                var mine = room.ToList();
                if (Avoid(room.Key, unloadable) || !await Load(b, instance, room.Key)) {
                    outcome.RoomNotLoaded.UnionWith(mine);
                    continue;
                }

                await Task.Delay(settleMs, FlowContext.Ct);
                // inactive objects included
                var list = await Hx.Call(b, instance, "scenedata/list-candidates", new JsonObject { ["scene"] = room.Key }, 30000);
                var there = Hx.Ok(list) ? Candidates(Hx.R(list)) : null;
                // leaving is what writes the entries
                if (!await Load(b, instance, room.Key == Away ? OtherAway : Away)) {
                    outcome.RoomNotLoaded.UnionWith(mine);
                    continue;
                }

                foreach (var (k, v) in await read(mine)) {
                    if (v != null) {
                        values[k] = v;
                        continue;
                    }

                    var (_, id) = WorldFlagBatch.ItemParts(k);
                    // without the room's list nothing can be said about the item
                    if (there == null) outcome.RoomNotLoaded.Add(k);
                    else if (there.Contains((id, typeOf(k)))) {
                        outcome.ThroughSaveData.Add(k);
                        values[k] = typeOf(k) == "bool" ? false : 0d;
                    } else outcome.NotInRoom[k] = there.Select(x => x.id).Distinct().OrderBy(x => x, StringComparer.Ordinal).Take(40).ToList();
                }
            }
        } finally {
            await Hx.Call(b, instance, "hero/godmode", new JsonObject { ["on"] = wasGod }, 10000);
        }

        return outcome;
    }

    private static HashSet<(string id, string type)> Candidates(JsonNode? result) =>
        (result?["items"] as JsonArray ?? result?["candidates"] as JsonArray ?? result as JsonArray ?? [])
        .Select(x => ((string?) x?["id"] ?? "", (string?) x?["type"] ?? "bool")).ToHashSet();
}
