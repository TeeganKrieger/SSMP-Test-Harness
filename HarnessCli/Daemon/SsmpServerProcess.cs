using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HarnessCli.Daemon;

/// <summary>
/// Optional: runs a standalone SSMPServer on this machine and turns its console output into events
/// (source "ssmp-server"). Game instances then connect to it over UDP (default 26960), which needs that port
/// open inbound on this machine.
///
/// SSMPServer reads console input with Console.ReadKey on a background thread, which throws (and aborts the
/// process) when stdin is redirected. It is therefore started inside a pseudo terminal via util-linux
/// `script -qfec "&lt;cmd&gt;" /dev/null`; our stdin pipe feeds the pty, so console commands still work.
/// The build output is copied to a private working directory first, because SSMPServer writes its settings,
/// key and certificate next to its own assembly.
/// </summary>
public sealed partial class SsmpServerProcess(EventStore events) {
    public const string Source = "ssmp-server";

    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("SSMP_SERVER_PATH") ??
        "/srv/workspace/repos/SSMP/SSMP/bin/Release/net9.0/SSMPServer.dll";

    private readonly object _lock = new();
    private Process? _process;
    private string? _commandLine;
    private string? _workDir;
    private int _port;
    private DateTime _startedAt;
    private TaskCompletionSource<bool>? _ready;
    private volatile string? _lastInput;

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiRegex();

    public bool Running {
        get {
            lock (_lock) return _process is { HasExited: false };
        }
    }

    public JsonObject Status() {
        lock (_lock) {
            return new JsonObject {
                ["running"] = _process is { HasExited: false },
                ["pid"] = _process is { HasExited: false } ? _process.Id : null,
                ["exitCode"] = _process is { HasExited: true } ? _process.ExitCode : null,
                ["port"] = _port,
                ["commandLine"] = _commandLine,
                ["workDir"] = _workDir,
                ["startedAt"] = _process != null ? _startedAt.ToString("o") : null,
                ["defaultPath"] = DefaultPath
            };
        }
    }

    public async Task<JsonObject> StartAsync(JsonObject args) {
        var path = (string?) args["path"] ?? DefaultPath;
        var port = (int?) args["port"] ?? 26960;
        var copy = (bool?) args["copy"] ?? true;
        var usePty = (bool?) args["pty"] ?? true;
        var readyTimeoutMs = (int?) args["readyTimeoutMs"] ?? 20000;

        if (!File.Exists(path)) {
            throw new HubException(400, "not_found",
                $"SSMPServer not found at '{path}'. Build it (dotnet build -c Release SSMPServer) or pass 'path' / set SSMP_SERVER_PATH.");
        }

        await StopAsync();

        var sourceDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var workDir = (string?) args["workDir"] ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ssmp-test-harness",
            "ssmpserver");
        string entry;
        if (copy) {
            Directory.CreateDirectory(workDir);
            foreach (var file in Directory.EnumerateFiles(sourceDir)) {
                var name = Path.GetFileName(file);
                // Keep settings/keys created by previous runs in the work dir; refresh binaries.
                if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(workDir, name))) continue;
                File.Copy(file, Path.Combine(workDir, name), true);
            }

            entry = Path.Combine(workDir, Path.GetFileName(path));
        } else {
            workDir = sourceDir;
            entry = Path.GetFullPath(path);
        }

        // SSMPServer's console settings carry the full synchronisation flag (needed for entity sync / health scaling).
        if (args["fullSync"] is JsonValue fullSyncValue && fullSyncValue.TryGetValue<bool>(out var fullSync)) {
            var settingsPath = Path.Combine(workDir, "consolesettings.json");
            var settings = File.Exists(settingsPath)
                ? JsonNode.Parse(await File.ReadAllTextAsync(settingsPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
            settings["Port"] = port;
            settings["FullSynchronisation"] = fullSync;
            await File.WriteAllTextAsync(settingsPath, settings.ToJsonString(Json.Pretty));
        }

        var inner = entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? $"dotnet {Quote(entry)} {port}"
            : $"{Quote(entry)} {port}";

        var psi = new ProcessStartInfo {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8
        };
        if (usePty) {
            psi.FileName = "script";
            psi.ArgumentList.Add("-qfec");
            psi.ArgumentList.Add(inner);
            psi.ArgumentList.Add("/dev/null");
        } else {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(inner);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) => OnLine(e.Data, "stdout");
        process.ErrorDataReceived += (_, e) => OnLine(e.Data, "stderr");
        process.Exited += (_, _) => {
            int? code = null;
            try {
                code = process.ExitCode;
            } catch {
                // ignored
            }

            events.Add(Source, new JsonObject { ["kind"] = "state", ["name"] = "ssmp-server.exited", ["data"] = new JsonObject { ["exitCode"] = code } });
            ready.TrySetResult(false);
        };

        lock (_lock) {
            _process = process;
            _commandLine = usePty ? $"script -qfec \"{inner}\" /dev/null" : inner;
            _workDir = workDir;
            _port = port;
            _startedAt = DateTime.UtcNow;
            _ready = ready;
        }

        if (!process.Start()) throw new HubException(500, "start_failed", "Could not start SSMPServer");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        events.Add(Source, new JsonObject { ["kind"] = "state", ["name"] = "ssmp-server.started", ["data"] = Status() });

        var waitReady = (bool?) args["waitReady"] ?? true;
        if (waitReady) {
            var completed = await Task.WhenAny(ready.Task, Task.Delay(readyTimeoutMs));
            if (completed != ready.Task || !ready.Task.Result) {
                var status = Status();
                status["ready"] = false;
                status["error"] = process.HasExited
                    ? "SSMPServer exited during startup (see ssmp-server events)"
                    : $"SSMPServer did not report 'Starting NetServer' within {readyTimeoutMs}ms";
                return status;
            }
        }

        var result = Status();
        result["ready"] = waitReady ? true : null;
        return result;
    }

    private static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private void OnLine(string? raw, string stream) {
        if (raw == null) return;
        var line = AnsiRegex().Replace(raw, "").Replace("\r", "").TrimEnd();
        // The pty echoes typed characters; skip blank/echo noise.
        if (line.Length == 0) return;
        var evt = EventStore.FromLogLine(line);
        evt["stream"] = stream;
        // SSMPServer redraws the input line on every keystroke; the pty shows that as partial-command lines.
        var lastInput = _lastInput;
        if (lastInput != null && lastInput.StartsWith(line, StringComparison.Ordinal)) evt["kind"] = "echo";
        var level = LevelRegex().Match(line);
        if (level.Success) evt["level"] = level.Groups[1].Value;
        events.Add(Source, evt);
        if (line.Contains("Starting NetServer", StringComparison.OrdinalIgnoreCase)) {
            TaskCompletionSource<bool>? r;
            lock (_lock) r = _ready;
            r?.TrySetResult(true);
        }
    }

    [GeneratedRegex(@"^\[(INFO|WARN|ERROR|DEBUG|FINE|MESSAGE)\]", RegexOptions.IgnoreCase)]
    private static partial Regex LevelRegex();

    /// <summary>
    /// Types a console command into SSMPServer. The console prepends "/" itself (Launcher: "/" + input), so a
    /// leading slash is stripped: "list", "/list" and "exit" all work.
    /// </summary>
    public async Task<JsonObject> InputAsync(string line) {
        Process? p;
        lock (_lock) p = _process;
        if (p == null || p.HasExited) throw new HubException(409, "not_running", "SSMPServer is not running");
        line = line.Trim();
        if (line.StartsWith('/')) line = line[1..];
        _lastInput = line;
        // Through the pty, Enter is a carriage return.
        await p.StandardInput.WriteAsync(line + "\r");
        await p.StandardInput.FlushAsync();
        events.Add(Source, new JsonObject { ["kind"] = "input", ["message"] = line });
        return new JsonObject { ["sent"] = line };
    }

    public async Task<JsonObject> StopAsync(int graceMs = 4000) {
        Process? p;
        lock (_lock) p = _process;
        if (p == null) return Status();
        if (!p.HasExited) {
            try {
                _lastInput = "exit";
                await p.StandardInput.WriteAsync("exit\r");
                await p.StandardInput.FlushAsync();
            } catch {
                // ignored
            }

            var exited = await Task.Run(() => p.WaitForExit(graceMs));
            if (!exited) {
                try {
                    p.Kill(entireProcessTree: true);
                    await p.WaitForExitAsync();
                } catch {
                    // ignored
                }
            }
        }

        var status = Status();
        lock (_lock) _process = null;
        return status;
    }
}
