using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftests of the flag sweep: entries got by visiting and leaving rooms, and what the ledger still owes.</summary>
internal static class WorldSweepSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        var game = new Fake();
        var keys = new List<string> { "Room_1|Lever", "Room_1|Quiet", "Room_1|Gone", "Memory_X|Thing", "Broken|Thing" };
        var values = new Dictionary<string, object?>();
        var outcome = WorldPrime.Visit(game, "a", keys, _ => "bool", ks => Task.FromResult(ks.ToDictionary(k => k, k => game.Stored.TryGetValue(k, out var v) ? (object?) v : null)),
            values, [], 0).GetAwaiter().GetResult();
        Check(values.GetValueOrDefault("Room_1|Lever") is true && values.GetValueOrDefault("Room_1|Quiet") is false && !values.ContainsKey("Room_1|Gone"),
            "sweep: leaving the room writes the entry; an object that writes none is tested through the save data");
        Check(outcome.ThroughSaveData.SetEquals(["Room_1|Quiet"]) && outcome.NotInRoom.Keys.SequenceEqual(["Room_1|Gone"]) && outcome.NotInRoom["Room_1|Gone"].SequenceEqual(["Lever", "Quiet"]) &&
              outcome.RoomNotLoaded.SetEquals(["Memory_X|Thing", "Broken|Thing"]), "sweep: not in the room (with the room's items) is told from a room that did not load");
        Check(game.Loads.SequenceEqual(["Room_1", "Bay_01", "Broken"]) && !game.God, "sweep: one visit per room, memory rooms not loaded, god mode off again");

        var dir = Path.Combine(Path.GetTempPath(), "harness-sweep-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try {
            string Data(string merge) => "{\"playerData\":{\"A\":{\"Sync\":true},\"B\":{\"Sync\":true},\"C\":{\"Sync\":true},\"D\":{\"Sync\":true,\"Class\":\"" + merge +
                "\"},\"E\":{\"Sync\":true},\"F\":{\"Sync\":true}},\"persistentBoolItems\":[],\"persistentIntItems\":[]}";
            var file = Path.Combine(dir, "save-data.json");
            File.WriteAllText(file, Data("world"));
            var ledger = LedgerStore.Open(Path.Combine(dir, "ledger.json"));
            void Record(string name, bool pass, bool skipped, string? verdict = null) => ledger.Record(new UnitOutcome {
                Id = "world:world:" + name, Pass = pass, Verdict = verdict, Checks = new JsonArray(new JsonObject { ["name"] = "live", ["pass"] = pass, ["skipped"] = skipped })
            }, new Provenance("abc1234", "h", "p", "s"));
            Record("A", true, false);
            Record("B", false, false);
            Record("C", true, true);
            Record("D", true, false);
            Record("E", true, true, "not-testable");
            var all = "ABCDEF".Select(c => new WorldKey("world", c.ToString(), "bool")).ToList();
            var why = WorldGaps.Select(all, ledger, new Old(Data("personal")), file);
            Check(why.Count == 4 && why["world:world:B"] == "failed" && why["world:world:C"] == "skipped" && why["world:world:D"].StartsWith("entry changed") && why["world:world:F"] == "never run",
                "sweep: owed are the failed, skipped, changed and never run; passed and proven absent are not");
            var rooms = Enumerable.Range(0, 40).Select(i => new WorldKey("items", $"Room_{i / 4}|Item {i}", "bool", $"Room_{i / 4}")).ToList();
            Check(rooms.GroupBy(k => k.Scene).All(g => g.Select(k => WorldGaps.Part(k, 2)).Distinct().Count() == 1) && rooms.Select(k => WorldGaps.Part(k, 2)).Distinct().Count() == 2,
                "sweep: parts split by room, both get some");
        } finally {
            Directory.Delete(dir, true);
        }

        return _failures;
    }

    private sealed class Old(string text) : IChangeSource {
        public string? Head => "def5678";
        public IReadOnlyList<string>? ChangedFiles(string from) => [];
        public string? FileAt(string commit, string path) => text;
    }

    private sealed class Fake : IHarnessBackend {
        public readonly Dictionary<string, bool> Stored = new();
        public readonly List<string> Loads = new();
        public bool God;
        private string _scene = "Town";

        public Task<JsonObject> Call(string i, string command, JsonObject? args, int timeoutMs) {
            JsonObject result = new();
            switch (command) {
                case "hero/godmode":
                    if (args?["on"] is { } on) God = (bool) on;
                    result = new JsonObject { ["god"] = God };
                    break;
                case "scene/load":
                    // the lever writes its entry when its room is left
                    if (_scene == "Room_1") Stored["Room_1|Lever"] = true;
                    Loads.Add((string) args!["scene"]!);
                    if ((string) args["scene"]! == "Broken") return Task.FromResult(Hx.Fail("timeout", "no"));
                    _scene = (string) args["scene"]!;
                    break;
                case "status": result = new JsonObject { ["game"] = new JsonObject { ["scene"] = _scene, ["gameState"] = "PLAYING" }, ["hero"] = new JsonObject() }; break;
                case "scenedata/list-candidates":
                    result = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = "Lever", ["type"] = "bool" }, new JsonObject { ["id"] = "Quiet", ["type"] = "bool" }) };
                    break;
            }

            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = result });
        }

        public string Description => "made up";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
    }
}
