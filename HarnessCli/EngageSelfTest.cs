using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftest of the engage step's grace period: a boss that engages by itself (recipe took effect / temporary invincibility) is not walked to and no recipe is regenerated; an idle boss still is.</summary>
internal static class EngageSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    private sealed class Game : IHarnessBackend {
        public int EntityReads;
        public int EngagesAfterReads = int.MaxValue; // the boss leaves its state from this read on
        public bool EngagesOnHeroSet;
        public bool Placed;
        public readonly List<string> Commands = [];
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            Commands.Add(command);
            var res = new JsonObject();
            if (command == "entities") {
                EntityReads++;
                var engaged = EntityReads > EngagesAfterReads || Placed;
                // Lace 1 like: invincible (Counter Stance) with fightActive=true; later the state moved on and it is vulnerable
                var state = engaged ? "ComboSlash 3" : "Counter Stance";
                res["entities"] = new JsonArray(new JsonObject {
                    ["name"] = "Lace Boss1", ["active"] = true, ["isDead"] = false, ["hp"] = 438, ["invincible"] = !engaged, ["fightActive"] = true, ["controlState"] = state,
                    ["fsmStates"] = new JsonObject { ["Control"] = state }, ["position"] = new JsonObject { ["x"] = 95.0, ["y"] = 7.5 }
                });
            } else if (command == "hero/set") {
                if (EngagesOnHeroSet) Placed = true;
            } else if (command == "go/find") res["matches"] = new JsonArray();
            else if (command == "fsm/list") res["fsms"] = new JsonArray();
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    public static int Run() {
        _failures = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "harness-engage-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        var oldOverride = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", tmp);
        try {
            var g = new Game { EngagesAfterReads = 3 };
            var r = Engage.Run(g, "pc-a", "Lace Boss1", "lace1", null, 20000, true, true, true, CancellationToken.None, 4000).GetAwaiter().GetResult();
            Check((bool?) r["engaged"] == true && (string?) r["method"] == "natural" && r["recipe"] == null && !g.Commands.Contains("hero/set") && !g.Commands.Contains("fsm/send"),
                "engage: a boss that leaves its state during the grace period counts as engaged, nothing is walked or sent, no recipe is written");
            Check(!Directory.Exists(Path.Combine(tmp, "recipes")) || Directory.GetFiles(Path.Combine(tmp, "recipes")).Length == 0, "engage: no recipe file is created or replaced when the fight engaged by itself");
            var g2 = new Game { EngagesOnHeroSet = true };
            var r2 = Engage.Run(g2, "pc-a", "Lace Boss1", "lace1", null, 20000, false, true, false, CancellationToken.None, 1000).GetAwaiter().GetResult();
            Check((bool?) r2["engaged"] == true && (string?) r2["method"] != "natural" && g2.Commands.Contains("hero/set"), "engage: a boss still idle after the grace period is walked to as before");
        } catch (Exception e) {
            Check(false, "engage selftest threw " + e);
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", oldOverride);
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }

        return _failures;
    }
}
