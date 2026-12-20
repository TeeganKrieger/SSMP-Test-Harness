using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HarnessCli.Daemon;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>`harness selftest` part for the PC launcher: auth, kit serving, command queue, and the `harness pc` orchestration against a fake launcher + fake plugins.</summary>
public static class LauncherSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        try {
            RunAsync().GetAwaiter().GetResult();
        } catch (Exception e) {
            Check(false, $"launcher selftest crashed: {e}");
        }

        return _failures;
    }

    private const string LToken = "launcher-test-token";
    private const string PToken = "plugin-test-token";

    private static async Task RunAsync() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-launcher-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var kit = Path.Combine(dir, "ssmp-test-kit-aaa1111-bbb2222.zip");
        using (var z = ZipFile.Open(kit, ZipArchiveMode.Create)) {
            z.CreateEntry("BepInEx/plugins/SSMP/SSMP.dll");
            z.CreateEntry("BepInEx/plugins/SSMPTestHarness/SSMPTestHarness.dll");
        }

        try {
            File.CreateSymbolicLink(Path.Combine(dir, "ssmp-test-kit-latest.zip"), "ssmp-test-kit-aaa1111-bbb2222.zip");
        } catch {
            File.Copy(kit, Path.Combine(dir, "ssmp-test-kit-latest.zip"));
        }

        File.WriteAllText(Path.Combine(dir, "ssmp-test-kit-evil.zip"), "not a kit"); // name does not match the pattern: never listed
        var script = Path.Combine(dir, "ssmp-launcher.sh");
        File.WriteAllText(script, "#!/usr/bin/env bash\nSCRIPT_VERSION=\"9.9.9\"\necho hi\n");
        var kitSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(kit))).ToLowerInvariant();

        string? launcherToken = LToken;
        await using var hub = new Hub(PToken, () => launcherToken, dir, script);
        var port = FreePort();
        await using var server = new DaemonServer(hub, $"127.0.0.1:{port}", _ => { });
        server.Start();
        var baseUrl = $"http://127.0.0.1:{port}";
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

        async Task<(int code, string body)> Get(string path, string? lt = LToken, string? pt = null) {
            using var m = new HttpRequestMessage(HttpMethod.Get, path);
            if (lt != null) m.Headers.Add("X-Launcher-Token", lt);
            if (pt != null) m.Headers.Add("X-Harness-Token", pt);
            using var r = await http.SendAsync(m);
            return ((int) r.StatusCode, await r.Content.ReadAsStringAsync());
        }

        // --- auth ---
        Check((await Get("/agent/launcher/kits", null)).code == 401, "launcher: no token -> 401");
        Check((await Get("/agent/launcher/kits", "wrong")).code == 401, "launcher: wrong token -> 401");
        Check((await Get("/agent/launcher/kits", null, PToken)).code == 401, "launcher: the plugin token is not accepted");
        Check((await Get("/agent/poll?session=x", LToken, null)).code == 401, "plugin endpoints: the launcher token is not accepted");
        Check((await Get("/agent/launcher/kits")).code == 200, "launcher: right token -> 200");
        launcherToken = null;
        Check((await Get("/agent/launcher/kits")).code == 503, "launcher: disabled (503) until a launcher token exists");
        launcherToken = PToken;
        Check((await Get("/agent/launcher/kits", PToken)).code == 503, "launcher: a launcher token equal to the plugin token disables it");
        launcherToken = LToken;
        using (var m = new HttpRequestMessage(HttpMethod.Get, "/api/launcher")) {
            m.Headers.Add("X-Forwarded-For", "10.0.0.1");
            using var r = await http.SendAsync(m);
            Check((int) r.StatusCode == 403, "/api/launcher refuses proxied requests");
        }

        // --- kits ---
        var kits = JsonNode.Parse((await Get("/agent/launcher/kits")).body)!["kits"]!.AsArray();
        Check(kits.Count == 2 && kits.All(k => k!["name"]!.ToString() == "ssmp-test-kit-aaa1111-bbb2222.zip"), "kits: only pattern-matching names, latest resolves to its target");
        Check((await Get("/agent/launcher/kit/ssmp-test-kit-aaa1111-bbb2222.zip")).code == 200, "kit download works");
        foreach (var bad in new[] { "..%2f..%2fetc%2fpasswd", "ssmp-test-kit-evil.zip", "ssmp-test-kit-zz-1.zip", "ssmp-test-kit-aaa-bbb.zip%0a", "../ssmp-test-kit-aaa1111-bbb2222.zip", "ssmp-test-kit-AAA1111-bbb2222.zip" }) {
            var r = await Get("/agent/launcher/kit/" + bad);
            Check(r.code is 400 or 404, $"kit name '{bad}' refused ({r.code})");
        }

        var dl = await http.SendAsync(Req("/agent/launcher/kit/ssmp-test-kit-latest.zip"));
        var bytes = await dl.Content.ReadAsByteArrayAsync();
        Check(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() == kitSha && dl.Headers.GetValues("X-Sha256").First() == kitSha, "kit served byte-exact with X-Sha256");
        var sc = await http.SendAsync(Req("/agent/launcher/script"));
        Check(sc.IsSuccessStatusCode && hub.Launchers.ScriptVersion() == "9.9.9", "script endpoint serves the launcher script (version parsed)");

        HttpRequestMessage Req(string path) {
            var m = new HttpRequestMessage(HttpMethod.Get, path);
            m.Headers.Add("X-Launcher-Token", LToken);
            return m;
        }

        // --- queue ---
        var poll0 = await Get("/agent/launcher/poll?pc=t1&wait=0&v=0.1.0&machine=TESTPC");
        Check(poll0.code == 200 && poll0.body.StartsWith("OK scriptVersion=9.9.9"), "poll registers the launcher and returns the header line");
        Check((await Get("/agent/launcher/poll?pc=bad%20id&wait=0")).code == 400, "poll: invalid pc id refused");
        var cmdUrl = "api/launcher/t1/command";
        using var local = new PcClient(baseUrl);
        async Task<bool> Rejects(JsonObject body, string pc = "t1") {
            try {
                await local.Send(HttpMethod.Post, $"api/launcher/{pc}/command", body);
                return false;
            } catch (HubException e) {
                return e.Status is 400 or 404;
            }
        }

        Check(await Rejects(new JsonObject { ["action"] = "run", ["instance"] = "x" }), "enqueue: unknown action refused");
        Check(await Rejects(new JsonObject { ["action"] = "start", ["instance"] = "a;rm -rf /" }), "enqueue: instance name with shell characters refused");
        Check(await Rejects(new JsonObject { ["action"] = "deploy", ["kit"] = "../x.zip" }), "enqueue: bad kit name refused");
        Check(await Rejects(new JsonObject { ["action"] = "deploy", ["kit"] = "latest", ["profile"] = "a b" }), "enqueue: bad profile refused");
        Check(await Rejects(new JsonObject { ["action"] = "status" }, "nobody"), "enqueue: unknown launcher -> 404");
        var queued = await local.Send(HttpMethod.Post, cmdUrl, new JsonObject { ["action"] = "deploy", ["kit"] = "latest", ["profile"] = "p1" });
        var poll1 = await Get("/agent/launcher/poll?pc=t1&wait=2");
        var line = poll1.body.Split('\n').FirstOrDefault(l => l.StartsWith("CMD "));
        Check(line != null && line.Contains(" deploy ") && line.Contains("ssmp-test-kit-aaa1111-bbb2222.zip") && line.Contains(kitSha) && line.EndsWith(" p1"),
            "deploy command resolves latest to the concrete kit with sha256 and profile");

        // --- full orchestration: `harness pc ...` against a fake launcher and fake plugins ---
        Pc.PollEvery = TimeSpan.FromMilliseconds(100);
        var fake = new FakeLauncher(hub, http, "t1");
        using var cts = new CancellationTokenSource();
        var fakeTask = Task.Run(() => fake.Loop(cts.Token));
        var pluginTask = Task.Run(() => fake.PluginLoop(cts.Token));
        await Task.Delay(300);
        var output = new StringWriter();
        var rc = await Pc.Run(local, new Args(["status"]), output, output);
        Check(rc == 0 && output.ToString().Contains("pc-a-3") && output.ToString().Contains("[p2]"), "pc status lists instances with profiles");

        output = new StringWriter();
        rc = await Pc.Run(local, new Args(["start", "all"]), output, output);
        Check(rc == 0 && fake.Log.Contains("start:pc-a-4"), "pc start all");
        fake.ClearLog();
        rc = await Pc.Run(local, new Args(["deploy", "latest", "--restart", "--profile", "p1", "--wait-timeout", "10", "--grace", "5"]), output, output);
        var text = output.ToString();
        Check(rc == 0 && text.Contains("deploy OK"), "pc deploy --restart --profile p1: stop, deploy, start, verify plugin commit"); if (rc != 0 || !text.Contains("deploy OK")) Console.WriteLine(text);
        Check(fake.Log.Contains("quit:pc-a") && fake.Log.Contains("quit:pc-a-2") && !fake.Log.Contains("quit:pc-a-3"), "stop asks the plugin to quit first, only for that profile's instances");
        Check(fake.Log.IndexOf("stop:pc-a", StringComparison.Ordinal) < fake.Log.IndexOf("deploy:p1", StringComparison.Ordinal) && fake.Log.IndexOf("deploy:p1", StringComparison.Ordinal) < fake.Log.IndexOf("start:pc-a", StringComparison.Ordinal), "order: stop -> deploy -> start");
        Check(!fake.Log.Contains("stop:pc-a-3") && !fake.Log.Contains("start:pc-a-3"), "the other profile's instances are left alone");
        Check(fake.Sha256Verified, "fake launcher verified the downloaded kit against the daemon's sha256");

        fake.PluginCommit = "ffff000";
        output = new StringWriter();
        rc = await Pc.Run(local, new Args(["deploy", "latest", "--restart", "--profile", "p2", "--wait-timeout", "2", "--grace", "5"]), output, output);
        Check(rc == 1 && output.ToString().Contains("did not all connect"), "deploy fails when the plugins connect with another commit");

        output = new StringWriter();
        rc = await Pc.Run(local, new Args(["kill", "pc-a"]), output, output);
        Check(rc == 0 && fake.Log.Contains("kill:pc-a"), "pc kill");
        fake.Fail = "start";
        output = new StringWriter();
        rc = await Pc.Run(local, new Args(["start", "pc-a"]), output, output);
        Check(rc == 1, "a failing launcher result gives a non-zero exit");

        cts.Cancel();
        try { await Task.WhenAll(fakeTask, pluginTask); } catch (OperationCanceledException) { }
        Pc.PollEvery = TimeSpan.FromSeconds(2);
        try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }

    private static int FreePort() {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint) l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    /// <summary>Plays the PC launcher (4 instances, 2 profiles) and the plugins of the instances it "starts".</summary>
    private sealed class FakeLauncher(Hub hub, HttpClient http, string pc) {
        private static readonly string[] Names = ["pc-a", "pc-a-2", "pc-a-3", "pc-a-4"];
        private readonly HashSet<string> _running = new();
        private readonly Dictionary<string, string> _sessions = new();
        private readonly Dictionary<string, string> _kit = new() { ["p1"] = "", ["p2"] = "" };
        private readonly List<string> _log = new();
        public string PluginCommit = "bbb2222";
        public string? Fail;
        public bool Sha256Verified;
        public string Log { get { lock (_log) return string.Join(" ", _log); } }
        private static string Profile(string n) => n is "pc-a" or "pc-a-2" ? "p1" : "p2";

        private void Note(string s) { lock (_log) _log.Add(s); }

        public async Task Loop(CancellationToken ct) {
            while (!ct.IsCancellationRequested) {
                using var m = new HttpRequestMessage(HttpMethod.Get, $"/agent/launcher/poll?pc={pc}&wait=1&v=0.1.0");
                m.Headers.Add("X-Launcher-Token", LToken);
                using var r = await http.SendAsync(m, ct);
                var body = await r.Content.ReadAsStringAsync(ct);
                foreach (var l in body.Split('\n').Where(l => l.StartsWith("CMD "))) await Handle(l.Split(' '), ct);
            }
        }

        private JsonObject StatusJson() {
            var inst = new JsonArray();
            foreach (var n in Names) inst.Add(new JsonObject { ["name"] = n, ["profile"] = Profile(n), ["running"] = _running.Contains(n), ["pids"] = new JsonArray(100), ["uptimeSec"] = 5 });
            var plugins = new JsonArray();
            foreach (var (p, k) in _kit) plugins.Add(new JsonObject { ["profile"] = p, ["gameDir"] = "/x/" + p, ["kit"] = k == "" ? null : k });
            return new JsonObject { ["version"] = "0.1.0", ["machine"] = "T", ["instances"] = inst, ["plugins"] = plugins };
        }

        private async Task Handle(string[] f, CancellationToken ct) {
            // CMD id action instance grace stagger kit sha size profile
            string id = f[1], action = f[2], inst = f[3], kit = f[6], sha = f[7], profile = f.Length > 9 ? f[9] : "-";
            var ok = true;
            var msg = action + " done";
            var targets = inst == "all" ? Names.ToList() : [inst];
            if (Fail == action) {
                ok = false;
                msg = "simulated failure";
            } else if (action == "start") {
                foreach (var n in targets) {
                    Note("start:" + n);
                    _running.Add(n);
                    lock (_sessions) _sessions[n] = hub.Hello(new JsonObject { ["instance"] = n, ["processId"] = Guid.NewGuid().ToString("N"), ["harnessCommit"] = PluginCommit })["session"]!.ToString();
                }
            } else if (action is "stop" or "kill") {
                foreach (var n in targets) {
                    Note(action + ":" + n);
                    _running.Remove(n);
                    string? s;
                    lock (_sessions) _sessions.Remove(n, out s);
                    if (s != null) hub.Goodbye(s, new JsonObject());
                }
            } else if (action == "deploy") {
                Note("deploy:" + profile);
                using var m = new HttpRequestMessage(HttpMethod.Get, $"/agent/launcher/kit/{kit}");
                m.Headers.Add("X-Launcher-Token", LToken);
                using var r = await http.SendAsync(m, ct);
                var bytes = await r.Content.ReadAsByteArrayAsync(ct);
                Sha256Verified = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() == sha;
                ok = Sha256Verified;
                foreach (var p in _kit.Keys.ToList()) if (profile == "all" || profile == p) _kit[p] = kit[..^4];
                msg = "installed " + kit[..^4];
            }

            // Plugin side of game/quit: a connected instance polls for it and leaves.
            var res = new JsonObject { ["id"] = id, ["ok"] = ok, ["message"] = msg, ["status"] = StatusJson() };
            using var pm = new HttpRequestMessage(HttpMethod.Post, $"/agent/launcher/result?pc={pc}") { Content = new StringContent(res.ToJsonString(), Encoding.UTF8, "application/json") };
            pm.Headers.Add("X-Launcher-Token", LToken);
            using var pr = await http.SendAsync(pm, ct);
        }

        public void ClearLog() { lock (_log) _log.Clear(); }

        /// <summary>Answers game/quit calls of the connected fake plugins (queued by the daemon on their sessions), then they leave.</summary>
        public async Task PluginLoop(CancellationToken ct) {
            while (!ct.IsCancellationRequested) {
                List<KeyValuePair<string, string>> snap;
                lock (_sessions) snap = _sessions.ToList();
                if (snap.Count == 0) {
                    await Task.Delay(50, ct);
                    continue;
                }

                foreach (var (name, session) in snap) {
                    JsonObject poll;
                    try {
                        poll = await hub.Poll(session, TimeSpan.FromMilliseconds(40), ct);
                    } catch (HubException) {
                        continue;
                    }

                    foreach (var c in ((JsonArray) poll["commands"]!).OfType<JsonObject>()) {
                        if ((string?) c["command"] != "game/quit") continue;
                        Note("quit:" + name);
                        hub.PostResults(session, new JsonObject { ["results"] = new JsonArray(new JsonObject { ["id"] = c["id"]!.ToString(), ["ok"] = true, ["result"] = new JsonObject() }) });
                        lock (_sessions) { _sessions.Remove(name); _running.Remove(name); }
                        hub.Goodbye(session, new JsonObject());
                    }
                }
            }
        }
    }
}
