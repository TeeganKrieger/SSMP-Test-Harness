using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness selftest` part for the manual session: empty-slot policy and file moves (on a temp folder), restore of emptied slots byte for byte, display policy, and the refusals of manual-session.</summary>
public static class ManualSessionSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        EmptySlotPolicy();
        EmptyAndRestoreOnDisk();
        DisplayPolicyTests();
        SessionPure();
        SessionRefusals().GetAwaiter().GetResult();
        return _failures;
    }

    private static void EmptySlotPolicy() {
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 4, 3 }, false, out var o) == null && o.SequenceEqual(new[] { 3, 4 }), "empty-slot: [4,3] accepted, ordered");
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 1 }, false, out _) is { } e1 && e1.Contains("allowSlot1"), "empty-slot: slot 1 refused without the explicit extra argument");
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 3, 1 }, false, out _) != null, "empty-slot: slot 1 among others refused without allowSlot1");
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 1, 2 }, true, out _) == null, "empty-slot: slot 1 accepted with allowSlot1=true");
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 0 }, true, out _) != null, "empty-slot: slot 0 (user.dat) refused even with allowSlot1");
        Check(SaveSnapshotPolicy.CheckEmptySlots(new[] { 5 }, true, out _) != null && SaveSnapshotPolicy.CheckEmptySlots(new[] { 2, 2 }, false, out _) != null, "empty-slot: unknown and duplicate slots refused");
        Check(SaveSnapshotPolicy.CheckEmptySlots(null, false, out _) != null && SaveSnapshotPolicy.CheckEmptySlots(Array.Empty<int>(), true, out _) != null, "empty-slot: slots are required, no default");
        Check(SaveEmptySlot.Check("3,4", false, out var cs) == null && cs.SequenceEqual(new[] { 3, 4 }) && SaveEmptySlot.Check("1,3", false, out _) != null && SaveEmptySlot.Check("x", true, out _) != null, "empty-slot: CLI check parses and applies the policy");
        var t = new DateTime(2026, 12, 21, 10, 5, 7, DateTimeKind.Utc);
        Check(SaveSnapshotPolicy.PreEmptyName(t, new[] { 3, 4 }) == "pre-empty-20261221-100507-slots3-4" && SaveSnapshotPolicy.CheckName(SaveSnapshotPolicy.PreEmptyName(t, new[] { 3, 4 })) == null, "empty-slot: pre-empty snapshot name is a valid snapshot name");
        Check(SaveSnapshotPolicy.CheckName(SaveSnapshotPolicy.EmptiedName(t, new[] { 3 })) == null && SaveSnapshotPolicy.CheckName(SaveSnapshotPolicy.ExtraName(t, new string('a', 100))) == null, "empty-slot: emptied / extra folder names are valid names");
        Check(SaveSnapshotPolicy.RestoreMissingSlots(new[] { 3, 4 }, new[] { 3 }, new[] { 4 }, false).SequenceEqual(new[] { 4 }), "restore: a slot recorded empty is refused without moveExtra");
        Check(SaveSnapshotPolicy.RestoreMissingSlots(new[] { 3, 4 }, new[] { 3 }, new[] { 4 }, true).Count == 0, "restore: a slot recorded empty is accepted with moveExtra");
        Check(SaveSnapshotPolicy.RestoreMissingSlots(new[] { 2 }, new[] { 3 }, new[] { 4 }, true).SequenceEqual(new[] { 2 }), "restore: a slot the snapshot knows nothing about stays refused");
    }

    private static Dictionary<string, byte[]> Tree(string dir) {
        var d = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!Directory.Exists(dir)) return d;
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) d[Path.GetRelativePath(dir, f).Replace('\\', '/')] = File.ReadAllBytes(f);
        return d;
    }

    private static bool Same(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b) => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v.SequenceEqual(kv.Value));

    private static void Put(string dir, string rel, string text) {
        var p = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, System.Text.Encoding.UTF8.GetBytes(text));
    }

    private static void EmptyAndRestoreOnDisk() {
        var root = Path.Combine(Path.GetTempPath(), "ssmp-manual-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var mp = Path.Combine(root, "game", "ssmp");
            var replaced = Path.Combine(root, "snapshots", "replaced");
            foreach (var n in new[] { 1, 3, 4 }) {
                Put(mp, $"user{n}.dat", $"slot {n} primary");
                Put(mp, $"user{n}.dat.bak1", $"slot {n} bak1");
                Put(mp, $"user{n}_1.0.33404.dat", $"slot {n} version");
                Put(mp, $"Restore_Points{n}/restoreData1.dat", $"slot {n} rp1");
                Put(mp, $"Restore_Points{n}/NODELrestoreData2.dat", $"slot {n} rp2");
            }

            Put(mp, "shared.dat", "shared");
            Put(mp, "ssmp-settings.json", "settings");
            Put(mp, "user3.dat.new", "temp file of the game: not a slot file");
            var before = Tree(mp);

            // "snapshot": a byte copy of slots 3 and 4 (what save/snapshot does, with its own hash checks)
            var snap = Path.Combine(root, "snapshots", "snapshots", "before", "files");
            foreach (var slot in new[] { 3, 4 }) foreach (var (rel, full) in SlotFileOps.ListSlotFiles(mp, slot)) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(snap, rel))!); File.Copy(full, Path.Combine(snap, rel)); }
            Check(Tree(snap).Count == 10 && !Tree(snap).ContainsKey("user3.dat.new"), "empty-slot disk: the slot listing holds user, bak, version and Restore_Points files of slots 3/4 (10) and not the game's .new temp file");

            // empty slots 3 and 4
            var order = SlotFileOps.MoveOrder(3, SlotFileOps.ListSlotFiles(mp, 3));
            Check(order[^1].Rel == "user3.dat" && order.Count == 5, "empty-slot disk: the primary user3.dat is moved last");
            var emptied = Path.Combine(replaced, "emptied-x", "files");
            foreach (var slot in new[] { 3, 4 }) SlotFileOps.MoveAway(SlotFileOps.MoveOrder(slot, SlotFileOps.ListSlotFiles(mp, slot)), emptied);
            var afterEmpty = Tree(mp);
            Check(SlotFileOps.ListSlotFiles(mp, 3).Count == 0 && SlotFileOps.ListSlotFiles(mp, 4).Count == 0, "empty-slot disk: slots 3 and 4 hold no slot files");
            Check(afterEmpty.ContainsKey("user1.dat") && afterEmpty.ContainsKey("Restore_Points1/restoreData1.dat") && afterEmpty.ContainsKey("shared.dat") && afterEmpty.ContainsKey("ssmp-settings.json") && afterEmpty.ContainsKey("user3.dat.new"),
                "empty-slot disk: slot 1, shared.dat, SSMP settings and the game's temp file stay where they are");
            var movedTree = Tree(emptied);
            Check(movedTree.Count == 10 && before.Where(kv => SaveSnapshotPolicy.SlotOfFile(kv.Key) is 3 or 4).All(kv => movedTree.TryGetValue(kv.Key, out var v) && v.SequenceEqual(kv.Value)), "empty-slot disk: all 10 files moved, bytes identical");
            var threw = false;
            try { SlotFileOps.MoveAway(new[] { ("user3.dat", Path.Combine(mp, "user1.dat")) }, emptied); } catch (IOException) { threw = true; }
            Check(threw && File.Exists(Path.Combine(mp, "user1.dat")), "empty-slot disk: a move onto an existing file is refused and the source stays");

            // a new game in slots 3 and 4 writes its own files (user3.dat differs, extra .bak2 and a restore point the snapshot does not have)
            Put(mp, "user3.dat", "NEW GAME 3");
            Put(mp, "user3.dat.bak2", "new bak");
            Put(mp, "Restore_Points3/restoreData9.dat", "new rp");
            Put(mp, "user4.dat", "NEW GAME 4");

            // restore (what save/restore-snapshot moveExtra=true does): snapshot files back over, everything else of the slots moved away
            var extra = Path.Combine(replaced, "extra-y", "files");
            foreach (var slot in new[] { 3, 4 }) {
                var snapFiles = Tree(snap).Keys.Where(k => SaveSnapshotPolicy.IsSlotFile(slot, k)).ToList();
                var current = SlotFileOps.ListSlotFiles(mp, slot);
                var extras = SlotFileOps.ExtraFiles(current.Select(c => c.Rel), snapFiles);
                SlotFileOps.MoveAway(SlotFileOps.MoveOrder(slot, current.Where(c => extras.Contains(c.Rel))), extra);
                foreach (var rel in snapFiles) { var t = Path.Combine(mp, rel); Directory.CreateDirectory(Path.GetDirectoryName(t)!); File.Copy(Path.Combine(snap, rel), t, true); }
            }

            Check(Same(Tree(mp), before), "restore disk: after empty, a new game and restore the folder is identical to before, byte for byte (every file, nothing extra)");
            var ex = Tree(extra);
            Check(ex.Count == 2 && ex.ContainsKey("user3.dat.bak2") && ex.ContainsKey("Restore_Points3/restoreData9.dat"), "restore disk: the new game's extra files were moved, not deleted (user3.dat / user4.dat of the new game were overwritten by the restore: their bytes are in the pre-restore backup the plugin takes first)");

            // a slot that was EMPTY when the snapshot was taken: a new game in it, restore with moveExtra moves all of it away
            Put(mp, "user2.dat", "NEW GAME 2");
            Put(mp, "Restore_Points2/restoreData1.dat", "new");
            var extra2 = Path.Combine(replaced, "extra-z", "files");
            var cur2 = SlotFileOps.ListSlotFiles(mp, 2);
            SlotFileOps.MoveAway(SlotFileOps.MoveOrder(2, cur2), extra2);
            Check(SlotFileOps.ListSlotFiles(mp, 2).Count == 0 && Tree(extra2).Count == 2, "restore disk: a slot recorded empty is emptied again (2 files moved)");
        } finally {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void DisplayPolicyTests() {
        foreach (var (text, want) in new[] { ("windowed", "windowed"), ("Window", "windowed"), ("borderless", "borderless"), ("FullScreenWindow", "borderless"), ("fullscreen", "fullscreen"), ("exclusive", "fullscreen") })
            Check(DisplayPolicy.CheckMode(text, out var m) == null && m == want, $"display: mode '{text}' = {want}");
        Check(DisplayPolicy.CheckMode("", out _) != null && DisplayPolicy.CheckMode("maximized", out _) != null && DisplayPolicy.CheckMode("release", out _) != null, "display: empty / unknown mode refused (release is not a mode)");
        Check(DisplayPolicy.IsRelease("Release") && DisplayPolicy.IsRelease("restore") && !DisplayPolicy.IsRelease("windowed"), "display: release aliases");
        Check(DisplayPolicy.UnityMode("windowed") == 3 && DisplayPolicy.UnityMode("borderless") == 1 && DisplayPolicy.UnityMode("fullscreen") == 0 && DisplayPolicy.UnityMode("x") == -1, "display: FullScreenMode values (Windowed 3, FullScreenWindow 1, Exclusive 0)");
        Check(DisplayPolicy.ModeName(3) == "windowed" && DisplayPolicy.ModeName(1) == "borderless" && DisplayPolicy.ModeName(0) == "fullscreen" && DisplayPolicy.ModeName(2) == "maximized", "display: mode names");
        Check(DisplayPolicy.CheckSize(null, null, out _, out _) == null && DisplayPolicy.CheckSize(1280, 720, out var w, out var h) == null && w == 1280 && h == 720, "display: size none or valid");
        Check(DisplayPolicy.CheckSize(1280, null, out _, out _) != null && DisplayPolicy.CheckSize(100, 720, out _, out _) != null && DisplayPolicy.CheckSize(1280, 99999, out _, out _) != null, "display: size needs both, within limits");
        Check(DisplayPolicy.Title("pc-a-2", "Hollow Knight Silksong") == "pc-a-2 - Hollow Knight Silksong", "display: title = instance - original");
        Check(DisplayPolicy.Title("pc-a-2", "pc-a-2 - Hollow Knight Silksong") == "pc-a-2 - Hollow Knight Silksong", "display: title is not prefixed twice");
        Check(DisplayPolicy.Title("", "Game") == "Game" && DisplayPolicy.Title("a\nb", null) == "ab" && DisplayPolicy.Title(new string('x', 200), "g").Length == DisplayPolicy.MaxTitleLength, "display: empty instance keeps the title, control characters dropped, length capped");
        Check(DisplayPolicy.NeedsReapply(3, 0) && DisplayPolicy.NeedsReapply(3, 1) && !DisplayPolicy.NeedsReapply(3, 3), "display: held windowed mode is re-applied when a video flips it to exclusive fullscreen, not when it matches (size is not compared)");
        var orig = new Dictionary<string, int?> { ["A"] = 1920, ["B"] = null, ["C"] = 5 };
        var cur = new Dictionary<string, int?> { ["A"] = 1280, ["B"] = 7, ["C"] = 5 };
        var ops = DisplayPolicy.RestoreOps(orig, cur);
        Check(ops.Count == 2 && ops.Contains(("A", false, 1920)) && ops.Contains(("B", true, 0)), "display: restore ops set a changed pref back, delete a pref that did not exist, leave unchanged ones");
        Check(DisplayPolicy.RestoreOps(orig, orig).Count == 0, "display: nothing to restore when nothing changed");
        Check(DisplayPolicy.PlayerPrefKeys.Distinct().Count() == DisplayPolicy.PlayerPrefKeys.Length && DisplayPolicy.PlayerPrefKeys.All(k => k.StartsWith("Screenmanager ")), "display: only Unity's Screenmanager prefs are ever touched (never the game's VidFullscreen)");
    }

    private static void SessionPure() {
        Check(ManualSession.Validate("pc-a", "pc-a-2", 3, 4, false) == null, "manual-session: default pair accepted");
        Check(ManualSession.Validate("pc-a", "pc-a", 3, 4, false) != null && ManualSession.Validate("pc-a", "pc-a-2", 3, 3, false) != null, "manual-session: same instance / same slot refused");
        Check(ManualSession.Validate("pc-a", "pc-a-2", 1, 4, false) is { } s1 && s1.Contains("allowSlot1") && ManualSession.Validate("pc-a", "pc-a-2", 3, 1, false) != null && ManualSession.Validate("pc-a", "pc-a-2", 1, 4, true) == null, "manual-session: slot 1 only with allowSlot1");
        Check(ManualSession.Validate("pc-a", "pc-a-2", 0, 4, true) != null && ManualSession.Validate("pc-a", "pc-a-2", 3, 5, true) != null, "manual-session: slot 0 and slot 5 refused");
        var failedState = new System.Text.Json.Nodes.JsonObject { ["startedUtc"] = "x", ["endedUtc"] = null, ["phase"] = "slots emptied" };
        ManualSession.MarkFailed(failedState, "host slot_not_empty");
        Check(failedState["endedUtc"] != null && (string?) failedState["phase"] == "failed" && (string?) failedState["failure"] == "host slot_not_empty", "manual-session: a failed run ends its record (the next start needs no force)");
        Check(SlotStatePolicy.CacheIsStale(false, 0) && !SlotStatePolicy.CacheIsStale(false, 3) && !SlotStatePolicy.CacheIsStale(true, 0) && !SlotStatePolicy.CacheIsStale(false, -1), "slot cache: a button showing a save while the folder holds no file of it is stale; unknown file count believes the cache");
        var up = ManualSession.UpVars("pc-a", "pc-a-2", 3, 4, "26960", "", "", false);
        Check(up["hostNewGame"] == "true" && up["joinNewGame"] == "true" && up["hostSkipCutscene"] == "true" && up["hostSlot"] == "3" && up["clientSlot"] == "4", "manual-session: up vars = new game on both sides, host opening skipped by default");
        Check(ManualSession.UpVars("a", "b", 3, 4, "1", "", "", true)["hostSkipCutscene"] == "false", "manual-session: hostOpening=play keeps the host's cutscene for the person");
        var off = ManualSession.CleanupCalls(true);
        Check(off.Any(c => c.Command == "hero/godmode" && (bool?) c.Args?["on"] == false) && off.Any(c => c.Command == "time" && (int?) c.Args?["scale"] == 1) && off.Any(c => c.Command == "input/clear")
              && off.Any(c => c.Command == "perf/fps-cap" && (int?) c.Args?["value"] == 0) && off.Any(c => c.Command == "ui/label" && (bool?) c.Args?["clear"] == true) && off.Any(c => c.Command == "ssmp/command"),
            "manual-session: cleanup turns off god mode, time scale, inputs, fps cap, overlay label and difficulty");
        Check(!ManualSession.CleanupCalls(false).Any(c => c.Command == "ssmp/command"), "manual-session: resetDifficulty=false skips the difficulty reset");
        JsonNode St(string scene, string gs = "PLAYING", bool input = true, bool trans = false) => JsonNode.Parse($"{{\"game\":{{\"scene\":\"{scene}\",\"gameState\":\"{gs}\",\"isInSceneTransition\":{trans.ToString().ToLowerInvariant()}}},\"hero\":{{\"acceptingInput\":{input.ToString().ToLowerInvariant()}}}}}")!;
        Check(ManualSession.BothReady(St("Tut_01"), St("Tut_01"), out _), "manual-session: both controllable in Tut_01 = ready");
        Check(!ManualSession.BothReady(St("Tut_01"), St("Tut_02"), out var why1) && why1.Contains("same room"), "manual-session: different rooms = not ready");
        Check(!ManualSession.BothReady(St("Tut_01"), St("Tut_01", input: false), out var why2) && why2.Contains("client") && !ManualSession.BothReady(St("Tut_01", "CUTSCENE"), St("Tut_01"), out _) && !ManualSession.BothReady(null, St("Tut_01"), out _), "manual-session: a hero that cannot act, a cutscene or a missing status = not ready");
        Check(ManualSession.RestoreCommand("before-manual1", 3, 4) == "harness flow save-restore --var name=before-manual1 --var slots=3,4 --var moveExtra=true", "manual-session: the printed restore command");
    }

    private sealed class ScriptedBackend : IHarnessBackend {
        public readonly List<(string inst, string cmd)> Calls = new();
        public Dictionary<string, string> GameState = new();
        public string? FailCommand;
        public string Description => "scripted";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray(GameState.Keys.Select(k => (JsonNode) new JsonObject { ["instance"] = k }).ToArray()));
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            lock (Calls) Calls.Add((instance, command));
            if (command == FailCommand) return Task.FromResult(new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "source_changed", ["message"] = "scripted failure" } });
            if (command == "status")
                return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = JsonNode.Parse($"{{\"game\":{{\"gameState\":\"{GameState[instance]}\",\"isInSceneTransition\":false}},\"ssmp\":{{\"connected\":false,\"hostingServer\":false}}}}") });
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = new JsonObject() });
        }
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => throw new NotSupportedException();
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task SessionRefusals() {
        var dir = Path.Combine(Path.GetTempPath(), "ssmp-manual-report-" + Guid.NewGuid().ToString("N")[..8]);
        var old = Environment.GetEnvironmentVariable("HARNESS_REPORT_DIR");
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", dir);
        try {
            async Task<(int code, List<(string inst, string cmd)> calls, string text)> Go(ScriptedBackend b, params (string k, string v)[] vars) {
                var d = vars.ToDictionary(x => x.k, x => x.v);
                var w = new StringWriter();
                var code = await new ManualSession(b, d, w).Start();
                return (code, b.Calls, w.ToString());
            }

            var idle = new ScriptedBackend { GameState = { ["pc-a"] = "MAIN_MENU", ["pc-a-2"] = "MAIN_MENU" } };
            var r1 = await Go(idle, ("hostSlot", "1"), ("clientSlot", "4"));
            Check(r1.code == 1 && r1.calls.Count == 0 && r1.text.Contains("allowSlot1"), "manual-session: slot 1 without allowSlot1 is refused before any call is made");
            var r2 = await Go(new ScriptedBackend { GameState = { ["pc-a"] = "MAIN_MENU" } });
            Check(r2.code == 1 && r2.text.Contains("pc-a-2 is not connected") && !r2.calls.Any(c => c.cmd.StartsWith("save/")), "manual-session: a missing instance is refused, no save command");
            var playing = new ScriptedBackend { GameState = { ["pc-a"] = "PLAYING", ["pc-a-2"] = "MAIN_MENU" } };
            var r3 = await Go(playing);
            Check(r3.code == 1 && r3.text.Contains("not every connected instance is idle") && !r3.calls.Any(c => c.cmd.StartsWith("save/") || c.cmd.StartsWith("display/")), "manual-session: a host that is playing is never touched (no snapshot, no empty-slot, no window change)");
            var r4 = await Go(idle, ("snapshot", "../x"));
            Check(r4.code == 1 && r4.calls.Count == 0, "manual-session: a bad snapshot name is refused before any call");

            // the snapshot step is the first thing that reaches the plugin, and a failed snapshot stops the session before emptying anything
            var failing = new ScriptedBackend { GameState = { ["pc-a"] = "MAIN_MENU", ["pc-a-2"] = "MAIN_MENU" }, FailCommand = "save/snapshot" };
            var r5 = await Go(failing, ("snapshot", "t1"));
            Check(r5.code == 1 && r5.calls.Any(c => c.cmd == "save/snapshot") && !r5.calls.Any(c => c.cmd == "save/empty-slot"), "manual-session: an unverified snapshot stops the session before the slots are emptied");
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", old);
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
