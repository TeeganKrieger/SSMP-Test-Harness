using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Notices a load that ended in another room: PLAYING, not in a transition, entered, for some seconds, and not in the room asked for.
/// The room the hero started in only counts once the game was seen somewhere else (else the load has not begun yet).
/// </summary>
internal sealed class WrongRoom(string wanted, string? from, double seconds = WrongRoom.Seconds) {
    public const double Seconds = 5;
    private string? _room;
    private DateTime _since;
    private bool _moved;

    public string? See(JsonNode? game, DateTime now) {
        var scene = (string?) game?["scene"];
        if (scene != null && scene != from) _moved = true;
        var settled = scene != null && scene != wanted && _moved && (string?) game?["gameState"] == "PLAYING" && (bool?) game?["isInSceneTransition"] != true &&
                      (bool?) game?["hasFinishedEnteringScene"] != false;
        if (!settled) {
            _room = null;
            return null;
        }

        if (scene != _room) (_room, _since) = (scene, now);
        return (now - _since).TotalSeconds >= seconds ? $"arrived in {scene} instead of {wanted}" : null;
    }
}

internal static class LoadGuard {
    /// <summary>scene/load with the status watched beside it: a game that settles in another room ends the wait (plugins without that check of their own).</summary>
    public static async Task<JsonObject> Load(IHarnessBackend b, string instance, string scene, JsonObject args, int timeoutMs, double seconds = WrongRoom.Seconds) {
        var st = await Hx.Call(b, instance, "status", null, 10000);
        var guard = new WrongRoom(scene, Hx.Ok(st) ? (string?) Hx.R(st)?["game"]?["scene"] : null, seconds);
        var load = Hx.Call(b, instance, "scene/load", args, timeoutMs);
        while (await Task.WhenAny(load, Task.Delay(1000, FlowContext.Ct)) != load) {
            FlowContext.Ct.ThrowIfCancellationRequested();
            st = await Hx.Call(b, instance, "status", null, 10000);
            if (!Hx.Ok(st) || guard.See(Hx.R(st)?["game"], DateTime.UtcNow) is not { } why) continue;
            // the command keeps waiting in the game until its own time runs out; nothing depends on it
            _ = load.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "wrong_room", ["message"] = why } };
        }

        return await load;
    }

    /// <summary>
    /// Runs <paramref name="load"/> with the boss not beaten on <paramref name="instance"/> (flags and saved arena state, as boss-start sets them before its
    /// own load), then puts the values back, so that boss-start records and restores the save's own.
    /// </summary>
    public static async Task Unbeaten(IHarnessBackend b, string instance, IReadOnlyDictionary<string, string> vars, Func<Task> load) {
        string Var(string name) => vars.GetValueOrDefault(name) ?? "";
        if (Var("serverReset") != "true") {
            await load();
            return;
        }

        var back = new List<(string command, JsonObject args)>();
        async Task<JsonNode?> Read(string command, JsonObject args) {
            var r = await Hx.Call(b, instance, command, args, 15000);
            return Hx.Ok(r) ? Hx.R(r) : null;
        }

        async Task Set(string command, JsonObject args) {
            var r = await Hx.Call(b, instance, command, args, 15000);
            if (!Hx.Ok(r)) throw new FightBatch.CouldNotRun($"{command} on {instance} before the load: {Hx.Err(r)}");
        }

        try {
            var flags = new[] { Var("defeatedFlag"), Var("encounteredFlag") }.Where(f => f.Length > 0).ToArray();
            if (flags.Length > 0) {
                var values = (await Read("playerdata/get", new JsonObject { ["names"] = new JsonArray(flags.Select(f => (JsonNode) f).ToArray()) }))?["values"] as JsonObject;
                foreach (var f in flags.Where(f => values?[f]?.ToString() == "true")) {
                    back.Add(("playerdata/set", new JsonObject { ["values"] = new JsonObject { [f] = true } }));
                    await Set("playerdata/set", new JsonObject { ["values"] = new JsonObject { [f] = false } });
                }
            }

            if (Var("resetId") is { Length: > 0 } id) {
                var scene = Var("dataScene");
                var was = (await Read("scenedata/get", new JsonObject { ["scene"] = scene, ["id"] = id }))?["value"];
                if (was?.ToString() == "true") {
                    back.Add(("scenedata/set", new JsonObject { ["scene"] = scene, ["values"] = new JsonObject { [id] = true } }));
                    await Set("scenedata/set", new JsonObject { ["scene"] = scene, ["values"] = new JsonObject { [id] = false } });
                }
            }

            await load();
        } finally {
            // straight to the backend: also after a stop
            foreach (var (command, args) in back) {
                try {
                    await b.Call(instance, command, args, 15000);
                } catch (Exception e) {
                    Console.Error.WriteLine($"{instance}: {command} {args.ToJsonString()} not put back: {e.Message}");
                }
            }
        }
    }
}
