using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Daemon;

namespace HarnessCli.Flows;

/// <summary>Thin client of the daemon's local /api/launcher and /api/instances (never of /agent).</summary>
public sealed class PcClient(string baseUrl) : IDisposable {
    private readonly HttpClient _http = new() { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };

    public async Task<JsonObject> Send(HttpMethod method, string path, JsonNode? body = null) {
        using var msg = new HttpRequestMessage(method, path);
        if (body != null) msg.Content = new StringContent(body.ToJsonString(Json.Compact), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(msg);
        var text = await resp.Content.ReadAsStringAsync();
        JsonObject? json = null;
        try {
            json = JsonNode.Parse(text) as JsonObject;
        } catch {
            // handled below
        }

        if (json == null) throw new HubException((int) resp.StatusCode, "bad_response", $"Daemon returned HTTP {(int) resp.StatusCode}: {text}");
        if (!resp.IsSuccessStatusCode && json["error"] is JsonObject err) {
            throw new HubException((int) resp.StatusCode, (string?) err["code"] ?? "error", (string?) err["message"] ?? text);
        }

        return json;
    }

    public Task<JsonObject> Get(string path) => Send(HttpMethod.Get, path);
    public void Dispose() => _http.Dispose();
}

/// <summary>`harness pc ...`: drives the PC launcher agent through the daemon (see README "PC launcher agent").</summary>
public static class Pc {
    private const string Usage = "usage: harness pc status|start|stop|kill|restart <instance|all> | deploy [KIT|latest] [--restart] | wait-connected | kits | self-update | capture-launch  [--pc ID] [--profile P]";
    private static readonly Regex CommitFromKit = new(@"\Assmp-test-kit-(?<ssmp>[0-9a-f]+)-(?<harness>[0-9a-f]+)\.zip\z");

    public static async Task<int> Command(Args a) {
        using var client = new PcClient(Program.DaemonUrl(a));
        try {
            return await Run(client, a, Console.Out, Console.Error);
        } catch (HttpRequestException e) {
            throw new CliError($"daemon unreachable: {e.Message}");
        }
    }

    // Overridable for selftests (poll intervals).
    internal static TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    public static async Task<int> Run(PcClient c, Args a, TextWriter o, TextWriter err) {
        var sub = a.Positional.FirstOrDefault() ?? throw new UsageException(Usage);
        var rest = a.Positional.Skip(1).ToList();
        switch (sub) {
            case "kits": {
                var kits = (JsonArray) (await c.Get("api/launcher/kits"))["kits"]!;
                foreach (var k in kits.OfType<JsonObject>()) {
                    o.WriteLine($"{k["requested"],-40} -> {k["name"],-40} {(long?) k["size"] / 1024} KiB sha256 {((string?) k["sha256"])?[..12]}");
                }

                if (kits.Count == 0) o.WriteLine("no kits on the server (HARNESS_KIT_DIR)");
                return 0;
            }
            case "status":
                return await Status(c, a, o);
            case "start": case "stop": case "kill": case "restart": {
                var inst = rest.FirstOrDefault() ?? throw new UsageException($"harness pc {sub} <instance|all>");
                var pc = await ResolvePc(c, a);
                var names = await Names(c, pc, inst, o, a.Option("profile"));
                return sub switch {
                    "start" => await Start(c, pc, a, names, o, err, inst == "all" && a.Option("profile") == null),
                    "stop" => await Stop(c, pc, a, names, o),
                    "kill" => await Kill(c, pc, names, o),
                    _ => await Restart(c, pc, a, names, o, err)
                };
            }
            case "deploy":
                return await Deploy(c, a, rest.FirstOrDefault() ?? "latest", o, err);
            case "wait-connected": {
                var pc = await ResolvePc(c, a);
                var names = a.Option("instances")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                            ?? await Names(c, pc, "all", o, a.Option("profile"));
                return await WaitConnected(c, names, a.Option("commit"), Seconds(a, "timeout", 300), o) ? 0 : 1;
            }
            case "capture-launch": {
                var pc = await ResolvePc(c, a);
                var r = await Exec(c, pc, new JsonObject { ["action"] = "capture-launch" }, 60, o);
                return (bool?) r["ok"] == true ? 0 : 1;
            }
            case "self-update": {
                var pc = await ResolvePc(c, a);
                var r = await Exec(c, pc, new JsonObject { ["action"] = "self-update" }, 120, o);
                return (bool?) r["ok"] == true ? 0 : 1;
            }
            default:
                throw new UsageException(Usage);
        }
    }

    private static int Seconds(Args a, string key, int dflt) => int.TryParse(a.Option(key), out var v) && v > 0 ? v : dflt;

    // Helpers -----------------------------------------------------------------------------------------------------------

    public static async Task<string> ResolvePc(PcClient c, Args a) {
        var explicitPc = a.Option("pc") ?? Environment.GetEnvironmentVariable("HARNESS_PC");
        if (!string.IsNullOrWhiteSpace(explicitPc)) return explicitPc.Trim();
        var all = await c.Get("api/launcher");
        if ((bool?) all["enabled"] != true) throw new CliError("launcher support is disabled on the server: run 'harness launcher-token' first");
        var list = ((JsonArray) all["launchers"]!).OfType<JsonObject>().ToList();
        if (list.Count == 0) throw new CliError("no PC launcher has connected yet (start pc/ssmp-launcher.sh on the PC)");
        if (list.Count == 1) return (string) list[0]["pc"]!;
        var online = list.Where(l => (bool?) l["online"] == true).ToList();
        if (online.Count == 1) return (string) online[0]["pc"]!;
        throw new CliError($"several launchers known ({string.Join(", ", list.Select(l => (string?) l["pc"]))}): pass --pc ID");
    }

    private static async Task<JsonObject?> LauncherEntry(PcClient c, string pc) =>
        ((JsonArray) (await c.Get("api/launcher"))["launchers"]!).OfType<JsonObject>().FirstOrDefault(l => (string?) l["pc"] == pc);

    /// <summary>Enqueue + wait for the launcher's result. Fails early if the launcher is not polling.</summary>
    public static async Task<JsonObject> Exec(PcClient c, string pc, JsonObject body, int waitSeconds, TextWriter o, bool print = true) {
        var entry = await LauncherEntry(c, pc) ?? throw new CliError($"launcher '{pc}' is unknown");
        if ((bool?) entry["online"] != true) {
            throw new CliError($"launcher '{pc}' is offline (last seen {entry["ageSec"]} s ago): is pc/ssmp-launcher.sh running on the PC?");
        }

        var cmd = await c.Send(HttpMethod.Post, $"api/launcher/{Uri.EscapeDataString(pc)}/command", body);
        var id = (string) cmd["id"]!;
        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        while (true) {
            var left = (int) Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds);
            var st = await c.Get($"api/launcher/{Uri.EscapeDataString(pc)}/command/{id}?wait={Math.Clamp(left, 0, 25)}");
            if ((string?) st["status"] is "done" or "failed" or "expired") {
                if (print) PrintResult(st, o);
                return st;
            }

            if (left <= 0) {
                o.WriteLine($"{body["action"]}: no result within {waitSeconds} s (command {id} is {st["status"]}; the launcher may still be working on it)");
                st["ok"] = false;
                return st;
            }
        }
    }

    private static void PrintResult(JsonObject st, TextWriter o) {
        var ok = (bool?) st["ok"] == true;
        var label = $"{st["action"]}{(st["instance"] != null ? " " + st["instance"] : "")}";
        o.WriteLine($"{(ok ? "ok  " : "FAIL")} {label}: {st["message"]}");
        if (st["data"]?["instances"] is JsonArray arr) {
            foreach (var i in arr.OfType<JsonObject>()) {
                o.WriteLine($"       {i["name"],-10} {i["result"]}{(i["pid"] != null ? $" (pid {i["pid"]})" : "")}{(i["detail"] != null ? $" {i["detail"]}" : "")}");
            }
        }
    }

    /// <summary>Instance names: a literal name (or comma list), or 'all' = every instance the launcher has configured.</summary>
    public static async Task<List<string>> Names(PcClient c, string pc, string arg, TextWriter o, string? profile = null) {
        if (arg != "all") return arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var entry = await LauncherEntry(c, pc);
        if (entry?["status"] == null && (bool?) entry?["online"] == true) {
            await Exec(c, pc, new JsonObject { ["action"] = "status" }, 60, o, print: false);
            entry = await LauncherEntry(c, pc);
        }

        var names = ((entry?["status"]?["instances"] as JsonArray) ?? []).OfType<JsonObject>().Where(i => profile == null || profile == "all" || (string?) i["profile"] == profile).Select(i => (string?) i["name"]).OfType<string>().ToList();
        if (names.Count == 0) throw new CliError(profile == null ? "the launcher reports no configured instances (INSTANCES in launcher.conf)" : $"no instances use profile '{profile}'");
        return names;
    }

    private static async Task<HashSet<string>> ConnectedNames(PcClient c) =>
        ((JsonArray) (await c.Get("api/instances"))["instances"]!).OfType<JsonObject>().Select(i => (string?) i["instance"]).OfType<string>()
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Commands ----------------------------------------------------------------------------------------------------------

    private static async Task<int> Status(PcClient c, Args a, TextWriter o) {
        var all = await c.Get("api/launcher");
        if ((bool?) all["enabled"] != true) {
            o.WriteLine("launcher support disabled on the server (no launcher token; run 'harness launcher-token')");
            return 1;
        }

        var launchers = ((JsonArray) all["launchers"]!).OfType<JsonObject>().ToList();
        var want = a.Option("pc") ?? Environment.GetEnvironmentVariable("HARNESS_PC");
        if (want != null) launchers = launchers.Where(l => (string?) l["pc"] == want).ToList();
        if (launchers.Count == 0) {
            o.WriteLine("no PC launcher has connected yet (start pc/ssmp-launcher.sh on the PC)");
            return 1;
        }

        var connected = ((JsonArray) (await c.Get("api/instances"))["instances"]!).OfType<JsonObject>().ToList();
        var serverScript = (string?) all["scriptVersion"];
        var exit = 0;
        foreach (var l in launchers) {
            var pc = (string) l["pc"]!;
            var online = (bool?) l["online"] == true;
            if (online) {
                try {
                    await Exec(c, pc, new JsonObject { ["action"] = "status" }, 30, o, print: false);
                    l["status"] = (await LauncherEntry(c, pc))?["status"]?.DeepClone();
                } catch (CliError) {
                    // keep cached
                }
            }

            var ver = (string?) l["version"];
            o.WriteLine($"launcher {pc}: {(online ? "ONLINE" : $"OFFLINE (last seen {l["ageSec"]} s ago; status below is cached)")}, machine {l["machine"] ?? "?"}, script {ver ?? "?"}" +
                        (serverScript != null && ver != null && ver != serverScript ? $" (server has {serverScript}: 'harness pc self-update')" : ""));
            if (!online) exit = 1;
            var st = l["status"] as JsonObject;
            if (st == null) {
                o.WriteLine("  (no status reported yet)");
                continue;
            }

            foreach (var i in ((JsonArray?) st["instances"] ?? []).OfType<JsonObject>()) {
                var name = (string) i["name"]!;
                var running = (bool?) i["running"] == true;
                var sess = connected.FirstOrDefault(x => string.Equals((string?) x["instance"], name, StringComparison.OrdinalIgnoreCase));
                var daemon = sess != null ? $"connected, plugin {sess["hello"]?["harnessCommit"] ?? "?"}" : "not connected";
                o.WriteLine($"  {name,-10} [{i["profile"] ?? "-"}] {(running ? $"running pid {i["pids"]?.ToJsonString(Json.Compact).Trim('[', ']')} up {Dur((int?) i["uptimeSec"] ?? 0)}" : "stopped"),-34} daemon: {daemon}");
            }

            foreach (var p in ((JsonArray?) st["plugins"] ?? []).OfType<JsonObject>()) {
                o.WriteLine($"  plugins profile {p["profile"] ?? "default"} ({p["gameDir"]}): kit {p["kit"] ?? "unknown"}; SSMP.dll {p["ssmp"] ?? "missing"}; SSMPTestHarness.dll {p["harness"] ?? "missing"}");
            }
        }

        return exit;
    }

    private static string Dur(int s) => s >= 3600 ? $"{s / 3600}h{s % 3600 / 60:00}m" : s >= 60 ? $"{s / 60}m{s % 60:00}s" : $"{s}s";

    private static async Task<int> Start(PcClient c, string pc, Args a, List<string> names, TextWriter o, TextWriter err, bool sendAll = false) {
        var exit = 0;
        var stagger = Seconds(a, "stagger", 0);
        // One 'all' command lets the launcher stagger the launches by its own STAGGER_SECONDS; a subset is started one by one.
        var targets = sendAll ? ["all"] : names;
        foreach (var n in targets) {
            if (!ReferenceEquals(n, targets[0]) && stagger > 0) await Task.Delay(TimeSpan.FromSeconds(stagger));
            var body = new JsonObject { ["action"] = "start", ["instance"] = n };
            if (stagger > 0) body["stagger"] = stagger;
            var r = await Exec(c, pc, body, 120 + stagger * names.Count + 20 * names.Count, o);
            if ((bool?) r["ok"] != true) exit = 1;
        }

        if (exit == 0 && a.Flag("wait")) return await WaitConnected(c, names, null, Seconds(a, "timeout", 300), o) ? 0 : 1;
        if (exit == 0) err.WriteLine("(started; 'harness pc wait-connected' waits until the plugins connect)");
        return exit;
    }

    /// <summary>Graceful: game/quit through the plugin, then the launcher waits (--grace, default 45 s) and kills only what is still alive.</summary>
    public static async Task<int> Stop(PcClient c, string pc, Args a, List<string> names, TextWriter o) {
        var connected = await ConnectedNames(c);
        // Right after a daemon restart (packaging) the games are still reconnecting: one that is not connected would never
        // be asked to quit and only be killed after the grace time. The plugin waits up to 30 s between its attempts.
        for (var i = 0; i < 45 && !names.All(connected.Contains); i++) {
            await Task.Delay(1000);
            connected = await ConnectedNames(c);
        }

        foreach (var n in names.Where(n => !connected.Contains(n))) o.WriteLine($"quit {n}: not connected, not asked");
        foreach (var n in names.Where(connected.Contains)) {
            try {
                var res = await c.Send(HttpMethod.Post, $"api/instances/{Uri.EscapeDataString(n)}/call",
                    new JsonObject { ["command"] = "game/quit", ["timeoutMs"] = 8000 });
                o.WriteLine($"quit {n}: {((bool?) res["ok"] == true ? "requested" : res["error"]?["message"])}");
            } catch (HubException e) {
                o.WriteLine($"quit {n}: {e.Message}");
            }
        }

        var grace = Seconds(a, "grace", 45);
        var exit = 0;
        foreach (var n in names) {
            var r = await Exec(c, pc, new JsonObject { ["action"] = "stop", ["instance"] = n, ["grace"] = grace }, grace + 90, o);
            if ((bool?) r["ok"] != true) exit = 1;
        }

        // Wait until the daemon dropped the sessions too.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && (await ConnectedNames(c)).Intersect(names, StringComparer.OrdinalIgnoreCase).Any()) await Task.Delay(PollEvery);
        var still = (await ConnectedNames(c)).Intersect(names, StringComparer.OrdinalIgnoreCase).ToList();
        if (still.Count > 0) o.WriteLine($"note: daemon still lists {string.Join(", ", still)} (sessions expire after 60 s without a poll)");
        return exit;
    }

    private static async Task<int> Kill(PcClient c, string pc, List<string> names, TextWriter o) {
        var exit = 0;
        foreach (var n in names) {
            var r = await Exec(c, pc, new JsonObject { ["action"] = "kill", ["instance"] = n }, 60, o);
            if ((bool?) r["ok"] != true) exit = 1;
        }

        return exit;
    }

    private static async Task<int> Restart(PcClient c, string pc, Args a, List<string> names, TextWriter o, TextWriter err) {
        var rc = await Stop(c, pc, a, names, o);
        if (rc != 0) {
            o.WriteLine("restart: stop failed, not starting");
            return rc;
        }

        rc = await Start(c, pc, a, names, o, err);
        if (rc != 0) return rc;
        return await WaitConnected(c, names, null, Seconds(a, "timeout", 300), o) ? 0 : 1;
    }

    /// <summary>stop all (if --restart) -> deploy -> start all -> wait until every instance connected with the kit's plugin commit -> verify.</summary>
    private static async Task<int> Deploy(PcClient c, Args a, string kitArg, TextWriter o, TextWriter err) {
        var pc = await ResolvePc(c, a);
        var kits = ((JsonArray) (await c.Get("api/launcher/kits"))["kits"]!).OfType<JsonObject>().ToList();
        var requested = kitArg == "latest" ? "ssmp-test-kit-latest.zip" : kitArg.EndsWith(".zip") ? kitArg : kitArg + ".zip";
        var kit = kits.FirstOrDefault(k => (string?) k["requested"] == requested)
                  ?? throw new CliError($"no such kit '{kitArg}' on the server (harness pc kits)");
        var kitName = (string) kit["name"]!;
        var m = CommitFromKit.Match(kitName);
        var harnessCommit = m.Success ? m.Groups["harness"].Value : null;
        o.WriteLine($"kit {kitName} (harness commit {harnessCommit ?? "?"}, sha256 {((string) kit["sha256"]!)[..12]})");

        var profile = a.Option("profile") ?? "all";
        var names = await Names(c, pc, "all", o, profile);
        if (a.Flag("restart")) {
            var rc = await Stop(c, pc, a, names, o);
            if (rc != 0) {
                o.WriteLine("deploy: could not stop all instances, aborting before touching any files");
                return 1;
            }
        }

        var r = await Exec(c, pc, new JsonObject { ["action"] = "deploy", ["kit"] = kitName, ["profile"] = profile }, Seconds(a, "timeout", 600), o);
        if ((bool?) r["ok"] != true) {
            o.WriteLine("deploy FAILED" + (a.Flag("restart") ? " (instances stay stopped; the launcher kept backups and the previous plugins if the install did not start)" : ""));
            return 1;
        }

        if (!a.Flag("restart")) {
            o.WriteLine("deployed; instances were not restarted (--restart does stop -> deploy -> start -> verify)");
            return 0;
        }

        if (await Start(c, pc, a, names, o, err, profile == "all") != 0) return 1;

        if (!await WaitConnected(c, names, harnessCommit, Seconds(a, "wait-timeout", 420), o)) {
            o.WriteLine("deploy: instances did not all connect with the new plugin");
            return 1;
        }

        // Verify: the launcher reports the installed kit, the daemon the plugin commit of every instance.
        await Exec(c, pc, new JsonObject { ["action"] = "status" }, 60, o, print: false);
        var st = (await LauncherEntry(c, pc))?["status"] as JsonObject;
        var kitsInstalled = ((JsonArray?) st?["plugins"] ?? []).OfType<JsonObject>().Where(p => profile == "all" || (string?) p["profile"] == profile).Select(p => (string?) p["kit"]).ToList();
        var kitBase = kitName.EndsWith(".zip") ? kitName[..^4] : kitName;
        if (kitsInstalled.Any(k => k != kitBase)) {
            o.WriteLine($"deploy VERIFY FAILED: installed kit(s) {string.Join(", ", kitsInstalled)} != {kitName}");
            return 1;
        }

        o.WriteLine($"deploy OK: {kitName} installed, {names.Count} instance(s) connected with plugin commit {harnessCommit}");
        return 0;
    }

    /// <summary>True once every named instance is connected (and, with <paramref name="commit"/>, runs a plugin built from that commit).</summary>
    public static async Task<bool> WaitConnected(PcClient c, List<string> names, string? commit, int timeoutSeconds, TextWriter o) {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        string? last = null;
        while (true) {
            var insts = ((JsonArray) (await c.Get("api/instances"))["instances"]!).OfType<JsonObject>().ToList();
            var state = new List<string>();
            var allOk = true;
            foreach (var n in names) {
                var s = insts.FirstOrDefault(i => string.Equals((string?) i["instance"], n, StringComparison.OrdinalIgnoreCase));
                if (s == null) {
                    state.Add($"{n}: waiting");
                    allOk = false;
                    continue;
                }

                var pluginCommit = (string?) s["hello"]?["harnessCommit"];
                if (commit != null && !CommitMatches(pluginCommit, commit)) {
                    state.Add($"{n}: connected, plugin {pluginCommit ?? "unknown"} (want {commit})");
                    allOk = false;
                } else {
                    state.Add($"{n}: connected, plugin {pluginCommit ?? "unknown"}");
                }
            }

            var line = string.Join(" | ", state);
            if (line != last) {
                o.WriteLine($"wait-connected: {line}");
                last = line;
            }

            if (allOk) return true;
            if (DateTime.UtcNow >= deadline) {
                o.WriteLine($"wait-connected: timeout after {timeoutSeconds} s");
                return false;
            }

            await Task.Delay(PollEvery);
        }
    }

    internal static bool CommitMatches(string? pluginCommit, string wanted) {
        if (string.IsNullOrEmpty(pluginCommit)) return false;
        var b = SSMPTestHarness.Shared.BuildInfo.Base(pluginCommit);
        return b.Length > 0 && (b.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) || wanted.StartsWith(b, StringComparison.OrdinalIgnoreCase));
    }
}
