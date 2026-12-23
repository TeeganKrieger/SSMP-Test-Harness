using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// Builtin flows manual-session and manual-session-end: a play session where a PERSON plays the host and an AI companion plays the client, both on fresh saves.
///
///   manual-session: refuse bad input (same instance / slot, slot 1 without allowSlot1) -> both instances idle at the main menu -> verified snapshot of every slot (save/snapshot)
///   -> save/empty-slot for the two slots (itself snapshots first, then MOVES the files away) -> display/window windowed on both -> two-player-up (host newGame, client joinNewGame; the
///   host's opening cutscene is skipped unless hostOpening=play) -> wait until both heroes are controllable in the same room -> everything test-specific off (god mode, time scale,
///   injected inputs, fps cap, difficulty, overlay label) -> print what is ready and write manual-session.json in the report folder (for the companion / watch to read).
///   manual-session-end: the client leaves (to-main-menu) and its window is released; the host is left alone unless leaveHost=true; slots are restored with restore=true (or the exact
///   commands are printed).
///
/// How a new game starts (read from the game and SSMP): the host's empty slot is NOT supported by the old host flow (PickSlotWhenShown only continues a slot that holds a save), ssmp/host newGame=true
/// does what SSMP's own join with an empty slot does (profileID = slot, UIManager.StartNewGame); a joining player with fullSync starts a new game in an empty own slot (join flow joinNewGame=true,
/// /joinslot N). Both then run the Opening_Sequence cutscene (get-controllable skips it with cutscene/skip) and wake in Tut_01 with the bind prompt.
/// </summary>
public sealed class ManualSession {
    private readonly IHarnessBackend _b;
    private readonly IReadOnlyDictionary<string, string> _v;
    private readonly TextWriter _o;

    public ManualSession(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
        _b = backend;
        _v = vars;
        _o = output;
    }

    public static string StatePath() => Path.Combine(Program.ReportDir(), "manual-session.json");

    // Pure parts (selftested) ------------------------------------------------------------------------------------------------------

    /// <summary>Null = fine. Host and client must differ, slots 1..8 (5..8 hidden test slots) and different, slot 1 only with allowSlot1.</summary>
    public static string? Validate(string host, string client, int hostSlot, int clientSlot, bool allowSlot1) {
        if (host.Length == 0 || client.Length == 0) return "host and client instance names are required";
        if (string.Equals(host, client, StringComparison.OrdinalIgnoreCase)) return "host and client must be two different instances";
        if (hostSlot == clientSlot) return $"host and client cannot use the same slot ({hostSlot}): one multiplayer folder is shared";
        return SaveSnapshotPolicy.CheckEmptySlots(new[] { hostSlot, clientSlot }, allowSlot1, out _, true);
    }

    /// <summary>Vars of the two-player-up flow for a manual session (new games on both sides, the host's opening skipped unless playOpening).</summary>
    public static Dictionary<string, string> UpVars(string host, string client, int hostSlot, int clientSlot, string port, string hostUser, string clientUser, bool playOpening) =>
        new(StringComparer.Ordinal) {
            ["hostInstance"] = host, ["clientInstance"] = client, ["hostSlot"] = hostSlot.ToString(), ["clientSlot"] = clientSlot.ToString(),
            ["hostUsername"] = hostUser, ["clientUsername"] = clientUser, ["port"] = port, ["importAnswer"] = "skip",
            ["hostNewGame"] = "true", ["joinNewGame"] = "true", ["hostSkipCutscene"] = playOpening ? "false" : "true", ["hostBind"] = "player"
        };

    /// <summary>The calls that switch every test-specific thing off, in order (all best effort; an old plugin without a command is tolerated).</summary>
    public static List<(string Command, JsonObject? Args)> CleanupCalls(bool resetDifficulty, bool hasSsmp = true) {
        var l = new List<(string, JsonObject?)> {
            ("hero/godmode", new JsonObject { ["on"] = false }),
            ("time", new JsonObject { ["scale"] = 1 }),
            ("input/clear", null),
            ("perf/fps-cap", new JsonObject { ["value"] = 0 }),
        };
        if (resetDifficulty && hasSsmp) l.Add(("ssmp/command", new JsonObject { ["text"] = "/difficulty reset" }));
        l.Add(("ui/label", new JsonObject { ["clear"] = true }));
        return l;
    }

    /// <summary>Both heroes controllable (PLAYING, no transition, accepts input) and in the same scene; <paramref name="why"/> says what is missing.</summary>
    public static bool BothReady(JsonNode? hostStatus, JsonNode? clientStatus, out string why) {
        var parts = new List<string>();
        string? hs = null, cs = null;
        foreach (var (name, st, scene) in new[] { ("host", hostStatus, 0), ("client", clientStatus, 1) }) {
            var g = st?["game"];
            var sc = (string?) g?["scene"];
            if (scene == 0) hs = sc; else cs = sc;
            if (st == null) { parts.Add($"{name}: no status"); continue; }
            if ((string?) g?["gameState"] != "PLAYING") parts.Add($"{name}: game state {(string?) g?["gameState"]}");
            else if ((bool?) g?["isInSceneTransition"] == true) parts.Add($"{name}: in a scene transition");
            // the host is a person: standing (lying) in the opening lock counts as set up, Bind is theirs
            else if (scene == 0 && HostInOpening(st)) continue;
            else if ((bool?) st["hero"]?["acceptingInput"] != true) parts.Add($"{name}: hero not controllable yet (scene {sc})");
        }

        if (parts.Count == 0 && (hs == null || hs != cs)) parts.Add($"not in the same room: host {hs ?? "?"}, client {cs ?? "?"}");
        why = string.Join("; ", parts);
        return parts.Count == 0;
    }

    public static bool HostInOpening(JsonNode? st) =>
        OpeningLock.Holds((string?) st?["game"]?["scene"], (bool?) st?["hero"]?["controlRelinquished"] == true, (bool?) st?["hero"]?["acceptingInput"] == true, (bool?) st?["hero"]?["atBench"] == true);

    /// <summary>The commands that put the slots back, for the printed instructions.</summary>
    public static string RestoreCommand(string snapshot, int hostSlot, int clientSlot) =>
        $"harness flow save-restore --var name={snapshot} --var slots={hostSlot},{clientSlot} --var moveExtra=true";

    // Start ------------------------------------------------------------------------------------------------------------------------------

    private string V(string name, string def = "") => Hx.Var(_v, name, def);

    private JsonObject? _runState;

    /// <summary>A failed start ends the record: the next start needs no force (the slots are still safe in the snapshot).</summary>
    public static void MarkFailed(JsonObject state, string message) {
        state["endedUtc"] = DateTime.UtcNow.ToString("o");
        state["phase"] = "failed";
        state["failure"] = message;
    }

    private int Fail(string message, string? recovery = null) {
        if (_runState != null) { MarkFailed(_runState, message); SaveState(_runState); _runState = null; }
        var res = FlowContext.Result;
        res.Evidence = message;
        res.Issues.Add(message);
        _o.WriteLine("FAILED: " + message);
        if (recovery != null) _o.WriteLine(recovery);
        return 1;
    }

    public async Task<int> Start() {
        var host = V("host", "pc-a");
        var client = V("client", "pc-a-2");
        var hostSlot = Hx.IntVar(_v, "hostSlot", 3);
        var clientSlot = Hx.IntVar(_v, "clientSlot", 4);
        var allowSlot1 = Hx.BoolVar(_v, "allowSlot1", false);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var snapshot = V("snapshot", "before-manual-" + stamp);
        var width = Hx.IntVar(_v, "width", DisplayPolicy.DefaultWidth);
        var height = Hx.IntVar(_v, "height", DisplayPolicy.DefaultHeight);
        var windowed = Hx.BoolVar(_v, "windowed", true);
        var playOpening = V("hostOpening", "skip").Equals("play", StringComparison.OrdinalIgnoreCase);

        if (Validate(host, client, hostSlot, clientSlot, allowSlot1) is { } bad) return Fail(bad);
        if (SaveSnapshotPolicy.CheckName(snapshot) is { } nameErr) return Fail("snapshot name: " + nameErr);
        if (windowed && DisplayPolicy.CheckSize(width, height, out _, out _) is { } sizeErr) return Fail(sizeErr);
        if (File.Exists(StatePath()) && !Hx.BoolVar(_v, "force", false)) {
            var old = Safe(() => JsonNode.Parse(File.ReadAllText(StatePath())));
            if (old != null && old["endedUtc"] == null)
                return Fail($"a manual session is still recorded as running ({StatePath()}, started {(string?) old["startedUtc"]}). End it with `harness flow manual-session-end`, or pass --var force=true.");
        }

        var connected = await Hx.Connected(_b);
        foreach (var i in new[] { host, client }) if (!connected.Contains(i)) return Fail($"instance {i} is not connected to the harness daemon (connected: {string.Join(", ", connected)})");

        // 0. both idle at the main menu
        var blockers = await SaveSnapshots.IdleBlockers(_b);
        if (blockers.Count > 0 && Hx.BoolVar(_v, "toMainMenu", false)) {
            foreach (var i in new[] { client, host }) {
                var r = await Program.RunFlowAny(_b, "to-main-menu", new Dictionary<string, string>(), new JsonObject { ["game"] = i }, TextWriter.Null, 240000);
                if (r != "passed") return Fail($"to-main-menu on {i}: {r}");
            }

            blockers = await SaveSnapshots.IdleBlockers(_b);
        }

        if (blockers.Count > 0)
            return Fail("not every connected instance is idle at the main menu, so the slots cannot be touched: " + string.Join("; ", blockers) + ". Bring them to the main menu (harness flow to-main-menu --instance NAME) or pass --var toMainMenu=true.");

        // 1. verified snapshot of every slot (the first thing that touches the save folder, and it only reads)
        _o.WriteLine($"[1/6] snapshot '{snapshot}' of every multiplayer slot ...");
        if (await SaveSnapshots.OpenForHiddenSlots(_b, host, new[] { hostSlot, clientSlot }, _o) is { } openErr) return Fail(openErr);
        var snap = await Hx.Call(_b, host, "save/snapshot", new JsonObject { ["name"] = snapshot, ["replace"] = false }, 120000);
        var snapNothing = !Hx.Ok(snap) && (string?) snap["error"]?["code"] == "nothing_to_snapshot";
        if (!Hx.Ok(snap) && !snapNothing) return Fail($"save/snapshot '{snapshot}': {Hx.Err(snap)} (nothing was changed)");
        if (!snapNothing) {
            var res = Hx.R(snap);
            var badFiles = new List<string>();
            foreach (var slot in (res?["slots"] as JsonObject) ?? new JsonObject())
                foreach (var f in (slot.Value as JsonArray)?.OfType<JsonObject>() ?? [])
                    if ((string?) f["sha256"] != (string?) f["sha256Copy"] || (bool?) f["sourceUnchanged"] != true) badFiles.Add((string?) f["path"] ?? "?");
            if (badFiles.Count > 0) return Fail($"snapshot '{snapshot}' did not verify (sha256 of the copy differs): {string.Join(", ", badFiles)}; nothing was changed");
            _o.WriteLine($"      {res?["files"]} file(s), {res?["bytes"]} bytes, all sha256 verified, in {res?["dir"]}; empty slots: {res?["emptySlots"]?.ToJsonString()}");
        } else {
            _o.WriteLine("      every slot is empty, nothing to snapshot");
        }

        var recovery = $"Recovery (slots are never deleted): to put the slots back as they were:\n  {RestoreCommand(snapshot, hostSlot, clientSlot)}   (all instances at the main menu)";
        var state = new JsonObject {
            ["startedUtc"] = DateTime.UtcNow.ToString("o"), ["endedUtc"] = null, ["host"] = host, ["client"] = client, ["hostSlot"] = hostSlot, ["clientSlot"] = clientSlot,
            ["snapshot"] = snapshot, ["snapshotHadFiles"] = !snapNothing, ["windowed"] = windowed, ["hostOpening"] = playOpening ? "play" : "skip", ["phase"] = "snapshot taken"
        };
        SaveState(state);
        _runState = state;

        // 2. empty the two slots (the plugin snapshots again first, then moves)
        _o.WriteLine($"[2/6] empty slots {hostSlot} ({host}) and {clientSlot} ({client}) ...");
        var empty = await Hx.Call(_b, host, "save/empty-slot", new JsonObject { ["slots"] = new JsonArray(hostSlot, clientSlot), ["allowSlot1"] = allowSlot1 }, 120000);
        if (!Hx.Ok(empty)) return Fail($"save/empty-slot: {Hx.Err(empty)}", recovery);
        var er = Hx.R(empty);
        _o.WriteLine($"      emptied {er?["emptiedSlots"]?.ToJsonString()}, already empty {er?["alreadyEmpty"]?.ToJsonString()}; snapshot {er?["snapshot"] ?? "(none)"}, files moved to {er?["movedTo"] ?? "(nothing to move)"}");
        state["emptied"] = er?.DeepClone();
        state["phase"] = "slots emptied";
        SaveState(state);

        // 3. windows
        var windows = new JsonObject();
        if (windowed) {
            _o.WriteLine($"[3/6] windowed {width}x{height} with a title bar on both ...");
            foreach (var i in new[] { host, client }) {
                var w = await Hx.Call(_b, i, "display/window", new JsonObject { ["mode"] = "windowed", ["width"] = width, ["height"] = height, ["title"] = true }, 20000);
                if (!Hx.Ok(w)) return Fail($"display/window on {i}: {Hx.Err(w)} (is the plugin deployed with display/window?)", recovery);
                windows[i] = Hx.R(w)?.DeepClone();
            }
        } else {
            _o.WriteLine("[3/6] windows left as they are (windowed=false)");
        }

        // 4. up
        _o.WriteLine($"[4/6] host {host} slot {hostSlot} (new game{(playOpening ? ", opening cutscene played by hand" : ", opening skipped")}), join {client} slot {clientSlot} (new game) ...");
        state["phase"] = "starting the session";
        SaveState(state);
        var upVars = UpVars(host, client, hostSlot, clientSlot, V("port", "26960"), V("hostUsername"), V("clientUsername"), playOpening);
        if (playOpening) upVars["hostCutsceneTimeoutMs"] = V("hostOpeningTimeoutMs", "1800000");
        var up = await Program.RunFlowAny(_b, "two-player-up", upVars, new JsonObject(), _o, playOpening ? 2400000 : 900000);
        if (up != "passed") return Fail($"two-player-up: {up}: {FlowContext.Result.Evidence}", recovery + "\nThe games may be half way in; look at both windows, or bring both to the main menu with `harness flow to-main-menu`.");

        // 5. both controllable in the same room
        _o.WriteLine("[5/6] waiting until both are in the same room, the companion controllable (the host may stay in the opening: Bind is yours) ...");
        var deadline = DateTime.UtcNow.AddMilliseconds(Hx.IntVar(_v, "readyTimeoutMs", 120000));
        string why;
        JsonNode? hs = null, cs = null;
        while (true) {
            hs = Hx.R(await Hx.Call(_b, host, "status", null, 15000));
            cs = Hx.R(await Hx.Call(_b, client, "status", null, 15000));
            if (BothReady(hs, cs, out why)) break;
            if (DateTime.UtcNow > deadline) return Fail("not ready in time: " + why, recovery);
            await Task.Delay(1000, FlowContext.Ct);
        }

        // 6. test-specific things off
        _o.WriteLine("[6/6] switching test-specific things off ...");
        await OverlayLabel.Flush(3000); // label updates of the flows above are fire-and-forget: let them land before the label is cleared
        var off = new JsonObject();
        foreach (var i in new[] { host, client }) {
            var results = new JsonObject();
            var ssmp = (bool?) (i == host ? hs : cs)?["ssmp"]?["present"] != false;
            foreach (var (cmd, args) in CleanupCalls(Hx.BoolVar(_v, "resetDifficulty", true), ssmp)) {
                var r = await Hx.Call(_b, i, cmd, args, 15000);
                results[cmd] = Hx.Ok(r) ? "ok" : ((string?) r["error"]?["code"] is "unknown_command" ? "not in this plugin" : Hx.Err(r));
            }

            off[i] = results;
        }

        var leftovers = new List<string>();
        foreach (var i in new[] { host, client }) {
            var st = Hx.R(await Hx.Call(_b, i, "status", null, 15000));
            if ((bool?) st?["harness"]?["god"] == true) leftovers.Add($"{i}: god mode still on");
            var cap = Hx.Num(st?["harness"]?["perf"]?["fpsCap"]);
            if (cap is > 0) leftovers.Add($"{i}: fps cap {cap} still on");
            var t = Hx.R(await Hx.Call(_b, i, "time", null, 10000));
            if (Hx.Num(t?["debugTimeScale"]) is { } ts && Math.Abs(ts - 1) > 0.001) leftovers.Add($"{i}: time scale {ts}");
            if (windowed) {
                var d = Hx.R(await Hx.Call(_b, i, "display/state", null, 10000));
                windows[i] = d?.DeepClone();
                if ((string?) d?["mode"] != "windowed") leftovers.Add($"{i}: window is {(string?) d?["mode"]}, not windowed");
                if ((bool?) d?["hasTitleBar"] == false) leftovers.Add($"{i}: window has no title bar");
            }
        }

        hs = Hx.R(await Hx.Call(_b, host, "status", null, 15000));
        cs = Hx.R(await Hx.Call(_b, client, "status", null, 15000));
        var users = new JsonObject();
        foreach (var i in new[] { host, client }) users[i] = (string?) Hx.R(await Hx.Call(_b, i, "ssmp/status", null, 15000))?["username"];

        _runState = null;
        state["phase"] = "ready";
        state["readyUtc"] = DateTime.UtcNow.ToString("o");
        state["usernames"] = users;
        state["scene"] = (string?) hs?["game"]?["scene"];
        state["windows"] = windows;
        state["testSpecificOff"] = off;
        state["leftovers"] = new JsonArray(leftovers.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        state["restoreCommand"] = RestoreCommand(snapshot, hostSlot, clientSlot);
        state["endCommand"] = "harness flow manual-session-end";
        SaveState(state);

        _o.WriteLine();
        _o.WriteLine("=== manual session READY ===");
        _o.WriteLine($"  room:     {(string?) hs?["game"]?["scene"]} ({(HostInOpening(hs) ? "you are in the opening: press Bind (Cast) to get up; the companion is controllable" : "both heroes controllable")})");
        _o.WriteLine($"  host:     {host}  slot {hostSlot}  player '{(string?) users[host]}'  hp {hs?["hero"]?["health"]}  (the person plays this one)");
        _o.WriteLine($"  client:   {client}  slot {clientSlot}  player '{(string?) users[client]}'  hp {cs?["hero"]?["health"]}  (the companion)");
        if (windowed) foreach (var i in new[] { host, client }) _o.WriteLine($"  window:   {i}: {(string?) windows[i]?["mode"]} {windows[i]?["width"]}x{windows[i]?["height"]}, title '{(string?) windows[i]?["title"]}', title bar {(bool?) windows[i]?["hasTitleBar"]?.GetValue<bool>()}");
        _o.WriteLine($"  off:      god mode, time scale 1, injected inputs, fps cap, difficulty reset, overlay label cleared{(leftovers.Count > 0 ? "  LEFTOVERS: " + string.Join("; ", leftovers) : "")}");
        _o.WriteLine($"  saves:    snapshot '{snapshot}' (all slots, sha256 verified); the old files of slots {hostSlot},{clientSlot} are in the snapshot folder under replaced/");
        _o.WriteLine($"  state:    {StatePath()}");
        _o.WriteLine("  NOT started here: the live watch and the companion (start them now, they read the state file above).");
        _o.WriteLine("  When done:  harness flow manual-session-end   [--var leaveHost=true --var restore=true]");
        _o.WriteLine($"  Slots back: {RestoreCommand(snapshot, hostSlot, clientSlot)}");
        FlowContext.Result.Evidence = leftovers.Count == 0 ? $"ready in {(string?) hs?["game"]?["scene"]}" : "ready with leftovers: " + string.Join("; ", leftovers);
        foreach (var l in leftovers) FlowContext.Result.Issues.Add(l);
        return leftovers.Count == 0 ? 0 : 1;
    }

    // End --------------------------------------------------------------------------------------------------------------------------------

    public async Task<int> End() {
        JsonNode? state = File.Exists(StatePath()) ? Safe(() => JsonNode.Parse(File.ReadAllText(StatePath()))) : null;
        var host = V("host", (string?) state?["host"] ?? "pc-a");
        var client = V("client", (string?) state?["client"] ?? "pc-a-2");
        var hostSlot = Hx.IntVar(_v, "hostSlot", (int?) state?["hostSlot"] ?? 3);
        var clientSlot = Hx.IntVar(_v, "clientSlot", (int?) state?["clientSlot"] ?? 4);
        var snapshot = V("snapshot", (string?) state?["snapshot"] ?? "");
        var leaveHost = Hx.BoolVar(_v, "leaveHost", false);
        var restore = Hx.BoolVar(_v, "restore", false);
        if (snapshot.Length > 0 && SaveSnapshotPolicy.CheckName(snapshot) is { } ne) return Fail("snapshot name: " + ne);
        if (restore && snapshot.Length == 0) return Fail("restore=true needs the snapshot name (--var snapshot=NAME; no manual-session.json found)");
        var connected = await Hx.Connected(_b);

        if (connected.Contains(client)) {
            _o.WriteLine($"[1] {client} leaves the session and goes to the main menu ...");
            var r = await Program.RunFlowAny(_b, "to-main-menu", new Dictionary<string, string>(), new JsonObject { ["game"] = client }, _o, 240000);
            if (r != "passed") return Fail($"to-main-menu on {client}: {r}: {FlowContext.Result.Evidence}");
            var rel = await Hx.Call(_b, client, "display/window", new JsonObject { ["mode"] = "release" }, 20000);
            _o.WriteLine(Hx.Ok(rel) ? $"      window of {client} released (original mode and Unity's screen prefs put back)" : $"      window release on {client}: {Hx.Err(rel)}");
        } else {
            _o.WriteLine($"[1] {client} is not connected to the daemon: nothing to leave");
        }

        if (leaveHost && connected.Contains(host)) {
            _o.WriteLine($"[2] {host} (host) goes to the main menu (asked for with leaveHost=true) ...");
            var r = await Program.RunFlowAny(_b, "to-main-menu", new Dictionary<string, string>(), new JsonObject { ["game"] = host }, _o, 240000);
            if (r != "passed") return Fail($"to-main-menu on {host}: {r}: {FlowContext.Result.Evidence}");
            var rel = await Hx.Call(_b, host, "display/window", new JsonObject { ["mode"] = "release" }, 20000);
            _o.WriteLine(Hx.Ok(rel) ? $"      window of {host} released" : $"      window release on {host}: {Hx.Err(rel)}");
        } else {
            _o.WriteLine($"[2] {host} (host) is left alone{(leaveHost ? " (not connected)" : " (leaveHost=true would take it to the main menu and release its window)")}");
        }

        var restoreCmd = snapshot.Length > 0 ? RestoreCommand(snapshot, hostSlot, clientSlot) : "(no snapshot name known: harness flow save-restore --var name=<snapshot from `harness call pc-a save/snapshots`> --var slots=3,4 --var moveExtra=true)";
        var code = 0;
        if (restore) {
            _o.WriteLine($"[3] restoring slots {hostSlot},{clientSlot} from '{snapshot}' (moveExtra) ...");
            var rv = new Dictionary<string, string> { ["name"] = snapshot, ["slots"] = $"{hostSlot},{clientSlot}", ["moveExtra"] = "true", ["instance"] = host };
            code = await SaveSnapshots.RunRestore(_b, rv, host, _o);
            if (code != 0) _o.WriteLine($"      the restore did not run (see above); nothing was changed by it. Later, with every instance at the main menu:\n        {restoreCmd}");
        } else {
            _o.WriteLine("[3] slots are NOT restored (restore=true does it). To put them back, with every instance at the main menu:");
            _o.WriteLine($"      {restoreCmd}");
            _o.WriteLine("      (the session's own saves are kept: the restore first copies them into a pre-restore-* snapshot, nothing is deleted)");
        }

        if (state is JsonObject so) {
            so["endedUtc"] = DateTime.UtcNow.ToString("o");
            so["hostLeft"] = leaveHost;
            so["restored"] = restore && code == 0;
            so["phase"] = restore && code == 0 ? "ended, slots restored" : "ended, slots not restored";
            SaveState(so);
        }

        FlowContext.Result.Evidence = $"client left{(leaveHost ? ", host left" : ", host untouched")}{(restore ? (code == 0 ? ", slots restored" : ", restore failed") : ", slots not restored")}";
        return code;
    }

    private static T? Safe<T>(Func<T> f) where T : class {
        try { return f(); } catch (Exception) { return null; }
    }

    private void SaveState(JsonNode state) {
        try {
            Hx.WriteAtomic(StatePath(), state.ToJsonString(Json.Pretty));
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            _o.WriteLine($"(could not write {StatePath()}: {e.Message})");
        }
    }
}
