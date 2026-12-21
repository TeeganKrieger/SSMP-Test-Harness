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
        Folders();
        Traversal();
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
        Check(SaveSnapshots.ParseSlots("3,4")!.SequenceEqual(new[] { 3, 4 }) && SaveSnapshots.ParseSlots("[1, 2]")!.SequenceEqual(new[] { 1, 2 }) && SaveSnapshots.ParseSlots("x") == null, "restore: slots text parsing");
    }
}
