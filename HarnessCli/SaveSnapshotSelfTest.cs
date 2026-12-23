using System.Text.Json.Nodes;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness selftest` part for save snapshots: the path and slot checks of SaveSnapshotPolicy (traversal, default folder, slot 0, unknown slot, ...) and the CLI's restore pre-flight.</summary>
public static class SaveSnapshotSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        Names();
        Slots();
        HiddenSlots();
        Folders();
        Traversal();
        ReadFileArg();
        SaveDiffTests();
        Files();
        Blockers();
        return _failures;
    }

    private static void Names() {
        foreach (var good in new[] { "boss-ready", "s22.v1", "A_1", "0day" }) Check(SaveSnapshotPolicy.CheckName(good) == null, $"snapshot: name '{good}' accepted");
        foreach (var bad in new[] { "", "../x", "a/b", "a\\b", "..", ".hidden", "a..b", "-x", "name.", "a b", "C:x", "CON", "nul.txt", new string('a', 101) })
            Check(SaveSnapshotPolicy.CheckName(bad) != null, $"snapshot: name '{(bad.Length > 20 ? bad.Substring(0, 20) + "..." : bad)}' refused");
        Check(SaveSnapshotPolicy.CheckName(null) != null, "snapshot: null name refused");
    }

    private static void HiddenSlots() {
        foreach (var s in new[] { 5, 6, 7, 8 }) {
            Check(!SaveSnapshotPolicy.IsValidSlot(s) && SaveSnapshotPolicy.IsValidSlot(s, true), $"hidden: slot {s} only with the multiplayer folder active");
            Check(SaveSnapshotPolicy.CheckSlots(new[] { s }, out _, true) == null && SaveSnapshotPolicy.CheckSlots(new[] { s }, out _) is { } e && e.Contains("multiplayer"), $"hidden: CheckSlots slot {s} both ways");
            Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { s }, false, out _, true) == null && SaveSnapshotPolicy.CheckEmptySlots(new[] { s }, false, out _) != null, $"hidden: empty-slot {s} both ways");
            Check(SaveSnapshotPolicy.ResolveSlotFile("/saves/ssmp", s, null, out var rel, out _, true) == null && rel == $"user{s}.dat"
                && SaveSnapshotPolicy.ResolveSlotFile("/saves/ssmp", s, null, out _, out _) != null, $"hidden: save/read file of slot {s} both ways");
            Check(SaveSnapshotPolicy.IsSlotFile(s, $"user{s}.dat.bak1") && SaveSnapshotPolicy.IsSlotFile(s, $"Restore_Points{s}/restoreData1.dat") && SaveSnapshotPolicy.SlotOfFile($"user{s}.dat") == s,
                $"hidden: files of slot {s} are recognised (name matching is not a permission)");
            // the game's Platform.IsSaveSlotIndexValid
            Check(SaveSnapshotPolicy.GameSlotValid(s, false, () => true) && !SaveSnapshotPolicy.GameSlotValid(s, false, () => false), $"hidden: the game accepts slot {s} only while the multiplayer folder is active");
        }

        foreach (var bad in new[] { -1, 0, 9, 10 }) {
            Check(!SaveSnapshotPolicy.IsValidSlot(bad, true) && SaveSnapshotPolicy.CheckSlots(new[] { bad }, out _, true) != null, $"hidden: slot {bad} refused even with the multiplayer folder active");
        }

        foreach (var bad in new[] { -1, 9 }) Check(!SaveSnapshotPolicy.GameSlotValid(bad, false, () => true), $"hidden: the game still refuses slot {bad}");
        var asked = false;
        foreach (var s in new[] { 0, 1, 4 }) Check(SaveSnapshotPolicy.GameSlotValid(s, true, () => asked = true), $"hidden: the game's own slot {s} stays valid");
        Check(!asked, "hidden: the folder is only asked about for hidden slots");
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 1, 5 }, false, out _, true) != null, "hidden: slot 1 protection unchanged with hidden slots on");

        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 6, 5 }, new[] { 4, 3 }, true, out var pairs) == null && pairs.SequenceEqual(new[] { (3, 5), (4, 6) }), "map: fromSlots pairs by position, ordered by target");
        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 3, 4 }, null, false, out var same) == null && same.SequenceEqual(new[] { (3, 3), (4, 4) }), "map: without fromSlots every slot restores itself");
        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 3 }, new[] { 3 }, false, out _) == null, "map: fromSlots naming the slot itself is fine");
        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 5 }, new[] { 1 }, true, out _) == null, "map: the 100% copy of slot 1 may be a SOURCE");
        foreach (var (to, src) in new[] { (1, 3), (2, 5), (4, 3), (5, 0), (5, 9), (9, 3), (0, 3) })
            Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { to }, new[] { src }, true, out _) != null, $"map: {src} -> {to} refused");
        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 5 }, new[] { 3 }, false, out _) != null, "map: target 5 refused while the multiplayer folder is not active");
        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 5, 6 }, new[] { 3 }, true, out _) != null && SaveSnapshotPolicy.CheckRestoreMap(null, null, true, out _) != null, "map: length mismatch and missing slots refused");

        Check(SaveSnapshotPolicy.CheckRestoreMap(new[] { 7, 8 }, new[] { 1, 6 }, true, out _) == null && SaveSnapshotPolicy.MapSlotFile("Restore_Points3/restoreData1.dat", 3, 8) == "Restore_Points8/restoreData1.dat", "map: slots 7/8 are targets and sources like 5/6");
        Check(SaveSnapshotPolicy.MapSlotFile("user3.dat", 3, 5) == "user5.dat" && SaveSnapshotPolicy.MapSlotFile("user3.dat.bak2", 3, 5) == "user5.dat.bak2"
            && SaveSnapshotPolicy.MapSlotFile("user3_1.1.33404.dat", 3, 5) == "user5_1.1.33404.dat" && SaveSnapshotPolicy.MapSlotFile("Restore_Points3\\NODELrestoreData3.dat", 3, 6) == "Restore_Points6/NODELrestoreData3.dat"
            && SaveSnapshotPolicy.MapSlotFile("user3.dat", 3, 3) == "user3.dat", "map: file names follow the target slot");
        var threw = false;
        try { SaveSnapshotPolicy.MapSlotFile("user1.dat", 3, 5); } catch (ArgumentException) { threw = true; }
        Check(threw, "map: a file of another slot is not renamed");
    }

    private static void Slots() {
        Check(SaveSnapshotPolicy.CheckSlots(new[] { 3, 1 }, out var o) == null && o.SequenceEqual(new[] { 1, 3 }), "snapshot: slots [3,1] accepted and ordered");
        Check(SaveSnapshotPolicy.CheckSlots(new[] { 0 }, out _) is { } e0 && e0.Contains("slot 0"), "snapshot: slot 0 (user.dat) refused");
        Check(SaveSnapshotPolicy.CheckSlots(new[] { 1, 0 }, out _) != null, "snapshot: slot 0 among valid slots refused");
        foreach (var bad in new[] { 5, -1, 99 }) Check(SaveSnapshotPolicy.CheckSlots(new[] { bad }, out _) is { } e && e.Contains("unknown"), $"snapshot: unknown slot {bad} refused");
        Check(SaveSnapshotPolicy.CheckSlots(null, out _) != null && SaveSnapshotPolicy.CheckSlots(Array.Empty<int>(), out _) != null, "snapshot: slots are required, no default");
        Check(SaveSnapshotPolicy.CheckSlots(new[] { 2, 2 }, out _) != null, "snapshot: duplicate slot refused");
    }

    private static void Folders() {
        const string def = "C:/Users/x/AppData/LocalLow/Team Cherry/Hollow Knight Silksong/1234";
        Check(SaveSnapshotPolicy.CheckSaveFolders(def + "/ssmp", def) == null, "folders: <default>/ssmp accepted");
        Check(SaveSnapshotPolicy.CheckSaveFolders(def.Replace('/', '\\') + "\\ssmp\\", def) == null, "folders: backslashes and trailing separator accepted");
        Check(SaveSnapshotPolicy.CheckSaveFolders(def, def) != null, "folders: multiplayer folder == default folder refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders(def + "/ssmp/../", def) != null, "folders: ssmp/.. (= default folder) refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders(def.ToUpperInvariant() + "/ssmp/..", def) != null, "folders: default folder in another case refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders(null, def) != null && SaveSnapshotPolicy.CheckSaveFolders("", def) != null, "folders: unresolved multiplayer folder refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders("ssmp", def) != null && SaveSnapshotPolicy.CheckSaveFolders("../ssmp", def) != null, "folders: relative multiplayer folder refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders("C:/other/place", def) != null, "folders: a folder that is not called ssmp refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders("C:/elsewhere/ssmp", def) != null, "folders: an ssmp folder that is not inside the default folder refused");
        Check(SaveSnapshotPolicy.CheckSaveFolders(def + "/other/ssmp", def) != null, "folders: a nested ssmp folder (not a direct child) refused");
        const string root = "C:/Users/x/AppData/Local/ssmp-harness/save-snapshots";
        Check(SaveSnapshotPolicy.CheckSnapshotRoot(root, def + "/ssmp", def) == null, "snapshot folder: outside both save folders accepted");
        Check(SaveSnapshotPolicy.CheckSnapshotRoot(def + "/ssmp/snaps", def + "/ssmp", def) != null, "snapshot folder: inside the multiplayer folder refused");
        Check(SaveSnapshotPolicy.CheckSnapshotRoot(def + "/snaps", def + "/ssmp", def) != null, "snapshot folder: inside the default folder refused");
        Check(SaveSnapshotPolicy.CheckSnapshotRoot("C:/Users/x/AppData", def + "/ssmp", def) != null, "snapshot folder: a parent of the save folders refused");
        Check(SaveSnapshotPolicy.CheckSnapshotRoot("snaps", def + "/ssmp", def) != null && SaveSnapshotPolicy.CheckSnapshotRoot("", def + "/ssmp", def) != null, "snapshot folder: relative or empty refused");
        Check(SaveSnapshotPolicy.CheckSnapshotRoot("/home/u/snaps", "/home/u/save/ssmp", "/home/u/save") == null, "folders: POSIX paths work too");
    }

    private static void Traversal() {
        const string b = "C:/snap/files";
        Check(SaveSnapshotPolicy.ResolveInside(b, "user1.dat", out var full) == null && full == "C:/snap/files/user1.dat", "traversal: plain file resolves inside");
        Check(SaveSnapshotPolicy.ResolveInside(b, "Restore_Points1/restoreData1.dat", out _) == null, "traversal: sub folder file resolves inside");
        foreach (var bad in new[] { "../user1.dat", "..\\user1.dat", "a/../../x", "..", ".", "/etc/passwd", "\\\\server\\share\\x", "C:/x", "C:\\x", "a//b", "a/./b", "user1.dat.", "x:y", "a|b", "" })
            Check(SaveSnapshotPolicy.ResolveInside(b, bad, out _) != null, $"traversal: '{bad}' refused");
        Check(SaveSnapshotPolicy.ResolveInside("relative", "x", out _) != null, "traversal: relative base refused");
        Check(SaveSnapshotPolicy.Lexical("C:/a/b/../../..") == null, "traversal: climbing above the root is detected");
        Check(SaveSnapshotPolicy.Lexical("C:/a/b/../c") == "C:/a/c", "traversal: dot-dot segments resolve lexically");
    }

    private static void SaveDiffTests() {
        var tmp = Path.Combine(Path.GetTempPath(), "harness-savediff-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try {
            var cj = Path.Combine(tmp, "save-field-classes.json");
            File.WriteAllText(cj, """{"playerData":[{"name":"defeatedBoss","type":"bool","class":"world","category":"boss"},{"name":"hasDash","type":"bool","class":"personal","category":"ability"}],"sceneItemRules":[{"kind":"any","idRegex":"^Bench","class":"personal","category":"bench"}],"sceneItemDefault":{"class":"world","category":"default"}}""");
            var classes = SaveClasses.Load(cj, Path.Combine(tmp, "none.json"));
            JsonObject D(string json) => (JsonObject) JsonNode.Parse(json)!;
            var a = D("""
{"size":306970,"counts":{"playerData":6,"scenes":2,"sceneItems":3},"playerData":{"defeatedBoss":false,"hasDash":true,"playTime":10.5,"currentArea":"A","mystery":1,"gone":5},
                "sceneItems":{"Bone_01":{"Lever|bool":false,"Bench1|bool":false,"Coins|int":2},"Only_A":{"Door|bool":true}}}
""");
            var b = D("""
{"size":300038,"counts":{"playerData":6,"scenes":2,"sceneItems":3},"playerData":{"defeatedBoss":true,"hasDash":true,"playTime":99.0,"currentArea":"B","mystery":2,"newField":7},
                "sceneItems":{"Bone_01":{"Lever|bool":true,"Bench1|bool":true,"Coins|int":2},"Brand_New_Scene":{"X|bool":true}}}
""");
            var e = SaveDiff.Compute(a, b, classes);
            SaveDiff.Entry? Find(string k) => e.FirstOrDefault(x => x.Key == k);
            Check(Find("defeatedBoss") is { Change: "changed", Class: "world", Noisy: false }, "save-diff: a changed world PlayerData field is classified world");
            Check(Find("hasDash") == null, "save-diff: an equal field is not listed");
            Check(Find("playTime") is { Noisy: true } && Find("currentArea") is { Noisy: true }, "save-diff: timers and currentArea are noisy");
            Check(Find("mystery") is { Class: "unclassified" } && Find("gone") is { Change: "removed" } && Find("newField") is { Change: "added" }, "save-diff: unknown fields are unclassified; removed and added fields are reported");
            Check(Find("Bone_01|Lever|bool") is { Change: "changed", Class: "world" } && Find("Bone_01|Bench1|bool") is { Class: "personal" }, "save-diff: scene items are classified by the SSMP rules (bench = personal)");
            Check(Find("Bone_01|Coins|int") == null, "save-diff: an unchanged item is not listed");
            Check(Find("Only_A|Door|bool") is { Change: "removed" } && Find("Brand_New_Scene|X|bool") is { Change: "added" }, "save-diff: items of scenes that exist in only one file are covered (no scene list)");
            var text = SaveDiff.Format("A", "B", e, a, b, 50);
            Check(text.Contains("== world") && text.Contains("== personal") && text.Contains("== unclassified") && text.Contains("== noisy") && text.IndexOf("== noisy", StringComparison.Ordinal) > text.IndexOf("== world", StringComparison.Ordinal), "save-diff: output has world, personal, unclassified and a separate noisy section");
            Check(text.Contains("~ defeatedBoss: false -> true") && text.Contains("+ newField = 7") && text.Contains("- gone (was 5)") && text.Contains("306970 bytes"), "save-diff: lines show added / removed / changed values and the file sizes");
            var capped = SaveDiff.Format("A", "B", e, a, b, 1);
            Check(capped.Contains("more (see the report file)"), "save-diff: long groups are cut with a pointer to the report");
            Check(SaveDiff.Compute(a, a, classes).Count == 0, "save-diff: identical dumps differ in nothing");
            var unloaded = SaveDiff.Compute(a, b, SaveClasses.Load(Path.Combine(tmp, "missing.json"), Path.Combine(tmp, "none.json")));
            Check(unloaded.All(x => x.Class == "unclassified"), "save-diff: without the classification everything is unclassified");
            var s0 = SaveDiff.ParseSource("", 2); var s1 = SaveDiff.ParseSource("snapshot:before:Restore_Points2/restoreData1.dat", 2); var s2 = SaveDiff.ParseSource("user2.dat.bak1", 2); var s3 = SaveDiff.ParseSource("snapshot:s1", 3);
            Check(s0 is { Snapshot: null, File: "user2.dat" } && s1 is { Snapshot: "before", File: "Restore_Points2/restoreData1.dat" } && s2 is { Snapshot: null, File: "user2.dat.bak1" } && s3 is { Snapshot: "s1", File: "user3.dat" }, "save-diff: source specs (current, snapshot:NAME[:FILE], plain file name)");
        } finally {
            try { Directory.Delete(tmp, true); } catch (IOException) { /* temp */ }
        }
    }

    private static void ReadFileArg() {
        const string mp = "/saves/ssmp";
        Check(SaveSnapshotPolicy.ResolveSlotFile(mp, 2, null, out var rel, out var full) == null && rel == "user2.dat" && full == "/saves/ssmp/user2.dat", "save/read file: default is the slot's primary file");
        foreach (var ok in new[] { "user2.dat.bak1", "user2.dat.bak", "user2_1.1.33404.dat", "Restore_Points2/restoreData1.dat", "Restore_Points2\\NODELrestoreData3.dat" })
            Check(SaveSnapshotPolicy.ResolveSlotFile(mp, 2, ok, out var r2, out var f2) == null && f2.StartsWith(mp + "/") && !r2.Contains('\\'), $"save/read file: '{ok}' accepted for slot 2");
        foreach (var bad in new[] { "user1.dat", "user1.dat.bak1", "Restore_Points1/restoreData1.dat", "shared.dat", "user.dat", "../user2.dat", "..\\user2.dat", "/etc/passwd", "C:/user2.dat", "user2.dat/../user1.dat",
                     "user2.dat.new", "user2.dat.harness-tmp", "Restore_Points2/../user2.dat", "Restore_Points2/sub/restoreData1.dat", "Restore_Points2", "Restore_Points2/", "settings.json", "ssmp.json", "user22.dat", "user2.dat." })
            Check(SaveSnapshotPolicy.ResolveSlotFile(mp, 2, bad, out _, out _) != null, $"save/read file: '{bad}' refused for slot 2");
        Check(SaveSnapshotPolicy.ResolveSlotFile(mp, 0, "user.dat", out _, out _) != null && SaveSnapshotPolicy.ResolveSlotFile(mp, 5, null, out _, out _) != null, "save/read file: slot 0 and 5 refused");
        Check(SaveSnapshotPolicy.ResolveSlotFile("relative", 2, null, out _, out _) != null, "save/read file: relative base folder refused");
        Check(SaveSnapshotPolicy.CheckName("../x") != null && SaveSnapshotPolicy.CheckName("a/b") != null && SaveSnapshotPolicy.CheckName("before-s23") == null, "save/read snapshot: names are single folder names");
    }

    private static void Files() {
        Check(SaveSnapshotPolicy.IsSlotFile(1, "user1.dat") && SaveSnapshotPolicy.IsSlotFile(4, "user4.dat"), "files: user<N>.dat belongs to slot N");
        Check(!SaveSnapshotPolicy.IsSlotFile(2, "user1.dat"), "files: user1.dat is not slot 2");
        Check(!SaveSnapshotPolicy.IsSlotFile(0, "user.dat") && !SaveSnapshotPolicy.IsSlotFile(1, "user.dat"), "files: user.dat (slot 0) is never a slot file");
        Check(SaveSnapshotPolicy.IsSlotFile(1, "user1.dat.bak1") && SaveSnapshotPolicy.IsSlotFile(1, "user1.dat.bak"), "files: .bak backups belong to the slot");
        Check(SaveSnapshotPolicy.IsSlotFile(1, "user1_1.1.33404.dat"), "files: version backup belongs to the slot");
        Check(SaveSnapshotPolicy.IsSlotFile(3, "Restore_Points3/restoreData2.dat") && SaveSnapshotPolicy.IsSlotFile(3, "Restore_Points3\\NODELrestoreData2.dat"), "files: restore points belong to the slot");
        Check(!SaveSnapshotPolicy.IsSlotFile(3, "Restore_Points1/restoreData2.dat"), "files: restore points of another slot are not slot 3");
        foreach (var no in new[] { "shared.dat", "user1.dat.new", "user1.dat.harness-tmp", "user1.dat.del", "settings.json", "user10.dat", "user1.dat/../user2.dat", "../user1.dat", "user1.datx", "Restore_Points1/../user1.dat", "Restore_Points1/x/restoreData1.dat" })
            Check(!SaveSnapshotPolicy.IsSlotFile(1, no), $"files: '{no}' is not a slot 1 file");
        Check(SaveSnapshotPolicy.SlotOfFile("user3.dat.bak2") == 3 && SaveSnapshotPolicy.SlotOfFile("shared.dat") == 0, "files: slot of a file name");
        Check(SaveSnapshotPolicy.Sha256Hex(System.Text.Encoding.ASCII.GetBytes("abc")) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "sha256: known vector");
        Check(SaveSnapshotPolicy.PreRestoreName(new DateTime(2026, 12, 21, 3, 4, 5, DateTimeKind.Utc), "boss") == "pre-restore-20261221-030405-boss" && SaveSnapshotPolicy.CheckName(SaveSnapshotPolicy.PreRestoreName(DateTime.UtcNow, new string('a', 90))) == null, "snapshot: pre-restore name is a valid snapshot name");
    }

    private static void Blockers() {
        SaveSnapshots.InstanceState S(string i, string? gs, bool? tr = false, bool? c = false, bool? h = false) => new(i, gs, tr, c, h);
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", "MAIN_MENU"), S("pc-a-2", "MAIN_MENU") }).Count == 0, "restore pre-flight: all instances idle at the main menu is fine");
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", "MAIN_MENU"), S("pc-a-2", "PLAYING") }) is { Count: 1 } b1 && b1[0].Contains("pc-a-2"), "restore pre-flight: one instance in game blocks");
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", "MAIN_MENU", c: true) }).Count == 1, "restore pre-flight: connected to a server blocks");
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", "MAIN_MENU", h: true) }).Count == 1, "restore pre-flight: hosting blocks");
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", "MAIN_MENU", tr: true) }).Count == 1, "restore pre-flight: scene transition blocks");
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", null) }).Count == 1, "restore pre-flight: unknown state blocks");
        SaveSnapshots.InstanceState P(int? slot, bool? tr = false) => new("pc-a-5", "PLAYING", tr, true, true, slot);
        int[] first = { 1, 2, 3, 4 };
        Check(SaveSnapshots.RestoreBlockers(new[] { S("pc-a", "MAIN_MENU"), P(5) }, first).Count == 0, "restore pre-flight: a game playing in another slot does not block");
        Check(SaveSnapshots.RestoreBlockers(new[] { P(4) }, first).Count == 1 && SaveSnapshots.RestoreBlockers(new[] { P(null) }, first).Count == 1 && SaveSnapshots.RestoreBlockers(new[] { P(0) }, first).Count == 1, "restore pre-flight: playing in a named or unknown slot blocks");
        Check(SaveSnapshots.RestoreBlockers(new[] { P(5, true) }, first).Count == 1 && SaveSnapshots.RestoreBlockers(new[] { P(5) }).Count == 1, "restore pre-flight: a transition blocks, and without the slots every game in play does");
        Check(SaveSnapshots.ParseSlots("3,4")!.SequenceEqual(new[] { 3, 4 }) && SaveSnapshots.ParseSlots("[1, 2]")!.SequenceEqual(new[] { 1, 2 }) && SaveSnapshots.ParseSlots("x") == null, "restore: slots text parsing");
    }
}
