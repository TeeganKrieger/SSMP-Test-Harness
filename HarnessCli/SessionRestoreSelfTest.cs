using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftests of the restore ("always") step handling of a session whose unit lost an instance (no game, no daemon needed).</summary>
internal static class SessionRestoreSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }
    private static JsonObject J(string s) => (JsonObject) JsonNode.Parse(s)!;
    private static JsonArray A(string s) => (JsonArray) JsonNode.Parse(s)!;
    private static string S(JsonNode? n) => (string?) n ?? "";

    private const string Restore = """
        {"id":"r","group":"g","always":true,"flow":"boss-restore","instance":"pc-a","unit":"pc-a",
         "vars":{"hostInstance":"pc-a","clientInstance":"pc-a-2","otherInstance":"pc-a-2","admin":"pc-a","name":"x"}}
        """;

    /// <summary>Minimal simulated game: pc-a-2 never answers (as if it had crashed), everything else answers status.</summary>
    private sealed class DeadClientGame : IHarnessBackend {
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray(new JsonObject { ["instance"] = "pc-a" }));
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject { ["events"] = new JsonArray(), ["lastSeq"] = 0 });
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            if (instance == "pc-a-2") throw new HttpRequestException("no such instance");
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = new JsonObject {
                ["game"] = new JsonObject { ["scene"] = "Bay_01", ["gameState"] = "PLAYING", ["isInSceneTransition"] = false },
                ["ssmp"] = new JsonObject { ["present"] = true, ["connected"] = true } } });
        }
    }

    public static int Run() {
        _failures = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "harness-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", Path.Combine(tmp, "reports"));
        try {
            Pure();
            EndToEnd(tmp).GetAwaiter().GetResult();
        } catch (Exception e) {
            Check(false, "session restore selftest threw " + e);
        } finally {
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }

        return _failures;
    }

    private static void Pure() {
        var own = Session.OwnInstances(J(Restore));
        Check(own.Count == 2 && own.Contains("pc-a") && own.Contains("pc-a-2"), "own instances: from instance + flow vars (" + string.Join(",", own) + ")");
        Check(Session.OwnInstances(J("""{"id":"x","flow":"f","vars":{"name":"pc-zzz"}}""")).Count == 0, "own instances: unit instances / unrelated vars are not counted");

        var (s1, ran1, lost1) = Session.ReshapeAlways(J(Restore), i => i == "pc-a");
        Check(s1 != null && S(s1["instance"]) == "pc-a-2" && S(s1["vars"]!["otherInstance"]) == "" && S(s1["vars"]!["admin"]) == "pc-a-2" && S(s1["vars"]!["hostInstance"]) == ""
              && lost1.SequenceEqual(["pc-a"]) && ran1.SequenceEqual(["pc-a-2"]), "reshape: host dead -> client becomes instance, otherInstance blanked, admin replaced");
        var (s2, ran2, lost2) = Session.ReshapeAlways(J(Restore), i => i == "pc-a-2");
        Check(s2 != null && S(s2["instance"]) == "pc-a" && S(s2["vars"]!["otherInstance"]) == "" && S(s2["vars"]!["clientInstance"]) == "" && S(s2["vars"]!["admin"]) == "pc-a"
              && S(s2["vars"]!["hostInstance"]) == "pc-a" && lost2.SequenceEqual(["pc-a-2"]) && ran2.SequenceEqual(["pc-a"]), "reshape: client dead -> otherInstance blanked, host stays");
        var (s3, _, lost3) = Session.ReshapeAlways(J(Restore), _ => true);
        Check(s3 == null && lost3.Count == 2, "reshape: both dead -> not runnable");
        var (s4, _, lost4) = Session.ReshapeAlways(J(Restore), _ => false);
        Check(s4 != null && lost4.Count == 0 && S(s4["instance"]) == "pc-a" && S(s4["vars"]!["otherInstance"]) == "pc-a-2", "reshape: nothing dead -> unchanged");
        var (s5, _, _) = Session.ReshapeAlways(J("""{"id":"c","always":true,"call":{"instance":"pc-a-2","command":"status"}}"""), i => i == "pc-a-2");
        Check(s5 == null, "reshape: call step on a dead instance is not runnable");
        var (s6, _, _) = Session.ReshapeAlways(J("""{"id":"c","always":true,"call":{"instance":"pc-a","command":"status"}}"""), i => i == "pc-a-2");
        Check(s6 != null, "reshape: unit instances not counted (call step on a live instance stays runnable when the unit's other instance is dead)");

        var plan = A("""
            [{"id":"g-start","group":"g"},{"id":"g-def","group":"g"},{"id":"g-restore","group":"g","always":true},
             {"id":"h-start","group":"h"},{"id":"h-restore","group":"h","always":true},
             {"id":"k-start","group":"k"},{"id":"k-restore","group":"k","always":true},
             {"id":"m-start","group":"m"},{"id":"m-restore","group":"m","always":true}]
            """);
        var state = J("""
            {"g-start":{"status":"pass","startedAt":"t"},"g-def":{"status":"error","startedAt":"t"},"g-restore":{"status":"skipped-dead","unit":"A","evidence":"instance(s) dead: pc-a-3"},
             "h-start":{"status":"skipped-dead"},"h-restore":{"status":"skipped-dead"},
             "k-start":{"status":"pass","startedAt":"t"},"k-restore":{"status":"pass"},
             "m-start":{"status":"pass","startedAt":"t"}}
            """);
        var gaps = Session.RestoreGaps(plan, state, new JsonArray());
        var ids = gaps.OfType<JsonObject>().Select(g => S(g["step"])).ToList();
        Check(ids.SequenceEqual(["g-restore", "m-restore"]), "gaps: started group with skipped-dead restore listed; never-started group and passed restore not listed; started group with absent restore is 'not-run' (" + string.Join(",", ids) + ")");
        Check(S(gaps[1]!["status"]) == "not-run" && S(gaps[0]!["group"]) == "g", "gaps: statuses and group recorded");
        var partial = new JsonArray(Session.RestoreEntry("k-restore", "k", "A", "pass-partial", ["pc-a"], ["pc-a-2"], "pc-a-2 dead"));
        var gaps2 = Session.RestoreGaps(plan, state, partial);
        var pe = gaps2.OfType<JsonObject>().First(g => S(g["step"]) == "k-restore");
        Check(S(pe["status"]) == "pass-partial" && ((JsonArray) pe["notRestoredOn"]!).Single()!.ToString() == "pc-a-2", "gaps: partial entry listed with notRestoredOn");
        Check(Session.RestoreGaps(plan, J("""{"g-start":{"status":"pass","startedAt":"t"},"g-restore":{"status":"pass"}}"""), new JsonArray()).Count == 0
              && Session.RestoreGaps(new JsonArray(), new JsonObject(), null).Count == 0, "gaps: none -> empty");
    }

    private static async Task EndToEnd(string tmp) {
        // pc-a-2 is unreachable: g-start (a call on it) fails and marks it dead (infra), then the restore step (on pc-a only) must still run.
        var plan = Path.Combine(tmp, "plan.json");
        File.WriteAllText(plan, """
        { "name": "restoretest", "defaults": {"timeoutMs": 3000, "recover": true},
          "pools": {"pairs": [ {"name":"p1","vars":{"hostInstance":"pc-a","clientInstance":"pc-a-2"},"instances":["pc-a","pc-a-2"]} ]},
          "steps": [
            {"id":"g-start","pool":"pairs","group":"g","call":{"instance":"pc-a-2","command":"status"}},
            {"id":"g-def","pool":"pairs","group":"g","call":{"instance":"pc-a","command":"status"}},
            {"id":"g-restore","pool":"pairs","group":"g","always":true,"call":{"instance":"pc-a","command":"status"}},
            {"id":"n-start","pool":"pairs","group":"n","call":{"instance":"pc-a","command":"status"}},
            {"id":"n-restore","pool":"pairs","group":"n","always":true,"call":{"instance":"pc-a-2","command":"status"}}
          ] }
        """);
        var sp = Path.Combine(tmp, "state.json");
        var output = new StringWriter();
        await new Session().Run(new DeadClientGame(), new Args([plan, "--state", sp]), output);
        var st = (JsonObject) JsonNode.Parse(File.ReadAllText(sp))!;
        var steps = (JsonObject) st["steps"]!;
        string Stat(string id) => (string?) steps[id]?["status"] ?? "-";
        Check(Stat("g-restore") == "pass", $"e2e: restore step ran on the live instance although the unit lost pc-a-2 (g-restore {Stat("g-restore")}, g-def {Stat("g-def")}, g-start {Stat("g-start")})");
        var report = (JsonObject) JsonNode.Parse(File.ReadAllText(Path.Combine(tmp, "restoretest.report.json")))!;
        var gaps = ((JsonArray) report["restoreGaps"]!).OfType<JsonObject>().Select(g => S(g["step"])).ToList();
        Check(!gaps.Contains("g-restore") && !gaps.Contains("n-restore") && ((JsonArray) st["restores"]!).Count == 0, "e2e: report lists no gap for a restore that ran, none for a group that never started (" + string.Join(",", gaps) + ")");
        Check(File.ReadAllText(Path.Combine(tmp, "restoretest.report.md")).Contains("## Restores that did not happen"), "e2e: markdown report has the restores section");
    }
}
