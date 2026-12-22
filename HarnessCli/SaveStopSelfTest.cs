using System.Text.Json.Nodes;
using HarnessCli.Daemon;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>Save alert (trip, refuse, ack, ignore list) and default-save backups.</summary>
internal static class SaveStopSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        var root = Path.Combine(Path.GetTempPath(), "harness-savestop-" + Guid.NewGuid().ToString("N")[..8]);
        var before = Environment.GetEnvironmentVariable("HARNESS_REPORT_DIR");
        try {
            Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", Path.Combine(root, "reports"));
            Policy();
            Alert().GetAwaiter().GetResult();
            Backup(root);
        } catch (Exception e) {
            Check(false, "save stop: " + e);
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", before);
            try {
                Directory.Delete(root, true);
            } catch {
                // temp
            }
        }

        return _failures;
    }

    private static void Policy() {
        foreach (var f in new[] {
                     "user1.dat", "user2.dat.bak", "user2.dat.bak3", "user2_1.1.33404.dat", "randomizer_user1_1.0.30000.dat",
                     "Restore_Points1/restoreData2.dat", "Randomizer_Restore_Points3/NODELrestoreData1.dat"
                 }) {
            Check(SaveFilePolicy.IsSaveFile(f), $"save stop: {f} is a save file");
        }

        foreach (var f in new[] {
                     "shared.dat", "shared.dat.bak", "steam_autocloud.vdf", "modsettings.json", "Restore_Points1/modsettings_x.json",
                     "Modded/user1/SaveData/x.json.dat"
                 }) {
            Check(!SaveFilePolicy.IsSaveFile(f), $"save stop: {f} is ignored");
        }

        Check(new[] { "status", "saves/hash", "menu/main", "game/quit", "ssmp/disconnect" }.All(SaveFilePolicy.IsHarmless),
            "save stop: reads and the ways out are harmless");
        Check(new[] { "save/load", "ssmp/host", "ssmp/connect", "ssmp/command", "scene/load", "ui/click", "input", "companion/start", "new/command" }
            .All(c => !SaveFilePolicy.IsHarmless(c)), "save stop: session-starting, save-touching and unknown commands are not");
    }

    private sealed class FakeGames : Client.IHarnessBackend {
        public string Sha = "aa";
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray(
            new JsonObject { ["instance"] = "a", ["hello"] = new JsonObject { ["machine"] = "PC" } }));
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) => Task.FromResult(Hash());
        public JsonObject Hash() => new() {
            ["ok"] = true,
            ["result"] = new JsonObject {
                ["files"] = new JsonArray(
                    new JsonObject { ["name"] = "user2.dat", ["size"] = 1, ["sha256"] = Sha, ["mtime"] = "t" },
                    new JsonObject { ["name"] = "shared.dat", ["size"] = 1, ["sha256"] = Sha, ["mtime"] = "t" })
            }
        };
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task Alert() {
        var games = new FakeGames();
        var output = new StringWriter();
        Task CheckNow() => SaveWatch.CheckAll(games, output, "test");
        await CheckNow();
        Check(!SaveAlert.Active && File.Exists(SaveIntegrity.BaselineFile("PC", "default")), "save stop: first check makes the baseline, no alert");
        games.Sha = "bb";
        await CheckNow();
        Check(SaveAlert.Active && SaveAlert.Message().Contains("user2.dat") && !SaveAlert.Message().Contains("shared.dat") && SaveAlert.Message().Contains("saves ack"),
            "save stop: a changed slot trips; message names the file and `saves ack`");
        await CheckNow();
        var log = Path.Combine(Program.ReportDir(), "save-integrity-alerts.log");
        Check(File.ReadAllLines(log).Length == 1, "save stop: one alert per change");

        // After a daemon restart the games are back before the launcher checked in: its names must stay as they are
        var fresh = new Hub("t");
        string Slot(string requested, int slot) {
            var pid = Guid.NewGuid().ToString("N");
            var id = (string?) fresh.Hello(new JsonObject { ["instance"] = requested, ["processId"] = pid, ["machine"] = "PC" })["session"];
            fresh.PostEvents(id, new JsonObject { ["events"] = new JsonArray(new JsonObject {
                ["seq"] = 1L, ["kind"] = "ssmp-test", ["name"] = "ssmp_instance", ["data"] = new JsonObject { ["slot"] = slot }
            }) });
            return fresh.Instances().Select(i => (string?) i!["name"] ?? (string?) i["instance"]).Aggregate("", (x, y) => x + y + ";");
        }

        Slot("zz-a", 0);
        Slot("zz-a-2", 1);
        Slot("zz-a-3", 2);
        var names = Slot("zz-a-4", 3);
        Check(names == "zz-a;zz-a-2;zz-a-3;zz-a-4;", $"instance names: numbered names get no second suffix after a daemon restart ({names})");
        names = Slot("zz-b", 1);
        Check(names.Contains("zz-b-2;"), $"instance names: a plain name still gets its slot number ({names})");

        var hub = new Hub("t");
        SaveWatch.Attach(hub);
        var refused = await hub.Guard!("a", "save/load");
        Check((string?) refused?["error"]?["code"] == SaveAlert.Code, "save stop: save-touching command refused");
        Check(await hub.Guard!("a", "status") == null && await hub.Guard!("a", "menu/main") == null, "save stop: reads and to-main-menu commands allowed");

        var exit = await Program.Main(["flow", "host"]);
        Check(exit == SaveAlert.ExitCode, "save stop: a flow refuses with its own exit code");
        Check(await SaveAlert.Ack(games, "restored by hand", output) == 0 && !SaveAlert.Active, "save stop: ack clears the alert");
        Check(File.ReadAllText(Path.Combine(Program.ReportDir(), "save-acks.log")).Contains("restored by hand"), "save stop: ack is recorded");
        await CheckNow();
        Check(!SaveAlert.Active && await hub.Guard!("a", "save/load") == null, "save stop: acknowledged files are the new baseline");
    }

    private static Dictionary<string, (string, DateTime)> Tree(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));

    private static void Backup(string root) {
        var saves = Path.Combine(root, "saves");
        var mp = Path.Combine(saves, "ssmp");
        var backups = Path.Combine(root, "backups");
        Directory.CreateDirectory(Path.Combine(saves, "Restore_Points1"));
        Directory.CreateDirectory(mp);
        File.WriteAllText(Path.Combine(saves, "user1.dat"), "v0");
        File.WriteAllText(Path.Combine(saves, "shared.dat"), "s");
        File.WriteAllText(Path.Combine(saves, "Restore_Points1", "restoreData1.dat"), "r");
        File.WriteAllText(Path.Combine(mp, "user1.dat"), "multiplayer");
        var original = Tree(saves);
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var first = SaveBackup.Run(saves, mp, backups, at);
        Check(first is { Created: true, Files: 2 } && SaveBackup.Verify(first.Path) &&
              !File.Exists(Path.Combine(first.Path, "shared.dat")) && !Directory.Exists(Path.Combine(first.Path, "ssmp")),
            "save backup: slot files and restore points, verified; no shared.dat, no multiplayer folder");
        var again = SaveBackup.Run(saves, mp, backups, at.AddMinutes(1));
        Check(!again.Created && again.Path == first.Path, "save backup: same content makes no new backup");
        var after = Tree(saves);
        Check(after.Count == original.Count && original.All(kv => after[kv.Key] == kv.Value), "save backup: nothing written in the save folder");

        for (var i = 1; i <= 12; i++) {
            File.WriteAllText(Path.Combine(saves, "user1.dat"), "v" + i);
            SaveBackup.Run(saves, mp, backups, at.AddHours(i));
        }

        var kept = SaveBackup.List(backups);
        Check(kept.Count == SaveBackup.Keep && File.ReadAllText(Path.Combine(kept[0], "user1.dat")) == "v12" &&
              File.ReadAllText(Path.Combine(kept[^1], "user1.dat")) == "v3", "save backup: the newest 10 are kept");

        File.WriteAllText(Path.Combine(kept[0], "user1.dat"), "damaged");
        Check(SaveBackup.Run(saves, mp, backups, at.AddDays(1)).Created, "save backup: a damaged newest backup is not trusted");

        var count = Tree(saves).Count;
        var inside = false;
        try {
            SaveBackup.Run(saves, mp, Path.Combine(saves, "backups"), at);
        } catch (IOException) {
            inside = true;
        }

        Check(inside && Tree(saves).Count == count && !Directory.Exists(Path.Combine(saves, "backups")), "save backup: a target inside the save folder is refused");
    }
}
