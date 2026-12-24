using System.Net;
using System.Net.Sockets;
using System.Text;
using HarnessCli.Daemon;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Shared.PlayTest;

namespace HarnessCli;

/// <summary>`harness selftest` part for the play test recorder: scrubbing, size limit, merge, upload token.</summary>
public static class PlayTestSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        var dir = Path.Combine(Path.GetTempPath(), "harness-playtest-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try {
            Scrubbing();
            Files(dir);
            Merging();
            Upload(dir).GetAwaiter().GetResult();
            RecorderSource();
        } catch (Exception e) {
            Check(false, $"play test selftest crashed: {e}");
        } finally {
            Directory.Delete(dir, true);
        }

        return _failures;
    }

    private static void Scrubbing() {
        var s = new Scrubber("Maria", "MARIAS-PC", "ab");
        foreach (var (input, forbidden) in new[] {
                     (@"Could not find C:\Users\Maria\AppData\LocalLow\Team Cherry\user1.dat", "AppData"),
                     ("at /home/deck/.local/share/Steam/x y/save.dat", "deck"),
                     (@"\\nas\share\games", "nas"),
                     ("connect to 192.168.1.20:26960 failed", "192.168"),
                     ("from fe80::1c2b:3d4e%12 and 2001:db8:0:0:0:0:0:1", "fe80"),
                     ("from fe80::1c2b:3d4e%12 and 2001:db8:0:0:0:0:0:1", "db8"),
                     ("user 76561198012345678 joined", "76561198"),
                     ("No such host is known (play.example.org:26960)", "example"),
                     ("see https://example.com/a?b=1", "example"),
                     ("lost connection to games.example.pl", "example"),
                     ("maria's machine marias-pc", "maria") }) {
            var output = s.Text(input);
            Check(!output.Contains(forbidden, StringComparison.OrdinalIgnoreCase), $"scrub: {input} -> {output}");
        }

        foreach (var keep in new[] { "Boss Scene/Battle Gates/Battle Gate Mossbone", "System.Net.Sockets.SocketException at SSMP.Game.Client", "v=0.0,0.0 at 12:34:56", "0.3.2.0+c3de200", "Bone_01 Mariana" }) {
            Check(s.Text(keep) == keep, $"scrub keeps: {keep} -> {s.Text(keep)}");
        }

        Check(s.Event("[SSMP-TEST] {\"event\":\"chat\",\"text\":\"secret words\"}") == null, "scrub: chat events are dropped");
        var data = s.Event("[SSMP-TEST] {\"event\":\"x\",\"text\":\"hi\",\"savePath\":\"a\",\"address\":\"b\",\"steam_id\":1,\"lobby\":76561198012345678," +
                           "\"other\":76561198012345678,\"ssmpId\":5,\"nested\":{\"folder\":\"c\",\"note\":\"at 10.0.0.1\"}}")!;
        Check(string.Join(",", data.Properties().Select(p => p.Name)) == "event,other,ssmpId,nested" && (string?) data["other"] == "<id>" &&
              (string?) data["nested"]!["note"] == "at <ip>" && data["nested"]!["folder"] == null, "scrub: sensitive fields removed, the rest cleaned: " + data.ToString(Newtonsoft.Json.Formatting.None));
        // as the mod really logs it
        Check((string?) s.Event("[SSMP.Util.TestEventLog] [SSMP-TEST] {\"event\":\"net_stats\",\"rtt\":14}")?["event"] == "net_stats" &&
              s.Event("[SSMP.Util.TestEventLog] [SSMP-TEST] {\"event\":\"chat\",\"text\":\"secret\"}") == null, "scrub: the mod's own log line format is recorded, its chat is not");
        Check(!Scrubber.IsTestLine("[SSMP.Game.Server.ServerManager] Chat from (1, Ann): \"[SSMP-TEST] {\"event\":\"x\"}\""), "scrub: a line that only quotes the marker is no event");
        s.AllowPlayerName("Maria");
        Check(s.Text("Maria") == "Maria" && !s.Text("Maria failed").Contains("Maria"), "scrub: the in-game name is kept as a value even if it is the Windows name");
        Check(s.LogLine("SSMP", "Error in chat command: /x pw") == null, "scrub: error lines about chat are left out");
    }

    private static void Files(string dir) {
        var d = Path.Combine(dir, "files");
        var file = new RecordFile(d, "a", 8000);
        file.Write("{\"header\":1}", true);
        for (var i = 0; i < 500; i++) file.Write("{\"n\":" + i + ",\"pad\":\"" + new string('x', 80) + "\"}");
        file.Write("{\"mark\":1}", true);
        var packed = file.Pack()!;
        var lines = Timeline.ReadLines(packed).ToList();
        var size = lines.Sum(l => l.Length + 1);
        Check(size <= 9500 && lines[0] == "{\"header\":1}" && lines[1] == "{\"mark\":1}" && lines[^1].StartsWith("{\"n\":499,") && !lines.Any(l => l.StartsWith("{\"n\":0,")),
            $"record file: size limit drops the oldest, keeps header and marks ({size} bytes)");
        Check(Directory.GetFiles(d).Length == 1, "record file: only the compressed file is left");
        var crashed = new RecordFile(d, "b", 8000);
        crashed.Write("{\"n\":1}");
        crashed.Flush();
        RecordFile.PackLeftovers(d); // still open: must not throw
        crashed.Pack();
        File.WriteAllText(Path.Combine(d, "c.0001.part"), "{\"n\":2}\n");
        RecordFile.PackLeftovers(d);
        Check(File.Exists(Path.Combine(d, "c.jsonl.gz")) && File.Exists(Path.Combine(d, "b.jsonl.gz")), "record file: parts left by a crash are packed at the next start");
        RecordFile.Prune(d, 1);
        Check(Directory.GetFiles(d, "*.gz").Length == 1, "record file: old sessions are removed, the newest stays");
    }

    private static string Line(double t, string kind, string player, string scene, object body) {
        var o = JObject.FromObject(body);
        o["t"] = DateTime.UnixEpoch.AddSeconds(1_700_000_000 + t).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        o["k"] = kind;
        o["player"] = player;
        o["scene"] = scene;
        return o.ToString(Newtonsoft.Json.Formatting.None);
    }

    private static void Merging() {
        // Ben's clock is 100 s ahead; events take 0.1 s.
        const double skew = 100, lag = 0.1;
        var a = new List<string>();
        var b = new List<string>();
        for (var i = 0; i < 20; i++) {
            a.Add(Line(i, "sample", "Ann", "Bone_01", new { hero = new { x = i, y = 0 }, players = new[] { new { name = "Ben", inScene = true, x = 50, y = 0 } } }));
            b.Add(Line(i + skew, "sample", "Ben", "Bone_01", new { hero = new { x = 50, y = 0 }, players = new[] { new { name = "Ann", inScene = true, x = i, y = 0 } } }));
            a.Add(Line(i, "entities", "Ann", "Bone_01", new { list = new[] { new { id = 7, name = "Goomba", x = 1.0, y = 1.0, hp = 10 }, new { id = 8, name = "Fly", x = 2.0, y = 2.0, hp = 5 } } }));
            b.Add(Line(i + skew, "entities", "Ben", "Bone_01", new { list = new[] { new { id = 7, name = "Goomba", x = i >= 10 ? 20.0 : 1.0, y = 1.0, hp = 10 } } }));
        }

        a.Add(Line(3, "event", "Ann", "Bone_01", new { data = new { @event = "arena_state_sent", scene = "Bone_01", seq = 1, phase = "Started" } }));
        b.Add(Line(3 + lag + skew, "event", "Ben", "Bone_01", new { data = new { @event = "arena_state_received", scene = "Bone_01", seq = 1, state = 2 } }));
        b.Add(Line(5 + skew, "event", "Ben", "Bone_01", new { data = new { @event = "effect_sent", seq = 2 } }));
        a.Add(Line(5 + lag, "event", "Ann", "Bone_01", new { data = new { @event = "effect_applied", seq = 2 } }));
        a.Add(Line(8, "event", "Ann", "Bone_01", new { data = new { @event = "arena_state_sent", scene = "Bone_01", seq = 3, phase = "Ended" } }));
        b.Add(Line(12 + skew, "mark", "Ben", "Bone_01", new { hero = new { x = 50, y = 0 }, enemies = new[] { new { name = "Goomba", x = 20.0, y = 1.0, hp = 10 } } }));
        a.Add("{\"t\":\"2023-");

        var r = Timeline.Merge(new[] { Timeline.Load("a", a), Timeline.Load("b", b) });
        var ben = r.Players[1];
        Check(Math.Abs(ben.Offset + skew) < 0.01, $"merge: clock offset from events both ways ({ben.Offset:0.000} s, {ben.OffsetSource})");
        var kinds = r.Differences.Select(d => d.Kind).ToList();
        Check(kinds.Count(k => k == "entity-position") == 1 && kinds.Count(k => k == "entity-missing") == 1, "merge: a moved and a missing entity, one line each: " + string.Join(",", kinds));
        Check(r.Differences.Count(d => d.Kind == "missing-event") == 1 && r.Differences.Any(d => d.Text.Contains("seq=3")), "merge: the one event that did not arrive");
        Check(!kinds.Contains("player-position"), "merge: matching player positions are no difference");
        var report = string.Join("\n", Timeline.Report(r));
        Check(r.Marks.Count == 1 && report.Contains("MARK by Ben in Bone_01") && report.Contains("DIFF entity-position"), "merge: marks and differences in the timeline");
        Check(Timeline.Merged(r).Count() == a.Count - 1 + b.Count, "merge: all records in merged.jsonl");
    }

    private static async Task Upload(string dir) {
        var live = Path.Combine(dir, "live");
        await using var hub = new Hub("plugin-test-token");
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint) l.LocalEndpoint).Port;
        l.Stop();
        string? token = "record-test-token";
        await using var server = new DaemonServer(hub, $"127.0.0.1:{port}", _ => { });
        server.Record = new RecordIngest(hub, () => token, () => live);
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        async Task<int> Send(HttpMethod method, string path, string header, string value, string body = "{\"a\":1}\nnot json\n") {
            using var m = new HttpRequestMessage(method, path);
            m.Headers.Add(header, value);
            if (method == HttpMethod.Post) m.Content = new StringContent(body, Encoding.UTF8, "text/plain");
            using var response = await http.SendAsync(m);
            return (int) response.StatusCode;
        }

        const string upload = "/record/upload?session=0123456789abcdef";
        Check(await Send(HttpMethod.Post, upload, "X-Record-Token", "record-test-token") == 200 &&
              File.ReadAllText(Path.Combine(live, "live-0123456789abcdef.jsonl")) == "{\"a\":1}\n", "upload: right token appends the JSON lines only");
        Check(await Send(HttpMethod.Post, upload, "X-Record-Token", "wrong") == 401, "upload: wrong token -> 401");
        Check(await Send(HttpMethod.Post, upload, "X-Harness-Token", "plugin-test-token") == 401, "upload: the plugin token is not accepted");
        Check(await Send(HttpMethod.Post, "/record/upload?session=../../x", "X-Record-Token", "record-test-token") == 400, "upload: bad session id refused");
        Check(await Send(HttpMethod.Get, upload, "X-Record-Token", "record-test-token") == 404, "upload: nothing can be read back");
        foreach (var (path, header) in new[] {
                     ("/agent/poll?session=x", "X-Harness-Token"), ("/agent/hello", "X-Harness-Token"), ("/agent/launcher/kits", "X-Launcher-Token"),
                     ("/api/instances", "X-Harness-Token") }) {
            var code = await Send(HttpMethod.Get, path, header, "record-test-token");
            // /api is for local clients without a token; through the proxy it is refused whatever is sent.
            if (path.StartsWith("/api/")) {
                using var m = new HttpRequestMessage(HttpMethod.Get, path);
                m.Headers.Add("X-Record-Token", "record-test-token");
                m.Headers.Add("X-Forwarded-For", "10.0.0.1");
                using var response = await http.SendAsync(m);
                code = (int) response.StatusCode;
            }

            Check(code is 401 or 403 or 503, $"upload: the record token does not open {path} ({code})");
        }

        Check(await Send(HttpMethod.Post, upload, "X-Record-Token", "record-test-token", new string('x', RecordIngest.MaxBody + 10)) == 413, "upload: too large a request refused");
        token = "plugin-test-token";
        Check(await Send(HttpMethod.Post, upload, "X-Record-Token", "plugin-test-token") == 503, "upload: a record token equal to the plugin token disables it");
        token = null;
        Check(await Send(HttpMethod.Post, upload, "X-Record-Token", "") == 503, "upload: off until a record token exists");
    }

    /// <summary>The recorder must stay record only: its sources must not use anything that could change the game.</summary>
    private static void RecorderSource() {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, "SSMPTestRecorder"))) root = root.Parent;
        if (root == null) root = new DirectoryInfo(Directory.GetCurrentDirectory());
        var recorder = Path.Combine(root.FullName, "SSMPTestRecorder");
        if (!Directory.Exists(recorder)) {
            Console.WriteLine("ok   (recorder sources not found from here; source check skipped)");
            return;
        }

        var sources = Directory.GetFiles(recorder, "*.cs").ToDictionary(Path.GetFileName, File.ReadAllText);
        var forbidden = new[] {
            "CommandDispatcher", "AgentLink", "CaptureScreenshot", "ScreenCapture", "Process.Start", "Assembly.Load", "SetValue(", ".Invoke(",
            "LoadScene", "SaveGame", "LoadGame", "Harmony", "runInBackground", "targetFrameRate", "AudioListener", "timeScale", "isInvincible",
            "ReadAsStringAsync", "ReadAsStreamAsync", "ReadAsByteArrayAsync", "GetStringAsync", "File.ReadAll"
        };
        var found = sources.SelectMany(f => forbidden.Where(w => f.Value.Contains(w)).Select(w => $"{f.Key}: {w}")).ToList();
        Check(sources.Count >= 3 && found.Count == 0, "recorder sources have no command, save, screenshot, game changing or answer reading code " + string.Join("; ", found));
    }
}
