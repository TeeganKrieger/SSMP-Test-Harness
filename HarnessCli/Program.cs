using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Daemon;
using HarnessCli.Scenario;

namespace HarnessCli;

public static class Program {
    public const string Version = "0.1.0";
    public const string DefaultListen = "127.0.0.1:27960";

    private const string Usage = """
        harness — SSMP test harness daemon and client

        Usage:
          harness serve [--listen 127.0.0.1:27960] [--token T]
              Run the daemon. Game plugins connect to /agent/ (normally via nginx); agents use /api/ locally.
          harness run <scenario.json>... [--report FILE] [--instance role=name]... [--var key=value]...
                      [--daemon URL] [--no-daemon] [--verbose]
              Run scenarios. Uses the daemon if one is running, otherwise hosts the hub in-process.
              Exit code 0 = all passed, 1 = a scenario failed, 2 = usage/infrastructure error.
          harness call <instance> <command> [json-args] [--timeout MS] [--out FILE] [--daemon URL]
              Send one command to a game instance and print the JSON response (--out writes screenshot data).
          harness instances [--daemon URL]
          harness events [--source NAME] [--since SEQ] [--kind KIND] [--limit N] [--follow] [--daemon URL]
          harness ssmp-server start|stop|status|input [LINE] [--path DLL] [--port 26960] [--daemon URL]
          harness validate <scenario.json>...
          harness token [--regenerate]
              Print (creating if needed) the shared secret to put in the plugin config.

        Environment: HARNESS_TOKEN (overrides the token file), HARNESS_DAEMON (default http://127.0.0.1:27960),
                     HARNESS_LISTEN, SSMP_SERVER_PATH.
        """;

    public static async Task<int> Main(string[] argv) {
        if (argv.Length == 0 || argv[0] is "-h" or "--help" or "help") {
            Console.WriteLine(Usage);
            return argv.Length == 0 ? 2 : 0;
        }

        var args = new Args(argv.Skip(1));
        try {
            return argv[0] switch {
                "serve" => await Serve(args),
                "run" => await Run(args),
                "call" => await Call(args),
                "instances" => await Instances(args),
                "events" => await Events(args),
                "ssmp-server" => await SsmpServer(args),
                "validate" => Validate(args),
                "token" => TokenCommand(args),
                "--version" or "version" => PrintVersion(),
                _ => throw new UsageException($"Unknown command '{argv[0]}'")
            };
        } catch (UsageException e) {
            Console.Error.WriteLine($"error: {e.Message}\n");
            Console.Error.WriteLine(Usage);
            return 2;
        } catch (HubException e) {
            Console.Error.WriteLine($"error: {e.Code}: {e.Message}");
            return 2;
        } catch (HttpRequestException e) {
            Console.Error.WriteLine($"error: daemon unreachable: {e.Message}");
            return 2;
        } catch (Exception e) {
            Console.Error.WriteLine($"internal error: {e}");
            return 2;
        }
    }

    private static int PrintVersion() {
        Console.WriteLine(Version);
        return 0;
    }

    private static string DaemonUrl(Args a) =>
        a.Option("daemon") ?? Environment.GetEnvironmentVariable("HARNESS_DAEMON") ?? $"http://{DefaultListen}";

    private static string Listen(Args a) =>
        a.Option("listen") ?? Environment.GetEnvironmentVariable("HARNESS_LISTEN") ?? DefaultListen;

    /// <summary>Daemon if reachable, else an in-process hub (plugins reconnect to it within their backoff).</summary>
    private static async Task<IHarnessBackend> Backend(Args a, bool allowInProcess) {
        var url = DaemonUrl(a);
        if (!a.Flag("no-daemon") && await HttpBackend.IsAlive(url)) return new HttpBackend(url);
        if (!allowInProcess) throw new HubException(0, "no_daemon", $"No daemon reachable at {url} (start one with 'harness serve')");
        var listen = Listen(a);
        Console.Error.WriteLine($"(no daemon at {url}; hosting hub in-process on {listen})");
        return new InProcessBackend(TokenStore.Get(a.Option("token")), listen, msg => Console.Error.WriteLine($"[hub] {msg}"));
    }

    private static async Task<int> Serve(Args a) {
        var token = TokenStore.Get(a.Option("token"));
        await using var hub = new Hub(token);
        await using var server = new DaemonServer(hub, Listen(a), msg => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {msg}"));
        server.Start();
        Console.WriteLine($"harness daemon {Version} listening on {server.Prefix} (agents: /agent/, local API: /api/)");
        Console.WriteLine($"token file: {TokenStore.FilePath}");
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = true;
            done.TrySetResult();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
        await done.Task;
        Console.WriteLine("shutting down");
        return 0;
    }

    private static readonly JsonDocumentOptions ScenarioJson = new() {
        CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    private static JsonObject LoadScenario(string path) {
        var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: ScenarioJson);
        var scenario = node as JsonObject ?? throw new UsageException($"{path}: scenario must be a JSON object");
        foreach (var phase in new[] { "setup", "steps", "teardown" }) {
            if (scenario[phase] is JsonArray steps) scenario[phase] = ExpandIncludes(steps, path, 0);
        }

        return scenario;
    }

    /// <summary>
    /// Replaces {"include": "file.json"} entries with the steps of that file (a JSON array of steps, or an object
    /// with "steps"). Paths are relative to the including file.
    /// </summary>
    private static JsonArray ExpandIncludes(JsonArray steps, string file, int depth) {
        if (depth > 8) throw new UsageException($"{file}: includes nested too deeply");
        var result = new JsonArray();
        foreach (var step in steps) {
            if (step is JsonObject o && (string?) o["include"] is { } include) {
                var target = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, include);
                var included = JsonNode.Parse(File.ReadAllText(target), documentOptions: ScenarioJson);
                var inner = included as JsonArray ?? included?["steps"] as JsonArray ??
                            throw new UsageException($"{target}: include must be an array of steps or have 'steps'");
                foreach (var s in ExpandIncludes((JsonArray) inner.DeepClone(), target, depth + 1)) result.Add(s?.DeepClone());
            } else {
                result.Add(step?.DeepClone());
            }
        }

        return result;
    }

    private static int Validate(Args a) {
        if (a.Positional.Count == 0) throw new UsageException("validate needs at least one scenario file");
        var bad = 0;
        foreach (var file in a.Positional) {
            try {
                var problems = ScenarioRunner.Validate(LoadScenario(file));
                Console.WriteLine(problems.Count == 0 ? $"OK    {file}" : $"FAIL  {file}\n  - {string.Join("\n  - ", problems)}");
                if (problems.Count > 0) bad++;
            } catch (Exception e) when (e is JsonException or IOException) {
                Console.WriteLine($"FAIL  {file}\n  - {e.Message}");
                bad++;
            }
        }

        return bad == 0 ? 0 : 1;
    }

    private static async Task<int> Run(Args a) {
        if (a.Positional.Count == 0) throw new UsageException("run needs at least one scenario file");
        var scenarios = new List<(string file, JsonObject scenario)>();
        foreach (var file in a.Positional) {
            JsonObject s;
            try {
                s = LoadScenario(file);
            } catch (Exception e) when (e is JsonException or IOException) {
                Console.Error.WriteLine($"error: {file}: {e.Message}");
                return 2;
            }

            var problems = ScenarioRunner.Validate(s);
            if (problems.Count > 0) {
                Console.Error.WriteLine($"error: {file} is invalid:\n  - {string.Join("\n  - ", problems)}");
                return 2;
            }

            scenarios.Add((file, s));
        }

        var options = new RunOptions { Verbose = a.Flag("verbose") };
        foreach (var kv in a.Options("instance")) {
            var (k, v) = SplitKv(kv, "--instance");
            options.InstanceOverrides[k] = v;
        }

        foreach (var kv in a.Options("var")) {
            var (k, v) = SplitKv(kv, "--var");
            options.VarOverrides[k] = v;
        }

        await using var backend = await Backend(a, allowInProcess: true);
        var exit = 0;
        var reports = new JsonArray();
        foreach (var (file, scenario) in scenarios) {
            var reportPath = a.Option("report");
            if (reportPath == null || scenarios.Count > 1) {
                var stem = Path.GetFileNameWithoutExtension(file);
                var dir = reportPath != null ? Path.GetDirectoryName(Path.GetFullPath(reportPath))! : "reports";
                reportPath = Path.Combine(dir, $"{stem}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
            }

            options.ReportPath = reportPath;
            var runner = new ScenarioRunner(backend, scenario, file, options, Console.Out);
            var report = await runner.Run();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            await File.WriteAllTextAsync(reportPath, report.ToJsonString(Json.Pretty));
            Console.WriteLine($"Report:   {reportPath}\n");
            reports.Add(new JsonObject { ["scenario"] = report["scenario"]?.DeepClone(), ["result"] = report["result"]?.DeepClone(), ["report"] = reportPath });
            var result = (string?) report["result"];
            if (result == "error") exit = Math.Max(exit, 2);
            else if (result != "passed") exit = Math.Max(exit, 1);
        }

        if (scenarios.Count > 1) {
            Console.WriteLine("Summary:");
            foreach (var r in reports) Console.WriteLine($"  {((string?) r!["result"])?.ToUpperInvariant(),-7} {r["scenario"]}  ({r["report"]})");
        }

        return exit == 2 ? 2 : exit;
    }

    private static (string, string) SplitKv(string kv, string flag) {
        var idx = kv.IndexOf('=');
        if (idx <= 0) throw new UsageException($"{flag} expects key=value, got '{kv}'");
        return (kv[..idx], kv[(idx + 1)..]);
    }

    private static async Task<int> Call(Args a) {
        if (a.Positional.Count < 2) throw new UsageException("call needs <instance> <command> [json-args]");
        JsonObject? callArgs = null;
        if (a.Positional.Count > 2) {
            callArgs = JsonNode.Parse(a.Positional[2]) as JsonObject ?? throw new UsageException("json-args must be a JSON object");
        }

        var timeout = int.TryParse(a.Option("timeout"), out var t) ? t : 30000;
        await using var backend = await Backend(a, allowInProcess: true);
        if (backend is InProcessBackend) {
            // Give plugins time to find the freshly started hub.
            var wait = int.TryParse(a.Option("wait-instance"), out var w) ? w : 45000;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < wait &&
                   !(await backend.Instances()).Any(i => string.Equals((string?) i?["instance"], a.Positional[0], StringComparison.OrdinalIgnoreCase))) {
                await Task.Delay(500);
            }
        }

        var resp = await backend.Call(a.Positional[0], a.Positional[1], callArgs, timeout);
        var outFile = a.Option("out");
        if (outFile != null && resp["result"]?["data"] is JsonValue data && data.TryGetValue<string>(out var b64)) {
            await File.WriteAllBytesAsync(outFile, Convert.FromBase64String(b64));
            resp["result"]!["data"] = $"<written to {outFile}>";
        }

        Console.WriteLine(resp.ToJsonString(Json.Pretty));
        return (bool?) resp["ok"] == true ? 0 : 1;
    }

    private static async Task<int> Instances(Args a) {
        await using var backend = await Backend(a, allowInProcess: false);
        Console.WriteLine((await backend.Instances()).ToJsonString(Json.Pretty));
        return 0;
    }

    private static async Task<int> Events(Args a) {
        await using var backend = await Backend(a, allowInProcess: false);
        var since = long.TryParse(a.Option("since"), out var s) ? s : 0;
        var limit = int.TryParse(a.Option("limit"), out var l) ? l : 200;
        var follow = a.Flag("follow");
        do {
            var resp = await backend.Events(a.Option("source"), since, limit, a.Option("kind"));
            foreach (var e in (JsonArray) resp["events"]!) Console.WriteLine(e!.ToJsonString(Json.Compact));
            since = (long?) resp["lastSeq"] ?? since;
            if (follow) await Task.Delay(500);
        } while (follow);

        return 0;
    }

    private static async Task<int> SsmpServer(Args a) {
        var action = a.Positional.FirstOrDefault() ?? "status";
        await using var backend = await Backend(a, allowInProcess: false);
        var args = new JsonObject();
        if (a.Option("path") is { } p) args["path"] = p;
        if (int.TryParse(a.Option("port"), out var port)) args["port"] = port;
        if (action == "input") args["line"] = a.Positional.ElementAtOrDefault(1) ?? throw new UsageException("input needs a LINE");
        var resp = await backend.SsmpServer(action, args);
        Console.WriteLine(resp.ToJsonString(Json.Pretty));
        return 0;
    }

    private static int TokenCommand(Args a) {
        if (a.Flag("regenerate")) TokenStore.Regenerate();
        Console.WriteLine(TokenStore.Get(null));
        return 0;
    }
}

public sealed class UsageException(string message) : Exception(message);

/// <summary>Shared secret storage: HARNESS_TOKEN env, --token, or ~/.config/ssmp-test-harness/token (created 0600).</summary>
public static class TokenStore {
    public static string FilePath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "ssmp-test-harness", "token");

    public static string Get(string? explicitToken) {
        if (!string.IsNullOrWhiteSpace(explicitToken)) return explicitToken.Trim();
        var env = Environment.GetEnvironmentVariable("HARNESS_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        if (File.Exists(FilePath)) {
            var t = File.ReadAllText(FilePath).Trim();
            if (t.Length > 0) return t;
        }

        return Regenerate();
    }

    public static string Regenerate() {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, token + "\n");
        if (!OperatingSystem.IsWindows()) {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return token;
    }
}

/// <summary>Tiny argument parser: positionals, --key value, --key=value, repeated options, flags.</summary>
public sealed class Args {
    private static readonly HashSet<string> FlagNames = ["no-daemon", "verbose", "follow", "regenerate"];
    private readonly List<(string key, string? value)> _options = [];
    public List<string> Positional { get; } = [];

    public Args(IEnumerable<string> argv) {
        var list = argv.ToList();
        for (var i = 0; i < list.Count; i++) {
            var arg = list[i];
            if (!arg.StartsWith("--")) {
                Positional.Add(arg);
                continue;
            }

            var key = arg[2..];
            string? value = null;
            var eq = key.IndexOf('=');
            if (eq >= 0) {
                value = key[(eq + 1)..];
                key = key[..eq];
            } else if (!FlagNames.Contains(key)) {
                if (i + 1 >= list.Count) throw new UsageException($"--{key} needs a value");
                value = list[++i];
            }

            _options.Add((key, value));
        }
    }

    public string? Option(string key) => _options.LastOrDefault(o => o.key == key).value;
    public IEnumerable<string> Options(string key) => _options.Where(o => o.key == key && o.value != null).Select(o => o.value!);
    public bool Flag(string key) => _options.Any(o => o.key == key);
}
