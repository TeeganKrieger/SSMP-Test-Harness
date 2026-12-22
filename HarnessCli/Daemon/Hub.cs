using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace HarnessCli.Daemon;

/// <summary>A command waiting to be picked up by (or executed on) a game instance.</summary>
public sealed class PendingCommand {
    public required string Id { get; init; }
    public required string Command { get; init; }
    public required JsonObject Args { get; init; }
    public required int TimeoutMs { get; init; }
    public TaskCompletionSource<JsonObject> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>One connected game process (identified by the plugin's processId).</summary>
public sealed class AgentSession {
    public required string SessionId { get; init; }
    public required string Instance { get; set; }
    /// <summary>SSMP's instance slot, once its ssmp_instance event arrived (names become deterministic).</summary>
    public int? Slot { get; set; }
    public required string ProcessId { get; init; }
    public required JsonObject Hello { get; init; }
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    public int ActivePolls;
    public Channel<PendingCommand> Queue { get; } = Channel.CreateUnbounded<PendingCommand>();
    public ConcurrentDictionary<string, PendingCommand> InFlight { get; } = new();
    public bool Closed { get; set; }

    public JsonObject Describe() => new() {
        ["instance"] = Instance,
        ["session"] = SessionId,
        ["processId"] = ProcessId,
        ["connectedAt"] = ConnectedAt.ToString("o"),
        ["lastSeen"] = LastSeen.ToString("o"),
        ["polling"] = ActivePolls > 0,
        ["ssmpSlot"] = Slot,
        ["inFlight"] = InFlight.Count,
        ["hello"] = Hello.DeepClone()
    };
}

public sealed class HubException(int status, string code, string message) : Exception(message) {
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// Core of the daemon: agent sessions (game instances), command routing, event storage and the optional local
/// SSMPServer process. Transport-agnostic; <see cref="DaemonServer"/> maps HTTP onto it.
/// </summary>
public sealed class Hub : IAsyncDisposable {
    public static readonly TimeSpan SessionExpiry = TimeSpan.FromSeconds(60);

    private readonly byte[] _token;
    private readonly ConcurrentDictionary<string, AgentSession> _sessions = new();
    private readonly ConcurrentDictionary<string, long> _lastEventSeqByProcess = new();
    private readonly object _helloLock = new();
    private readonly ConcurrentDictionary<string, DateTime> _evicted = new();
    private readonly ConcurrentDictionary<string, int> _slotByProcess = new();
    private readonly CancellationTokenSource _cts = new();

    public EventStore Events { get; } = new();
    public SsmpServerProcess SsmpServer { get; }

    /// <summary>PC launcher registry, command queues and kit files (separate token; see <see cref="LauncherHub"/>).</summary>
    public LauncherHub Launchers { get; }

    public Hub(string token, Func<string?>? launcherToken = null, string? kitDir = null, string? scriptPath = null, Action<string>? log = null) {
        _token = Encoding.UTF8.GetBytes(token);
        Launchers = new LauncherHub(launcherToken ?? LauncherTokenStore.Current, () => token, kitDir, scriptPath, log ?? (_ => { }));
        SsmpServer = new SsmpServerProcess(Events);
        _ = SweepLoop(_cts.Token);
    }

    public bool CheckToken(string? presented) {
        if (string.IsNullOrEmpty(presented)) return false;
        var bytes = Encoding.UTF8.GetBytes(presented.Trim());
        return CryptographicOperations.FixedTimeEquals(bytes, _token);
    }

    // Agent side --------------------------------------------------------------------------------------------------------

    public JsonObject Hello(JsonObject body) {
        var requested = ((string?) body["instance"])?.Trim();
        var processId = ((string?) body["processId"])?.Trim();
        if (string.IsNullOrEmpty(requested) || string.IsNullOrEmpty(processId)) {
            throw new HubException(400, "bad_request", "hello needs 'instance' and 'processId'");
        }

        lock (_helloLock) {
            // A re-hello from the same process replaces its old session (e.g. after a network blip).
            foreach (var old in _sessions.Values.Where(s => s.ProcessId == processId).ToList()) {
                CloseSession(old, "replaced by new session of the same process");
            }

            // Sessions of other processes that use the requested name: replace the stale ones (crashed/restarted game
            // that never said goodbye) and, for the same machine, also one that still looks alive (typically a
            // ghost long-poll of a process that just died). Only genuinely concurrent live processes get a "-2" name.
            var machine = (string?) body["machine"];
            var replaced = new List<string>();
            var evictedRecently = _evicted.TryGetValue(processId, out var evictedAt) &&
                                  DateTime.UtcNow - evictedAt < TimeSpan.FromMinutes(2);
            foreach (var old in _sessions.Values
                         .Where(s => string.Equals(s.Instance, requested, StringComparison.OrdinalIgnoreCase)).ToList()) {
                var stale = IsStale(old);
                var sameMachine = machine != null && string.Equals((string?) old.Hello["machine"], machine,
                    StringComparison.OrdinalIgnoreCase);
                // evictedRecently: this process was itself pushed out by a same-machine replacement while it was alive,
                // so two live processes share the name; do not evict back (that would ping-pong).
                // A live session whose name comes from its SSMP instance slot is a concurrent instance on the same PC
                // (two game instances, one profile), not a ghost: never evict it on same-machine grounds.
                var slotBacked = old.Slot.HasValue;
                if (stale || (sameMachine && !evictedRecently && !slotBacked)) {
                    if (!stale) _evicted[old.ProcessId] = DateTime.UtcNow;
                    CloseSession(old, stale
                        ? "replaced by a new process with the same name (old session stale)"
                        : "replaced by a new process with the same name on the same machine");
                    replaced.Add(old.ProcessId);
                }
            }

            // Another live process still uses this name → give this one a unique name.
            var name = requested;
            var n = 2;
            while (_sessions.Values.Any(s => string.Equals(s.Instance, name, StringComparison.OrdinalIgnoreCase))) {
                name = $"{requested}-{n++}";
            }

            var session = new AgentSession {
                SessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                Instance = name,
                ProcessId = processId,
                Hello = body
            };
            _sessions[session.SessionId] = session;
            if (_slotByProcess.TryGetValue(processId, out var knownSlot)) ApplySlot(session, knownSlot);
            Events.AddHarness("instance.connected", new JsonObject {
                ["instance"] = name, ["requested"] = requested, ["replacedProcesses"] = new JsonArray(
                    replaced.Select(r => (JsonNode?) JsonValue.Create(r)).ToArray()), ["hello"] = body.DeepClone()
            });
            return new JsonObject {
                ["session"] = session.SessionId,
                ["instance"] = name,
                ["lastEventSeq"] = _lastEventSeqByProcess.GetValueOrDefault(processId, 0)
            };
        }
    }

    private AgentSession RequireSession(string? sessionId) {
        if (sessionId == null || !_sessions.TryGetValue(sessionId, out var s) || s.Closed) {
            throw new HubException(404, "unknown_session", "Unknown or expired session; say hello again");
        }

        s.LastSeen = DateTime.UtcNow;
        return s;
    }

    /// <summary>Long-poll: returns queued commands, waiting up to <paramref name="wait"/> for the first one.</summary>
    public async Task<JsonObject> Poll(string? sessionId, TimeSpan wait, CancellationToken ct) {
        var session = RequireSession(sessionId);
        Interlocked.Increment(ref session.ActivePolls);
        try {
            var commands = new JsonArray();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeout.CancelAfter(wait);
            try {
                if (await session.Queue.Reader.WaitToReadAsync(timeout.Token)) {
                    while (session.Queue.Reader.TryRead(out var cmd)) {
                        if (cmd.Completion.Task.IsCompleted) continue; // timed out while queued
                        session.InFlight[cmd.Id] = cmd;
                        commands.Add(new JsonObject {
                            ["id"] = cmd.Id,
                            ["command"] = cmd.Command,
                            ["args"] = cmd.Args.DeepClone(),
                            ["timeoutMs"] = cmd.TimeoutMs
                        });
                    }
                }
            } catch (OperationCanceledException) {
                // poll window elapsed
            }

            // The name can change after hello (SSMP instance slot); tell the plugin.
            return new JsonObject { ["commands"] = commands, ["instance"] = session.Instance };
        } finally {
            Interlocked.Decrement(ref session.ActivePolls);
            session.LastSeen = DateTime.UtcNow;
        }
    }

    public void PostResults(string? sessionId, JsonObject body) {
        var session = RequireSession(sessionId);
        if (body["results"] is not JsonArray results) return;
        foreach (var r in results.OfType<JsonObject>()) {
            var id = (string?) r["id"];
            if (id != null && session.InFlight.TryRemove(id, out var cmd)) {
                cmd.Completion.TrySetResult((JsonObject) r.DeepClone());
            }
        }
    }

    /// <summary>Stores a plugin crash_report under &lt;report dir&gt;/crashes (listed by `harness crashes`).</summary>
    private static void SaveCrashReport(AgentSession session, JsonObject evt) {
        try {
            var dir = Path.Combine(Program.ReportDir(), "crashes");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{session.Instance}-{(string?) evt["name"] ?? "report"}.json");
            var doc = new JsonObject {
                ["instance"] = session.Instance, ["processId"] = session.ProcessId,
                ["machine"] = (string?) session.Hello["machine"], ["receivedAt"] = DateTime.UtcNow.ToString("o"),
                ["name"] = (string?) evt["name"], ["data"] = evt["data"]?.DeepClone()
            };
            File.WriteAllText(file, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} crash report from '{session.Instance}' saved: {file}");
        } catch (Exception e) {
            Console.Error.WriteLine($"could not save crash report: {e.Message}");
        }
    }

    public JsonObject PostEvents(string? sessionId, JsonObject body) {
        var session = RequireSession(sessionId);
        if (body["events"] is JsonArray events) {
            var last = _lastEventSeqByProcess.GetValueOrDefault(session.ProcessId, 0);
            foreach (var e in events.OfType<JsonObject>()) {
                var seq = (long?) e["seq"] ?? 0;
                if (seq != 0 && seq <= last) continue; // duplicate after a resend
                var stored = Events.Add(session.Instance, (JsonObject) e.DeepClone(), session.ProcessId);
                last = Math.Max(last, seq);
                if ((string?) stored["kind"] == "crash_report") SaveCrashReport(session, stored);
                if ((string?) stored["kind"] == "ssmp-test" && (string?) stored["name"] == "ssmp_instance" &&
                    stored["data"]?["slot"] is JsonValue slotValue && slotValue.TryGetValue<int>(out var slot)) {
                    lock (_helloLock) ApplySlot(session, slot);
                }
            }

            var upTo = (long?) body["upToSeq"] ?? last;
            _lastEventSeqByProcess[session.ProcessId] = Math.Max(last, upTo);
        }

        return new JsonObject { ["lastEventSeq"] = _lastEventSeqByProcess.GetValueOrDefault(session.ProcessId, 0) };
    }

    /// <summary>
    /// Event query. For a source that is a connected game instance, only events of its current process are returned
    /// unless <paramref name="allProcesses"/> (older processes that used the same name are history).
    /// </summary>
    public JsonObject QueryEvents(long since, int limit, string? source, string? kind, bool allProcesses, string? processId) {
        string? resolvedProcess = processId;
        if (resolvedProcess == null && !allProcesses && source != null && source != "*") resolvedProcess = CurrentProcessOf(source);
        var events = Events.Query(since, limit, resolvedProcess == null ? source : null, kind, resolvedProcess);
        return new JsonObject {
            ["events"] = new JsonArray(events.Select(e => (JsonNode) e).ToArray()),
            ["lastSeq"] = events.Count > 0 ? (long) events[^1]["seq"]! : since < 0 ? Events.LastSeq : since,
            ["order"] = since < 0 ? "newest (tail), ascending" : "oldest after since",
            ["latestSeq"] = Events.LastSeq,
            ["processId"] = resolvedProcess
        };
    }

    /// <summary>Process id of the live session with this instance name (for "current process" event queries).</summary>
    public string? CurrentProcessOf(string instance) => FindInstance(instance)?.ProcessId;

    /// <summary>
    /// SSMP reported its instance slot: name the session "base" for slot 0 and "base-(slot+1)" otherwise, so names
    /// are stable across restarts. A live holder of that name without the same claim is moved to a free name first.
    /// </summary>
    private void ApplySlot(AgentSession session, int slot) {
        _slotByProcess[session.ProcessId] = slot;
        session.Slot = slot;
        var requested = ((string?) session.Hello["instance"])?.Trim();
        if (string.IsNullOrEmpty(requested) || slot < 0) return;
        // Names given by the PC launcher are explicit (one per process): keep them as they are
        if (IsExplicitName(requested!)) return;
        var desired = slot == 0 ? requested! : $"{requested}-{slot + 1}";
        if (string.Equals(session.Instance, desired, StringComparison.OrdinalIgnoreCase)) return;

        var holder = _sessions.Values.FirstOrDefault(x => x != session && !x.Closed &&
                                                         string.Equals(x.Instance, desired, StringComparison.OrdinalIgnoreCase));
        if (holder != null) {
            if (IsStale(holder)) {
                CloseSession(holder, "replaced by the process owning SSMP instance slot " + slot);
            } else if (holder.Slot == slot && _evicted.TryGetValue(session.ProcessId, out var at) &&
                       DateTime.UtcNow - at < TimeSpan.FromMinutes(2)) {
                // This process was itself superseded recently: do not take the slot back (no ping-pong).
                Events.AddHarness("instance.slotConflict", new JsonObject {
                    ["instance"] = session.Instance, ["wanted"] = desired, ["slot"] = slot, ["holder"] = holder.ProcessId,
                    ["resolution"] = "kept the holder (this process was superseded before)"
                });
                return;
            } else if (holder.Slot == slot) {
                // SSMP hands a slot to one running game at a time, so a newer process announcing the same slot means
                // the holder is gone (crashed/killed without goodbye; its long-poll may not have timed out yet).
                Events.AddHarness("instance.slotConflict", new JsonObject {
                    ["instance"] = session.Instance, ["wanted"] = desired, ["slot"] = slot, ["holder"] = holder.ProcessId,
                    ["resolution"] = "newer process wins"
                });
                _evicted[holder.ProcessId] = DateTime.UtcNow;
                CloseSession(holder, "superseded by a newer process announcing SSMP instance slot " + slot);
            } else {
                Rename(holder, FreeName(requested!, desired), "making room for SSMP instance slot " + slot);
            }
        }

        Rename(session, desired, "SSMP instance slot " + slot);
        RebalanceSlots();
    }

    /// <summary>
    /// A name that belongs to one process already and gets no slot suffix: one the PC launcher gave, or one that ends in
    /// a number. The launcher's names are only known once it checked in; after a daemon restart the games reconnect
    /// seconds earlier, and "pc-a-2" became "pc-a-2-2" (then "pc stop" asked nobody and killed the game).
    /// </summary>
    internal bool IsExplicitName(string requested) {
        if (Launchers.IsLauncherInstance(requested)) return true;
        var dash = requested.LastIndexOf('-');
        return dash > 0 && dash < requested.Length - 1 && requested.AsSpan(dash + 1).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>Give every slot-backed session its slot name if that name is free now (after renames/closes).</summary>
    private void RebalanceSlots() {
        for (var pass = 0; pass < 4; pass++) {
            var changed = false;
            foreach (var x in _sessions.Values.Where(v => !v.Closed && v.Slot.HasValue).ToList()) {
                var requested = ((string?) x.Hello["instance"])?.Trim();
                if (string.IsNullOrEmpty(requested) || IsExplicitName(requested!)) continue;
                var desired = x.Slot == 0 ? requested! : $"{requested}-{x.Slot + 1}";
                if (string.Equals(x.Instance, desired, StringComparison.OrdinalIgnoreCase)) continue;
                if (_sessions.Values.Any(v => v != x && !v.Closed &&
                                              string.Equals(v.Instance, desired, StringComparison.OrdinalIgnoreCase))) continue;
                Rename(x, desired, "SSMP instance slot " + x.Slot);
                changed = true;
            }

            if (!changed) return;
        }
    }

    private string FreeName(string requested, string avoid) {
        for (var n = 2; ; n++) {
            var name = $"{requested}-{n}";
            if (string.Equals(name, avoid, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_sessions.Values.Any(x => !x.Closed && string.Equals(x.Instance, name, StringComparison.OrdinalIgnoreCase))) {
                return name;
            }
        }
    }

    private void Rename(AgentSession s, string name, string reason) {
        var old = s.Instance;
        s.Instance = name;
        Events.AddHarness("instance.renamed", new JsonObject {
            ["from"] = old, ["to"] = name, ["processId"] = s.ProcessId, ["slot"] = s.Slot, ["reason"] = reason
        });
    }

    // Client (API) side -----------------------------------------------------------------------------------------------

    public JsonArray Instances() =>
        new(_sessions.Values.Where(s => !s.Closed).OrderBy(s => s.Instance).Select(s => (JsonNode) s.Describe())
            .ToArray());

    public AgentSession? FindInstance(string name) =>
        _sessions.Values.FirstOrDefault(s =>
            !s.Closed && string.Equals(s.Instance, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Daemon-side switch (env HARNESS_ALLOW_DEFAULT_SAVES=1, default off): only then is an agent's allowDefaultSaves arg passed on.</summary>
    public static bool AllowDefaultSaves { get; } =
        Environment.GetEnvironmentVariable("HARNESS_ALLOW_DEFAULT_SAVES") is "1" or "true" or "yes";

    /// <summary>Asked before a command is sent (instance, command): a non-null response refuses it (save alert).</summary>
    public Func<string, string, Task<JsonObject?>>? Guard { get; set; }

    /// <summary>Called after a command got its response (instance, command).</summary>
    public Func<string, string, Task>? After { get; set; }

    /// <summary>Sends a command and waits for the response. Always returns {ok, result|error, durationMs}.</summary>
    public async Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs,
        CancellationToken ct = default) {
        var started = DateTime.UtcNow;
        var session = FindInstance(instance);
        if (session == null) {
            return Error("instance_not_connected",
                $"No game instance named '{instance}' is connected (connected: {string.Join(", ", _sessions.Values.Where(s => !s.Closed).Select(s => s.Instance))})");
        }

        if (Guard != null && await Guard(session.Instance, command) is { } refusal) return refusal;

        if (!AllowDefaultSaves && args != null && args.ContainsKey("allowDefaultSaves")) {
            args = (JsonObject) args.DeepClone();
            args.Remove("allowDefaultSaves"); // the plugin guard (default_saves_protected) then cannot be overridden by an agent
        }

        var cmd = new PendingCommand {
            Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            Command = command,
            Args = args ?? new JsonObject(),
            TimeoutMs = timeoutMs
        };
        await session.Queue.Writer.WriteAsync(cmd, ct);

        // Allow for the poll round-trip on top of the in-game timeout.
        var overall = TimeSpan.FromMilliseconds(timeoutMs) + TimeSpan.FromSeconds(35);
        var done = await Task.WhenAny(cmd.Completion.Task, Task.Delay(overall, ct));
        JsonObject response;
        if (done == cmd.Completion.Task) {
            response = cmd.Completion.Task.Result;
        } else {
            cmd.Completion.TrySetResult(Error("timeout", $"No response from '{instance}' within {overall.TotalSeconds:0}s"));
            session.InFlight.TryRemove(cmd.Id, out _);
            response = cmd.Completion.Task.Result;
        }

        response.Remove("id");
        response["instance"] = session.Instance;
        response["roundTripMs"] = (int) (DateTime.UtcNow - started).TotalMilliseconds;
        if (After != null) await After(session.Instance, command);
        return response;
    }

    public static JsonObject Error(string code, string message) => new() {
        ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    // Housekeeping -----------------------------------------------------------------------------------------------------

    /// <summary>A session counts as stale when no poll is open and it has not been seen for a few seconds (a live
    /// plugin re-polls immediately), or when it has not been seen for over two poll intervals at all.</summary>
    private static bool IsStale(AgentSession s) {
        var idle = DateTime.UtcNow - s.LastSeen;
        return (s.ActivePolls == 0 && idle > TimeSpan.FromSeconds(5)) || idle > TimeSpan.FromSeconds(55);
    }

    /// <summary>The plugin's process is quitting: drop its session right away.</summary>
    public JsonObject Goodbye(string? sessionId, JsonObject? body) {
        var s = sessionId != null && _sessions.TryGetValue(sessionId, out var found) ? found : null;
        var processId = (string?) body?["processId"];
        if (s == null && processId != null) s = _sessions.Values.FirstOrDefault(x => x.ProcessId == processId);
        if (s == null) return new JsonObject { ["ok"] = true, ["known"] = false };
        CloseSession(s, "goodbye (" + ((string?) body?["reason"] ?? "quit") + ")");
        return new JsonObject { ["ok"] = true, ["known"] = true, ["instance"] = s.Instance };
    }

    private void CloseSession(AgentSession s, string reason) {
        s.Closed = true;
        _sessions.TryRemove(s.SessionId, out _);
        s.Queue.Writer.TryComplete();
        foreach (var cmd in s.InFlight.Values) {
            cmd.Completion.TrySetResult(Error("instance_disconnected", $"Instance '{s.Instance}' disconnected: {reason}"));
        }

        while (s.Queue.Reader.TryRead(out var queued)) {
            queued.Completion.TrySetResult(Error("instance_disconnected", $"Instance '{s.Instance}' disconnected: {reason}"));
        }

        Events.AddHarness("instance.disconnected", new JsonObject { ["instance"] = s.Instance, ["reason"] = reason });
        lock (_helloLock) RebalanceSlots();
    }

    private async Task SweepLoop(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            } catch (OperationCanceledException) {
                return;
            }

            foreach (var s in _sessions.Values) {
                if (s.ActivePolls == 0 && DateTime.UtcNow - s.LastSeen > SessionExpiry) {
                    CloseSession(s, $"no poll for {SessionExpiry.TotalSeconds:0}s");
                }
            }
        }
    }

    public async ValueTask DisposeAsync() {
        _cts.Cancel();
        await SsmpServer.StopAsync();
    }
}
