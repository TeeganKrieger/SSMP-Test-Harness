using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Selftests of memory-loop against two made-up games whose GameObjects grow with every reading.</summary>
internal static class MemoryLoopSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        Check(ObjectNames.WithoutSuffix("Fly (3)(Clone)") == "Fly" && ObjectNames.WithoutSuffix("Sprite Mat (Instance)") == "Sprite Mat" &&
              ObjectNames.WithoutSuffix("Door (left) 2") == "Door (left) 2", "memory: copies of one thing have one name");
        Check(MemoryLoop.RisesEveryRound([9, 1, 2, 3]) && !MemoryLoop.RisesEveryRound([1, 2, 3, 3]) && !MemoryLoop.RisesEveryRound([1, 2]),
            "memory: rising is counted from the first round on");

        var dir = Path.Combine(Path.GetTempPath(), "harness-memory-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var games = new Fake();
            var o = new MemoryLoop.Options("a", "b", ["Room_1", "Room_2/right1"], 3, "Bay_01", 0, 0, dir);
            var text = new StringWriter();
            var code = MemoryLoop.Run(games, o, CancellationToken.None, text).GetAwaiter().GetResult();
            var summary = File.ReadAllText(Path.Combine(dir, "summary.md"));
            Check(code == 0 && File.ReadAllLines(Path.Combine(dir, "memory.jsonl")).Length == 8, "memory: a start reading and one per round, both games");
            Check(summary.Contains("| GameObject | 100 | 110 | 120 | 130 | 10 | YES |") && summary.Contains("| Mesh | 5 | 5 | 5 | 5 | 0 |  |") && summary.Contains("'Fly' 110 -> 130"),
                "memory: what rises every round is marked, with the names that grew");
            Check(games.Scene.All(x => x.Value == "Town") && games.Blocked.All(x => !x.Value) && games.God.All(x => !x.Value) &&
                  games.Loads.Count(l => l == "a Room_2 right1") == 3 && games.Loads.IndexOf("a Room_1 left1") < games.Loads.IndexOf("b Room_1 left1"),
                "memory: host enters first; rooms, god mode and saving are put back");

            Check(summary.Contains("| (nameless) | DontSave | 4..8 | 5 | 6 | 7 | 8 |") && summary.Contains("| 3 | YES |"), "memory: mesh names that rise every round have their own table");

            var refusing = new Fake { RefuseBlock = "b" };
            var code2 = MemoryLoop.Run(refusing, o with { Dir = dir + "-2" }, CancellationToken.None, new StringWriter()).GetAwaiter().GetResult();
            Check(code2 == 2 && refusing.Loads.Count == 0 && !refusing.Blocked["a"], "memory: a game that cannot block saving is not moved, the other is unblocked");
        } finally {
            foreach (var d in new[] { dir, dir + "-2" })
                if (Directory.Exists(d)) Directory.Delete(d, true);
        }

        return _failures;
    }

    private sealed class Fake : IHarnessBackend {
        public readonly Dictionary<string, string> Scene = new() { ["a"] = "Town", ["b"] = "Town" };
        public readonly Dictionary<string, bool> Blocked = new() { ["a"] = false, ["b"] = false }, God = new() { ["a"] = false, ["b"] = false };
        private readonly Dictionary<string, int> _reads = new() { ["a"] = 0, ["b"] = 0 };
        public readonly List<string> Loads = new();
        public string RefuseBlock = "";

        public Task<JsonObject> Call(string i, string command, JsonObject? args, int timeoutMs) {
            JsonObject result = new();
            switch (command) {
                case "status": result = new JsonObject { ["game"] = new JsonObject { ["scene"] = Scene[i] }, ["hero"] = new JsonObject() }; break;
                case "scene/load":
                    Scene[i] = (string) args!["scene"]!;
                    Loads.Add($"{i} {Scene[i]} {(string?) args["gate"]}");
                    break;
                case "save/block":
                    if (i == RefuseBlock) return Task.FromResult(Hx.Fail("default_saves_protected", "refused"));
                    Blocked[i] = (bool) args!["on"]!;
                    break;
                case "hero/godmode":
                    if (args?["on"] is { } on) God[i] = (bool) on;
                    result = new JsonObject { ["god"] = God[i] };
                    break;
                case "perf/memory":
                    var n = 100 + 10 * _reads[i]++;
                    result = new JsonObject {
                        ["bytes"] = new JsonObject { ["managed"] = 1048576 * n }, ["counts"] = new JsonObject { ["GameObject"] = n, ["Mesh"] = 5 },
                        ["top"] = new JsonObject {
                            ["GameObject"] = new JsonArray(new JsonObject { ["name"] = "Fly", ["count"] = n }),
                            ["Mesh"] = new JsonArray(new JsonObject { ["name"] = "(nameless)", ["hideFlags"] = "DontSave", ["count"] = 3 + _reads[i] + 1, ["orphans"] = 3, ["vertices"] = "4..8" })
                        }
                    };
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
