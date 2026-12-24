using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>One game per save slot and per hosting port (SlotLock.cs), against fake games.</summary>
internal static class SlotLockSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private sealed class Game {
        public string Machine = "pc";
        public string State = "MAIN_MENU";
        public int Slot;
        public bool Hosting, Connected, LoadFails, Worlds;
    }

    private sealed class Fake : IHarnessBackend {
        public readonly Dictionary<string, Game> Games = new();
        public readonly List<string> Loads = new();
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray(Games.Select(g => (JsonNode) new JsonObject {
            ["instance"] = g.Key, ["hello"] = new JsonObject { ["machine"] = g.Value.Machine }
        }).ToArray()));
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var g = Games[instance];
            JsonNode? result = null;
            switch (command) {
                case "status":
                    result = new JsonObject {
                        ["game"] = new JsonObject { ["gameState"] = g.State },
                        ["ssmp"] = new JsonObject { ["hostingServer"] = g.Hosting, ["connected"] = g.Connected, ["saveFolder"] = "multiplayer",
                            ["worlds"] = g.Worlds, ["fullSyncSetting"] = true, ["saveDir"] = g.Worlds ? $"C:/x\\ssmp\\instances\\{instance}\\worlds-cache" : "C:/x\\ssmp" }
                    };
                    break;
                case "reflect/get": result = new JsonObject { ["value"] = g.Slot }; break;
                case "ssmp/connect" or "ssmp/host" or "save/load":
                    if (g.LoadFails) return Task.FromResult(new JsonObject { ["ok"] = false });
                    g.State = "PLAYING"; g.Connected = command != "save/load"; g.Hosting = command == "ssmp/host";
                    g.Slot = int.Parse(args!["slot"]!.ToString());
                    Loads.Add($"{instance}:{g.Slot}");
                    break;
                case "menu/main": g.State = "MAIN_MENU"; g.Connected = g.Hosting = false; break;
            }
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = result });
        }
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject { ["events"] = new JsonArray() });
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public static int Run() {
        _failures = 0;
        var dir = Path.Combine(Path.GetTempPath(), "harness-slotlock-" + Guid.NewGuid().ToString("N"));
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        var file = Path.Combine(dir, "slot-locks.json");
        var games = new Fake();
        foreach (var n in new[] { "pc-a", "pc-a-2", "pc-a-7", "pc-a-8" }) games.Games[n] = new Game();
        games.Games["pc-b"] = new Game { Machine = "other" };
        var locks = new SlotLocks(file, () => now);
        var b = new SlotLockBackend(games, locks);
        // strings, as a flow's params arrive
        JsonObject Do(string instance, string command, int? slot = null, int? port = null) {
            var args = new JsonObject();
            if (slot != null) args["slot"] = slot.ToString();
            if (port != null) args["port"] = port.ToString();
            return b.Call(instance, command, args, 1000).GetAwaiter().GetResult();
        }
        static bool Refused(JsonObject r) => (string?) r["error"]?["code"] == SlotLocks.Code;
        try {
            Check(Hx.Ok(Do("pc-a-7", "ssmp/host", 7, 26961)) && Hx.Ok(Do("pc-a-8", "ssmp/connect", 8, 26961)), "slots: two games take their own slots");
            var r = Do("pc-a-2", "ssmp/connect", 8);
            Check(Refused(r) && Hx.Err(r).Contains("pc-a-8") && !games.Loads.Contains("pc-a-2:8"), "slots: a slot another game has loaded is refused before the load: " + Hx.Err(r));
            Check(Refused(Do("pc-a-2", "save/load", 8)), "slots: save/load is refused the same way");
            Check(Hx.Ok(Do("pc-b", "save/load", 8)), "slots: a game on another PC has its own save folder");
            Do("pc-a-8", "menu/main");
            now += TimeSpan.FromMinutes(9);
            r = Do("pc-a-2", "ssmp/connect", 8);
            Check(Refused(r) && Hx.Err(r).Contains("used last by pc-a-8"), "slots: between leaving and rejoining the slot stays taken: " + Hx.Err(r));
            Check(Hx.Ok(Do("pc-a-8", "ssmp/connect", 8, 26961)), "slots: a game may always take its own slot again");
            Do("pc-a-8", "menu/main");
            now += TimeSpan.FromMinutes(11);
            Check(Hx.Ok(Do("pc-a-2", "ssmp/connect", 8)), "slots: after ten minutes another game may take it");
            r = Do("pc-a-8", "ssmp/connect", 8);
            Check(Refused(r), "slots: the earlier owner is refused while the new one plays it");
            Do("pc-a-2", "menu/main");
            games.Games.Remove("pc-a-2");
            Check(Hx.Ok(Do("pc-a-8", "ssmp/connect", 8)), "slots: a game that is gone holds nothing");
            games.Games["pc-a"].LoadFails = true;
            games.Games["pc-a-2"] = new Game();
            Do("pc-a", "ssmp/connect", 3);
            Check(Hx.Ok(Do("pc-a-2", "ssmp/connect", 3)), "slots: a load that failed leaves no claim behind");
            games.Games["pc-a"].LoadFails = false;
            r = Do("pc-a", "ssmp/host", 1, 26961);
            Check(Refused(r) && Hx.Err(r).Contains("port 26961") && Hx.Err(r).Contains("pc-a-7"), "ports: a second pair cannot host on a hosted port: " + Hx.Err(r));
            Check(Hx.Ok(Do("pc-a", "ssmp/host", 1, 26960)) && locks.HostPort(games, "pc-a").GetAwaiter().GetResult() == 26960, "ports: its own port is free and remembered");
            Do("pc-a-7", "menu/main");
            games.Games["pc-a"].State = "MAIN_MENU";
            games.Games["pc-a"].Hosting = games.Games["pc-a"].Connected = false;
            Check(Refused(Do("pc-a", "ssmp/host", 1, 26961)) && Hx.Ok(Do("pc-a-7", "ssmp/host", 7, 26961)), "ports: a port stays with its host between leaving and hosting again");

            // world-bound saves: every game loads "slot 1" of its own folder
            foreach (var n in new[] { "pc-a-3", "pc-a-4", "pc-a-5" }) games.Games[n] = new Game { Machine = "pc3", Worlds = true };
            Check(Hx.Ok(Do("pc-a-3", "ssmp/host", 1, 26970)) && Hx.Ok(Do("pc-a-4", "ssmp/connect", 1, 26970)), "slots: worlds share no slot");
            Check(Refused(Do("pc-a-5", "ssmp/host", 1, 26970)) && Hx.Ok(Do("pc-a-5", "ssmp/host", 1, 26971)), "ports: also guarded with worlds");
            games.Games["pc-a-6"] = new Game { Machine = "pc3" };
            Check(Hx.Ok(Do("pc-a-6", "save/load", 1)), "slots: a world game holds no slot of the shared folder");
            games.Games["pc-a-5"].Worlds = false;
            Check(Refused(Do("pc-a-5", "save/load", 1)), "slots: old slots stay guarded");
        } finally {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        return _failures;
    }
}
