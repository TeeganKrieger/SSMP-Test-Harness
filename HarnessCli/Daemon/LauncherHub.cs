using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace HarnessCli.Daemon;

/// <summary>
/// Launcher token storage: HARNESS_LAUNCHER_TOKEN, or ~/.config/ssmp-test-harness/launcher-token (0600). Separate from the plugin
/// token. The daemon never creates it (launcher endpoints stay disabled until `harness launcher-token` was run) and re-reads the
/// file (3 s cache), so rotating it needs no daemon restart.
/// </summary>
public static class LauncherTokenStore {
    public static string FilePath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "ssmp-test-harness", "launcher-token");

    private static string? _cached;
    private static DateTime _cachedAt;
    private static readonly object Lock = new();

    /// <summary>Current token or null when none is configured (launcher endpoints disabled).</summary>
    public static string? Current() {
        lock (Lock) {
            if (DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(3)) return _cached;
            _cachedAt = DateTime.UtcNow;
            _cached = Read();
            return _cached;
        }
    }

    private static string? Read() {
        var env = Environment.GetEnvironmentVariable("HARNESS_LAUNCHER_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        try {
            if (File.Exists(FilePath)) {
                var t = File.ReadAllText(FilePath).Trim();
                if (t.Length > 0) return t;
            }
        } catch {
            // unreadable: treated as not configured
        }

        return null;
    }

    public static string GetOrCreate(bool regenerate) {
        if (!regenerate) {
            var existing = Read();
            if (existing != null) return existing;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, token + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        lock (Lock) _cachedAt = DateTime.MinValue;
        return token;
    }
}

/// <summary>A command for the PC launcher. Only the fixed action set is ever queued; all fields are validated at enqueue.</summary>
public sealed class LauncherCommand {
    public required string Id { get; init; }
    public required string PcId { get; init; }
    public required string Action { get; init; }
    public string Instance { get; init; } = "-";
    public int Grace { get; init; }
    public int Stagger { get; init; }
    public string Kit { get; init; } = "-";
    public string Sha256 { get; init; } = "-";
    public long Size { get; init; }
    public string Profile { get; init; } = "-";
    public DateTime Created { get; } = DateTime.UtcNow;
    public DateTime? SentAt { get; set; }
    public DateTime? DoneAt { get; set; }
    /// <summary>queued, sent, done, failed, expired.</summary>
    public string Status { get; set; } = "queued";
    public bool? Ok { get; set; }
    public string? Message { get; set; }
    public JsonNode? Data { get; set; }
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string WireLine() =>
        $"CMD {Id} {Action} {Instance} {(Grace > 0 ? Grace : "-")} {(Stagger > 0 ? Stagger : "-")} {Kit} {Sha256} {(Size > 0 ? Size : "-")} {Profile}";

    public JsonObject Describe() => new() {
        ["id"] = Id, ["pc"] = PcId, ["action"] = Action, ["instance"] = Instance == "-" ? null : Instance,
        ["kit"] = Kit == "-" ? null : Kit, ["profile"] = Profile == "-" ? null : Profile, ["status"] = Status, ["ok"] = Ok, ["message"] = Message,
        ["data"] = Data?.DeepClone(), ["created"] = Created.ToString("o"), ["done"] = DoneAt?.ToString("o")
    };
}

public sealed class LauncherEntry {
    public required string PcId { get; init; }
    public DateTime FirstSeen { get; } = DateTime.UtcNow;
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    public string? Version { get; set; }
    public string? Machine { get; set; }
    public JsonObject? Status { get; set; }
    public DateTime? StatusAt { get; set; }
    public int ActivePolls;
    public bool Announced;
    public Channel<LauncherCommand> Queue { get; } = Channel.CreateUnbounded<LauncherCommand>();
    public ConcurrentDictionary<string, LauncherCommand> InFlight { get; } = new();
}

public sealed record KitInfo(string Name, string Path, string Sha256, long Size, DateTime Modified);

/// <summary>
/// Registry of PC launchers (one per PC id), their command queues and the kit/script files they may download. Everything a
/// launcher can ask for or be told is allowlisted: a fixed action set, validated instance names, kit files only from the dist
/// dir with a strict name pattern. No path or command text from either side is ever passed through.
/// </summary>
public sealed class LauncherHub {
    public static readonly string[] Actions = ["start", "stop", "kill", "deploy", "status", "self-update", "capture-launch"];
    public static readonly Regex PcIdRe = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,31}\z", RegexOptions.Compiled);
    public static readonly Regex InstanceRe = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,31}\z", RegexOptions.Compiled);
    public static readonly Regex KitRe = new(@"\Assmp-test-kit-([0-9a-f]+-[0-9a-f]+|latest)\.zip\z", RegexOptions.Compiled);
    private static readonly Regex ConcreteKitRe = new(@"\Assmp-test-kit-[0-9a-f]+-[0-9a-f]+\.zip\z", RegexOptions.Compiled);
    private static readonly Regex ScriptVersionRe = new(@"^SCRIPT_VERSION=""([0-9A-Za-z._-]+)""", RegexOptions.Multiline | RegexOptions.Compiled);

    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan CommandTtl = TimeSpan.FromMinutes(15);

    private readonly Func<string?> _token;
    private readonly Func<string?> _pluginToken;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, LauncherEntry> _launchers = new();
    private readonly ConcurrentDictionary<string, LauncherCommand> _commands = new();
    private readonly ConcurrentDictionary<string, (long size, DateTime mtime, string sha)> _shaCache = new();

    public string KitDir { get; }
    public string ScriptPath { get; }

    public LauncherHub(Func<string?> token, Func<string?> pluginToken, string? kitDir, string? scriptPath, Action<string> log) {
        _token = token;
        _pluginToken = pluginToken;
        _log = log;
        KitDir = kitDir ?? Environment.GetEnvironmentVariable("HARNESS_KIT_DIR") ?? DefaultKitDir();
        ScriptPath = scriptPath ?? Environment.GetEnvironmentVariable("HARNESS_LAUNCHER_SCRIPT") ??
                     Path.Combine(AppContext.BaseDirectory, "pc", "ssmp-launcher.sh");
    }

    private static string DefaultKitDir() {
        var guess = "/srv/workspace/repos/SSMP/dist";
        return guess;
    }

    // Auth --------------------------------------------------------------------------------------------------------------

    public bool Enabled => !string.IsNullOrEmpty(_token());

    public void RequireAuth(string? presented) {
        var token = _token();
        if (string.IsNullOrEmpty(token)) throw new HubException(503, "launcher_disabled", "No launcher token configured on the server (run 'harness launcher-token')");
        // The plugin token must never double as a launcher token (nor the reverse): refuse a misconfigured identical pair.
        if (_pluginToken() == token) throw new HubException(503, "launcher_disabled", "Launcher token equals the plugin token; generate a separate one");
        if (string.IsNullOrEmpty(presented) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented.Trim()), Encoding.UTF8.GetBytes(token))) {
            throw new HubException(401, "unauthorized", "Missing or wrong X-Launcher-Token");
        }
    }

    public static string ValidatePc(string? pc) {
        if (pc == null || !PcIdRe.IsMatch(pc)) throw new HubException(400, "bad_request", "Missing or invalid 'pc' (letters, digits, . _ -, max 32)");
        return pc;
    }

    // Launcher side -----------------------------------------------------------------------------------------------------

    private LauncherEntry Touch(string pc, string? version, string? machine) {
        var e = _launchers.GetOrAdd(pc, id => new LauncherEntry { PcId = id });
        var wasOffline = !e.Announced || DateTime.UtcNow - e.LastSeen > OnlineWindow;
        e.LastSeen = DateTime.UtcNow;
        if (version != null && ValidToken(version)) e.Version = version;
        if (machine != null && ValidToken(machine)) e.Machine = machine;
        if (wasOffline) {
            e.Announced = true;
            _log($"launcher '{pc}' online (version {e.Version ?? "?"}, machine {e.Machine ?? "?"})");
        }

        return e;
    }

    private static bool ValidToken(string s) => s.Length <= 64 && Regex.IsMatch(s, @"\A[A-Za-z0-9._-]+\z");

    /// <summary>Long-poll. Returns the text body: "OK scriptVersion=X" then one CMD line per command (see <see cref="LauncherCommand.WireLine"/>).</summary>
    public async Task<string> Poll(string pc, TimeSpan wait, string? version, string? machine, CancellationToken ct) {
        var e = Touch(pc, version, machine);
        Interlocked.Increment(ref e.ActivePolls);
        try {
            var sb = new StringBuilder();
            sb.Append("OK scriptVersion=").Append(ScriptVersion() ?? "unknown").Append('\n');
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wait);
            try {
                if (await e.Queue.Reader.WaitToReadAsync(cts.Token)) {
                    while (e.Queue.Reader.TryRead(out var cmd)) {
                        if (cmd.Status != "queued") continue;
                        if (DateTime.UtcNow - cmd.Created > CommandTtl) {
                            Finish(cmd, "expired", false, "expired in the queue (launcher was not polling)", null);
                            continue;
                        }

                        cmd.Status = "sent";
                        cmd.SentAt = DateTime.UtcNow;
                        e.InFlight[cmd.Id] = cmd;
                        sb.Append(cmd.WireLine()).Append('\n');
                    }
                }
            } catch (OperationCanceledException) {
                // poll window elapsed
            }

            return sb.ToString();
        } finally {
            Interlocked.Decrement(ref e.ActivePolls);
            e.LastSeen = DateTime.UtcNow;
        }
    }

    private static void Finish(LauncherCommand cmd, string status, bool ok, string? message, JsonNode? data) {
        if (cmd.Status is "done" or "failed" or "expired") return;
        cmd.Status = status;
        cmd.Ok = ok;
        cmd.Message = message;
        cmd.Data = data;
        cmd.DoneAt = DateTime.UtcNow;
        cmd.Completion.TrySetResult();
    }

    public void PostResult(string pc, JsonObject body) {
        var e = Touch(pc, null, null);
        if (body["status"] is JsonObject st) SetStatus(e, st);
        var id = (string?) body["id"];
        if (id == null || !_commands.TryGetValue(id, out var cmd) || cmd.PcId != pc) {
            throw new HubException(404, "unknown_command", "Unknown command id for this launcher");
        }

        e.InFlight.TryRemove(id, out _);
        var ok = (bool?) body["ok"] == true;
        var msg = (string?) body["message"];
        if (msg is { Length: > 4000 }) msg = msg[..4000];
        Finish(cmd, ok ? "done" : "failed", ok, msg, body["data"]?.DeepClone());
        Prune();
    }

    public void PostStatus(string pc, JsonObject body) {
        var e = Touch(pc, null, null);
        SetStatus(e, body);
    }

    /// <summary>
    /// Whether a launcher manages an instance of this exact name (it starts it with --harness-instance=name). Such names
    /// are explicit and must not get the SSMP instance slot suffix.
    /// </summary>
    public bool IsLauncherInstance(string name) {
        foreach (var e in _launchers.Values) {
            if (e.Status?["instances"] is not JsonArray arr) continue;
            foreach (var item in arr) {
                var n = item is JsonObject o ? (string?) o["name"] : item is JsonValue ? (string?) item : null;
                if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        return false;
    }

    private static void SetStatus(LauncherEntry e, JsonObject status) {
        e.Status = (JsonObject) status.DeepClone();
        e.StatusAt = DateTime.UtcNow;
        if ((string?) status["version"] is { } v && ValidToken(v)) e.Version = v;
        if ((string?) status["machine"] is { } m && ValidToken(m)) e.Machine = m;
    }

    private void Prune() {
        if (_commands.Count < 500) return;
        foreach (var c in _commands.Values.Where(c => c.DoneAt != null && DateTime.UtcNow - c.DoneAt > TimeSpan.FromHours(1)).ToList()) {
            _commands.TryRemove(c.Id, out _);
        }
    }

    // CLI side (local /api) ---------------------------------------------------------------------------------------------

    public LauncherCommand Enqueue(string pc, JsonObject body) {
        ValidatePc(pc);
        if (!_launchers.TryGetValue(pc, out var e)) {
            throw new HubException(404, "launcher_unknown", $"No launcher '{pc}' has connected (known: {string.Join(", ", _launchers.Keys.OrderBy(k => k))})");
        }

        var action = (string?) body["action"];
        if (action == null || !Actions.Contains(action)) {
            throw new HubException(400, "bad_request", $"Unknown action '{action}' (allowed: {string.Join(", ", Actions)})");
        }

        var instance = (string?) body["instance"];
        if (action is "start" or "stop" or "kill") {
            if (instance == null || !(instance == "all" || InstanceRe.IsMatch(instance))) {
                throw new HubException(400, "bad_request", "'instance' must be an instance name or 'all'");
            }
        } else {
            instance = null;
        }

        var profile = "-";
        if (action == "deploy") {
            profile = (string?) body["profile"] ?? "all";
            if (!(profile == "all" || InstanceRe.IsMatch(profile))) throw new HubException(400, "bad_request", "'profile' must be a profile name or 'all'");
        }

        var kit = "-";
        var sha = "-";
        long size = 0;
        if (action == "deploy") {
            var info = ResolveKit((string?) body["kit"] ?? "latest");
            kit = info.Name;
            sha = info.Sha256;
            size = info.Size;
        } else if (action == "self-update") {
            var script = ScriptInfo() ?? throw new HubException(404, "no_script", "The daemon has no launcher script to offer");
            kit = "ssmp-launcher.sh";
            sha = script.sha;
            size = script.size;
        }

        var cmd = new LauncherCommand {
            Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            PcId = pc, Action = action, Instance = instance ?? "-",
            Grace = Math.Clamp((int?) body["grace"] ?? 0, 0, 600),
            Stagger = Math.Clamp((int?) body["stagger"] ?? 0, 0, 300),
            Kit = kit, Sha256 = sha, Size = size, Profile = profile
        };
        _commands[cmd.Id] = cmd;
        e.Queue.Writer.TryWrite(cmd);
        return cmd;
    }

    public async Task<LauncherCommand> WaitFor(string pc, string id, TimeSpan wait) {
        if (!_commands.TryGetValue(id, out var cmd) || cmd.PcId != pc) throw new HubException(404, "unknown_command", "Unknown command id");
        if (wait > TimeSpan.Zero) await Task.WhenAny(cmd.Completion.Task, Task.Delay(wait));
        return cmd;
    }

    public JsonObject Describe() {
        var list = new JsonArray();
        foreach (var e in _launchers.Values.OrderBy(l => l.PcId)) {
            var age = DateTime.UtcNow - e.LastSeen;
            list.Add(new JsonObject {
                ["pc"] = e.PcId,
                ["online"] = e.ActivePolls > 0 || age < OnlineWindow,
                ["lastSeen"] = e.LastSeen.ToString("o"),
                ["ageSec"] = (int) age.TotalSeconds,
                ["version"] = e.Version,
                ["machine"] = e.Machine,
                ["status"] = e.Status?.DeepClone(),
                ["statusAt"] = e.StatusAt?.ToString("o"),
                ["queued"] = _commands.Values.Count(c => c.PcId == e.PcId && c.Status is "queued" or "sent")
            });
        }

        return new JsonObject {
            ["enabled"] = Enabled, ["launchers"] = list, ["scriptVersion"] = ScriptVersion(), ["kits"] = ListKits(), ["kitDir"] = KitDir
        };
    }

    // Files -------------------------------------------------------------------------------------------------------------

    private string Sha(string path) {
        var fi = new FileInfo(path);
        if (_shaCache.TryGetValue(path, out var c) && c.size == fi.Length && c.mtime == fi.LastWriteTimeUtc) return c.sha;
        using var fs = File.OpenRead(path);
        var sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        _shaCache[path] = (fi.Length, fi.LastWriteTimeUtc, sha);
        return sha;
    }

    /// <summary>Kit zips in the dist dir (names matching <see cref="KitRe"/> only); the `latest` link also names its target.</summary>
    public JsonArray ListKits() {
        var arr = new JsonArray();
        if (!Directory.Exists(KitDir)) return arr;
        foreach (var f in Directory.EnumerateFiles(KitDir, "ssmp-test-kit-*.zip").OrderBy(f => f)) {
            var name = Path.GetFileName(f);
            if (!KitRe.IsMatch(name)) continue;
            try {
                var info = ResolveKit(name);
                arr.Add(new JsonObject {
                    ["name"] = info.Name, ["requested"] = name, ["size"] = info.Size, ["sha256"] = info.Sha256,
                    ["modified"] = info.Modified.ToString("o"), ["latest"] = name.EndsWith("-latest.zip")
                });
            } catch (HubException) {
                // unreadable: skipped
            }
        }

        return arr;
    }

    /// <summary>Validates the name strictly and resolves `latest` (or latest.zip) to the concrete kit file it points to.</summary>
    public KitInfo ResolveKit(string requested) {
        var name = requested == "latest" ? "ssmp-test-kit-latest.zip" : requested;
        if (!KitRe.IsMatch(name)) throw new HubException(400, "bad_kit", "Kit name must be ssmp-test-kit-<hex>-<hex>.zip or latest");
        var path = Path.Combine(KitDir, name);
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new HubException(404, "kit_not_found", $"No such kit '{name}' in the kit dir");
        if (name.EndsWith("-latest.zip")) {
            // Prefer the concrete name: the link target if it is a kit in the same dir, else a kit with identical content.
            try {
                if (fi.ResolveLinkTarget(true) is FileInfo target && ConcreteKitRe.IsMatch(target.Name) &&
                    string.Equals(Path.GetFullPath(target.DirectoryName!), Path.GetFullPath(KitDir), StringComparison.Ordinal) && target.Exists) {
                    return new KitInfo(target.Name, target.FullName, Sha(target.FullName), target.Length, target.LastWriteTimeUtc);
                }
            } catch (IOException) {
                // fall through
            }

            var sha = Sha(path);
            foreach (var other in Directory.EnumerateFiles(KitDir, "ssmp-test-kit-*.zip")) {
                var on = Path.GetFileName(other);
                if (ConcreteKitRe.IsMatch(on) && new FileInfo(other).Length == fi.Length && Sha(other) == sha) {
                    return new KitInfo(on, other, sha, fi.Length, fi.LastWriteTimeUtc);
                }
            }
        }

        return new KitInfo(name, path, Sha(path), fi.Length, fi.LastWriteTimeUtc);
    }

    public (string path, string sha, long size)? ScriptInfo() {
        try {
            var fi = new FileInfo(ScriptPath);
            return fi.Exists ? (fi.FullName, Sha(fi.FullName), fi.Length) : null;
        } catch (IOException) {
            return null;
        }
    }

    public string? ScriptVersion() {
        try {
            if (!File.Exists(ScriptPath)) return null;
            using var sr = new StreamReader(ScriptPath);
            for (var i = 0; i < 80 && sr.ReadLine() is { } line; i++) {
                var m = ScriptVersionRe.Match(line);
                if (m.Success) return m.Groups[1].Value;
            }
        } catch (IOException) {
            // ignored
        }

        return null;
    }
}
