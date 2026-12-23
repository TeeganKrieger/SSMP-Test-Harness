using System.Text.Json.Nodes;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Selftests of flag-map with made-up scan results.</summary>
internal static class FlagMapSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} flag-map: {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        Check(FlagRefs.ModeOf("SetPlayerDataBool") == "write" && FlagRefs.ModeOf("PlayerDataIntAdd") == "write" && FlagRefs.ModeOf("IncrementPlayerDataInt") == "write", "setting actions are writes");
        Check(FlagRefs.ModeOf("PlayerDataBoolTest") == "read" && FlagRefs.ModeOf("GetPlayerDataInt") == "read" && FlagRefs.ModeOf("DeactivateIfPlayerdataTrue") == "read", "tests and gets are reads");
        Check(FlagRefs.ModeOf("BattleScene") == "ref", "an unclear name is a plain reference");
        Check(FlagRefs.AdditiveParent("Bone_East_08_boss_golem_rest") == "Bone_East_08" && FlagRefs.AdditiveParent("Greymoor_08_caravan") == "Greymoor_08" && FlagRefs.AdditiveParent("Bay_Cave_11") == null, "additive scenes name their room");
        Check(FlagRefs.Selected("Bay_Cave_11", "Coral_*,Bay_*") && FlagRefs.Selected("Tut_01", "all") && !FlagRefs.Selected("Tut_01", "Bay_*"), "scene selection");

        var (rooms, orphans) = FlagMap.Plan(["A_02", "A_01", "A_01_boss", "Slow_01", "Lost_01_boss"], "all", new HashSet<string> { "A_01" });
        Check(rooms.Select(r => r.Name).SequenceEqual(["A_02", "Slow_01", "A_01"]) && rooms.Last().Additive.SequenceEqual(["A_01_boss"]) && orphans.SequenceEqual(["Lost_01_boss"]), "plan: slow rooms last, additive with its room, orphan apart");

        JsonObject Ref(string f, string m, string src = "scene") => new() { ["f"] = f, ["m"] = m, ["p"] = "Obj", ["c"] = "X", ["src"] = src, ["sc"] = "A_01" };
        var files = new[] {
            new JsonObject { ["scene"] = "A_01", ["status"] = "ok", ["result"] = new JsonObject {
                ["fields"] = new JsonArray("defeatedZapGuard1", "dicePilgrimState", "nobody"), ["refs"] = new JsonArray(Ref("defeatedZapGuard1", "read"), Ref("defeatedZapGuard1", "read"), Ref("dicePilgrimState", "write", "prefab")) } },
            new JsonObject { ["scene"] = "B_01", ["status"] = "load-failed", ["error"] = "timeout" }
        };
        var (uses, fields, scanned, failed) = FlagMapReport.Read(files);
        Check(uses.Count == 2 && scanned.Count == 1 && failed.Count == 1, "scene files: duplicates dropped, failures kept");
        Check(FlagMapReport.Unused(fields, uses).SequenceEqual(["nobody"]), "unused fields");
        var answers = FlagMapReport.Answers("t", ["defeatedZapGuard1", "dicePilgrimState", "nobody"], uses, false);
        Check(answers.Contains("1 of 3") && answers.Contains("prefab/asset only") && answers.Contains("NOT complete"), "answers count rooms, not prefabs, and say when the tour is partial");
        var ledger = JsonNode.Parse("""{"units":{"world:world:a":{"pass":true,"checks":{}},"world:world:b":{"pass":false},"world:world:c":{"pass":true,"checks":{"live":{"skipped":true}}},"world:items:d":{"pass":false}}}""") as JsonObject;
        Check(FlagMapReport.WorldFlags(ledger!, true).SequenceEqual(["b"]) && FlagMapReport.WorldFlags(ledger!, false).SequenceEqual(["a", "b", "c"]), "world flags of the ledger");
        return _failures;
    }
}
