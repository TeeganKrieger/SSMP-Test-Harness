using System.Text.Json.Nodes;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>World-bound saves: the world file operations on a temp folder, the save guard's world folder, the expected export.</summary>
internal static class WorldsSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private static bool Throws(Action a) {
        try {
            a();
            return false;
        } catch (IOException) {
            return true;
        }
    }

    private static void Put(string path, string text) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private const string Save =
        "{\"meta\":{\"worldId\":\"aaaa1111\",\"name\":\"Start \\\"1\\\"\",\"saveCounter\":7,\"hosts\":{\"pc\":7},\"formatVersion\":1,\"act\":2}," +
        "\"world\":{},\"characters\":{\"c1\":{\"name\":\"Host\",\"save\":{\"name\":\"keep\",\"x\":1E-07,\"d\":\"2026-01-01T00:00:00Z\"}}}}";

    public static int Run() {
        _failures = 0;
        var dir = Path.Combine(Path.GetTempPath(), "harness-worlds-" + Guid.NewGuid().ToString("N"));
        try {
            Files(dir);
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        Guard();
        Export();
        FlowStart();
        Connect();
        return _failures;
    }

    private static void Files(string dir) {
        var mp = Path.Combine(dir, "saves", "ssmp");
        var snaps = Path.Combine(dir, "snapshots");
        var a = WorldFileOps.RootOf(mp, "pc-a");
        var b = WorldFileOps.RootOf(mp, "pc-a-3");
        var now = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
        Check(a.Replace('\\', '/').EndsWith("ssmp/instances/pc-a/worlds") && WorldFileOps.CheckRoot(a, mp) == null &&
              WorldFileOps.CheckRoot(WorldFileOps.RootOf(mp, "shared"), mp) == null, "worlds: instance and shared folders lie inside the multiplayer folder");
        Check(Throws(() => WorldFileOps.RootOf(mp, "../x")) && WorldFileOps.CheckRoot(Path.Combine(dir, "saves", "worlds"), mp) != null &&
              WorldFileOps.CheckName("..") != null && WorldFileOps.CheckName("deleted") != null, "worlds: folders outside are refused");

        Put(Path.Combine(a, "Start", "save.json"), Save);
        Put(Path.Combine(a, "Start", "backups", "20261224-090000-000.json"), Save);
        var listed = WorldFileOps.List(a).Single();
        Check(listed.WorldId == "aaaa1111" && listed.SaveCounter == 7 && listed.Characters.Single() == "Host" && !listed.Open, "worlds: list");

        var manifest = WorldFileOps.Snapshot(a, "Start", snaps, "s1", false, now);
        Check(((JObjectCount) manifest).Files == 2, "worlds: snapshot holds save.json and backups");
        Check(Throws(() => WorldFileOps.Snapshot(a, "Start", snaps, "s1", false, now)), "worlds: an existing snapshot name is refused");

        var copy = WorldFileOps.Copy(b, b, snaps, null, "s1", "pair-b", false, now);
        var text = File.ReadAllText(Path.Combine(b, "pair-b", "save.json"));
        var id = (string) copy["worldId"]!;
        var expected = Save.Replace("aaaa1111", id).Replace("\"name\":\"Start \\\"1\\\"\"", "\"name\":\"pair-b\"").Replace("{\"pc\":7}", "{}");
        Check(id != "aaaa1111" && text == expected, "worlds: a copy changes id, name and hosts only");
        Check(Throws(() => WorldFileOps.Copy(b, a, snaps, "Start", null, "pair-b", false, now)), "worlds: a taken name is refused");

        // restore: the same world in the folder and in another instance's folder (a guest's mirror), a cached save of it
        Put(Path.Combine(a, "Start", "save.json"), Save.Replace("\"saveCounter\":7", "\"saveCounter\":9"));
        Put(Path.Combine(b, "mirror", "save.json"), Save);
        var cache = Path.Combine(mp, "instances", "pc-a-3", "worlds-cache", "characters", "aaaa1111-c1.json");
        Put(cache, "{}");
        var r = WorldFileOps.Restore(a, mp, snaps, "s1", null, now.AddSeconds(1));
        Check(File.ReadAllText(Path.Combine(a, "Start", "save.json")) == Save && WorldFileOps.List(b).All(w => w.Folder != "mirror") && !File.Exists(cache) &&
              r["movedToDeleted"]!.Count() == 2 && Directory.GetDirectories(Path.Combine(a, "deleted")).Length == 1,
            "worlds: restore brings the bytes back, moves other copies and cached saves away");

        // a world that a game has open
        using (new FileStream(Path.Combine(a, "Start", WorldFileOps.LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
            Check(WorldFileOps.List(a).Single().Open, "worlds: an open world is seen");
            Check(Throws(() => WorldFileOps.Restore(a, mp, snaps, "s1", null, now.AddSeconds(2))) && Throws(() => WorldFileOps.Delete(a, "Start", now)) &&
                  Throws(() => WorldFileOps.Snapshot(a, "Start", snaps, "s2", false, now)) && Throws(() => WorldFileOps.Copy(a, b, snaps, "pair-b", null, "Start", true, now)),
                "worlds: an open world is not restored over, deleted, copied over or snapshotted");
        }

        File.AppendAllText(Path.Combine(snaps, "worlds", "s1", "files", "save.json"), " ");
        Check(Throws(() => WorldFileOps.Restore(a, mp, snaps, "s1", null, now)), "worlds: a changed snapshot is refused");

        var aside = WorldFileOps.CopyAside(mp, Path.Combine(dir, "aside"));
        Check((int) aside["files"]! > 0 && File.Exists(Path.Combine(dir, "aside", "instances", "pc-a", "worlds", "Start", "save.json")), "worlds: multiplayer folder copied aside");
    }

    private static void Guard() {
        const string mp = "C:/s/ssmp";
        Check(SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp + "/worlds-cache", mp, true) &&
              SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp + "\\instances\\pc-a\\worlds-cache", mp, true), "saveguard: world session folders allowed");
        Check(!SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, "C:/s/worlds-cache", mp, true) &&
              !SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp + "/../worlds-cache", mp, true) &&
              !SaveGuardPolicy.IsStableMultiplayer("multiplayer", true, mp + "/other", mp, true), "saveguard: other folders still refused");
    }

    private static JsonObject Folder(params (string Name, string Sha)[] files) => new() {
        ["files"] = new JsonArray(files.Select(f => (JsonNode) new JsonObject { ["name"] = f.Name, ["sha256"] = f.Sha }).ToArray())
    };

    private static void Export() {
        const string copy = "user2.dat.before-export-20261224-100000-000";
        var before = Folder(("user2.dat", "old"));
        var after = Folder(("user2.dat", "new"), (copy, "old"));
        SaveExpect.Verdict J(int slot, JsonNode b, JsonNode n) => SaveExpect.Judge(slot, SaveAlert.Relevant(SaveIntegrity.Compare(b, n)), b, n);
        Check(J(2, before, after) == SaveExpect.Verdict.Expected, "export: slot with a save, old content kept beside: expected");
        Check(J(2, Folder(), Folder(("user2.dat", "new"))) == SaveExpect.Verdict.Expected, "export: empty slot written: expected");
        Check(J(2, before, Folder(("user2.dat", "old"), (copy, "old"))) == SaveExpect.Verdict.Pending, "export: only the copy so far: wait");
        Check(J(3, before, after) == SaveExpect.Verdict.Unexpected, "export: another slot: alert");
        Check(J(2, before, Folder(("user2.dat", "new"))) == SaveExpect.Verdict.Unexpected, "export: overwritten without the copy: alert");
        Check(J(2, before, Folder(("user2.dat", "new"), (copy, "something"))) == SaveExpect.Verdict.Unexpected, "export: the copy is not the old save: alert");
        Check(J(2, before, Folder(("user2.dat", "new"), (copy, "old"), ("user1.dat", "x"))) == SaveExpect.Verdict.Unexpected, "export: another file too: alert");
    }

    private static void FlowStart() {
        bool Refused(string args) {
            try {
                FlowGuard.CheckOptions(new Args(args.Split(' ')));
                return false;
            } catch (UsageException) {
                return true;
            }
        }

        Check(Refused("world-convert --expand") && Refused("host --dry-run") && Refused("host --varr x=1") && !Refused("host --instance pc-a --var slot=2 --verbose"),
            "flow start: an unknown option stops it");

        string[] all = ["pc-a", "pc-a-2", "pc-a-3", "pc-a-4"], busy = ["pc-a", "pc-a-2"];
        var none = new Dictionary<string, string>();
        var pair = new Dictionary<string, string> { ["hostInstance"] = "pc-a", ["clientInstance"] = "pc-a-2", ["port"] = "26960" };
        var other = new Dictionary<string, string> { ["hostInstance"] = "pc-a-3", ["clientInstance"] = "pc-a-4" };
        Check(FlowGuard.Refusal(false, false, busy, all, none, none) != null && FlowGuard.Refusal(false, true, busy, all, none, none) == null &&
              FlowGuard.Refusal(false, false, [], all, none, none) == null, "flow start: without --instance refused while a game is in a session");
        Check(FlowGuard.Refusal(true, false, busy, all, pair, none) != null && FlowGuard.Refusal(true, false, busy, all, pair, other) == null &&
              FlowGuard.Refusal(true, false, busy, all, pair, new Dictionary<string, string> { ["hostInstance"] = "pc-a-3" }) != null &&
              FlowGuard.Refusal(true, false, busy, all, pair, pair) == null && FlowGuard.Refusal(true, false, busy, all, none, none) != null,
            "flow start: a multi-instance flow needs its games named while a game is in a session");
    }

    private static void Connect() {
        static Newtonsoft.Json.Linq.JObject D(string json) => Newtonsoft.Json.Linq.JObject.Parse(json);

        var taken = new ConnectFailure();
        Check(!taken.Add("connect_rejected", D("{\"reason\":\"username_taken\",\"side\":\"client\"}")) &&
              taken.Add("connect_failed", D("{\"reason\":\"UsernameTaken\"}")) &&
              taken.Describe("ssmp/connect", "1.0+a", null).Message == "ssmp/connect failed: UsernameTaken (username already taken); client 1.0+a, server not reported",
            "connect: username taken");

        var version = new ConnectFailure();
        version.Add("login_version_mismatch", D("{\"side\":\"client\",\"serverVersion\":\"2.0\",\"clientVersion\":\"1.0\"}"));
        version.Add("connect_failed", D("{\"reason\":\"InvalidVersion\"}"));
        var (text, details) = version.Describe("ssmp/connect", "1.0+a", "Version mismatch");
        Check(text.Contains("client 1.0, server 2.0") && text.Contains("SSMP says: Version mismatch") && (string?) details["serverVersion"] == "2.0",
            "connect: version mismatch with both versions");

        var server = new ConnectFailure();
        Check(!server.Add("connect_rejected", D("{\"reason\":\"username_taken\",\"side\":\"server\"}")) &&
              !server.Add("login_version_mismatch", D("{\"side\":\"server\"}")) && !server.Add("save_swap_required", D("{\"ok\":true}")) && server.Reason == null,
            "connect: a host refusing somebody else is no failure of its own");

        var timeout = new ConnectFailure();
        timeout.Add("connect_unanswered", null);
        timeout.Add("connect_failed", D("{\"reason\":\"TimedOut\"}"));
        var folder = new ConnectFailure();
        Check(timeout.Describe("ssmp/connect", null, null).Message.Contains("never answered") &&
              folder.Add("save_swap_required", D("{\"ok\":false,\"reason\":\"not_at_main_menu\"}")) && folder.Reason == "save_folder_not_at_main_menu",
            "connect: timeout and a refusal before connecting");
    }

    private readonly record struct JObjectCount(int Files) {
        public static explicit operator JObjectCount(Newtonsoft.Json.Linq.JObject manifest) => new(((Newtonsoft.Json.Linq.JObject) manifest["files"]!).Count);
    }
}
