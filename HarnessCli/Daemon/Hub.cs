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
    public required string Instance { get; init; }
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
    private readonly CancellationTokenSource _cts = new();

    public EventStore Events { get; } = new();
    public SsmpServerProcess SsmpServer { get; }

    public Hub(string token) {
        _token = Encoding.UTF8.GetBytes(token);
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
                if (stale || (sameMachine && !evictedRecently)) {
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

            return new JsonObject { ["commands"] = commands };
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

    public JsonObject PostEvents(string? sessionId, JsonObject body) {
        var session = RequireSession(sessionId);
        if (body["events"] is JsonArray events) {
            var last = _lastEventSeqByProcess.GetValueOrDefault(session.ProcessId, 0);
            foreach (var e in events.OfType<JsonObject>()) {
                var seq = (long?) e["seq"] ?? 0;
                if (seq != 0 && seq <= last) continue; // duplicate after a resend
                Events.Add(session.Instance, (JsonObject) e.DeepClone());
                last = Math.Max(last, seq);
            }

            var upTo = (long?) body["upToSeq"] ?? last;
            _lastEventSeqByProcess[session.ProcessId] = Math.Max(last, upTo);
        }

        return new JsonObject { ["lastEventSeq"] = _lastEventSeqByProcess.GetValueOrDefault(session.ProcessId, 0) };
    }

    // Client (API) side -----------------------------------------------------------------------------------------------

    public JsonArray Instances() =>
        new(_sessions.Values.Where(s => !s.Closed).OrderBy(s => s.Instance).Select(s => (JsonNode) s.Describe())
            .ToArray());

    public AgentSession? FindInstance(string name) =>
        _sessions.Values.FirstOrDefault(s =>
            !s.Closed && string.Equals(s.Instance, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Sends a command and waits for the response. Always returns {ok, result|error, durationMs}.</summary>
    public async Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs,
        CancellationToken ct = default) {
        var started = DateTime.UtcNow;
        var session = FindInstance(instance);
        if (session == null) {
            return Error("instance_not_connected",
                $"No game instance named '{instance}' is connected (connected: {string.Join(", ", _sessions.Values.Where(s => !s.Closed).Select(s => s.Instance))})");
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
