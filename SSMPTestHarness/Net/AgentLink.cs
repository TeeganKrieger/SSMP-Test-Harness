using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Net;

/// <summary>
/// Outbound link to the harness daemon: hello → long-poll for commands → post results; pushes events in batches.
/// Everything runs as coroutines on the Unity main thread; network I/O itself is asynchronous.
///
/// Protocol (all JSON, header X-Harness-Token on every request):
///   POST /agent/hello                  {instance, processId, ...}     → {session, instance, lastEventSeq}
///   GET  /agent/poll?session=S&amp;wait=25 → {commands:[{id, command, args, timeoutMs}]}  (held up to wait seconds)
///   POST /agent/result?session=S       {results:[{id, ok, result|error, durationMs}]}
///   POST /agent/events?session=S       {events:[{seq, time, kind, ...}]}            → {lastEventSeq}
/// 401 = bad token, 404/410 = unknown/expired session (plugin says hello again).
/// </summary>
internal sealed class AgentLink {
    private const int PollWaitSeconds = 25;
    private const int EventBatchSize = 200;
    private const float EventFlushInterval = 0.25f;

    private readonly MonoBehaviour _host;
    private readonly HarnessSettings _settings;
    private readonly CommandDispatcher _dispatcher;
    private readonly EventLog _events;
    private readonly ManualLogSource _logger;
    private readonly Func<JObject> _helloInfo;
    private readonly string _baseUrl;
    private readonly string _processId = Guid.NewGuid().ToString("N");
    private readonly List<JObject> _pendingResults = new();

    private IHttpTransport _transport;
    private string? _session;
    private long _sentEventSeq;
    private float _backoff = 1f;
    private string _lastErrorLogged = "";

    public string? Session => _session;
    public string InstanceName { get; private set; }
    private readonly string _requestedName;
    public string ProcessId => _processId;
    public string TransportName => _transport.Name;
    public bool Connected => _session != null;

    /// <summary>Number of command results not yet delivered to the daemon.</summary>
    public int PendingResults => _pendingResults.Count;

    private bool _goodbyeSent;

    /// <summary>
    /// Tell the daemon this process is going away so it drops the session immediately (instead of after the poll
    /// timeout). Best effort and blocking for at most <paramref name="maxSeconds"/>: used from Application.quitting,
    /// where coroutines no longer run, so it always goes through HttpClient.
    /// </summary>
    public void SendGoodbyeBlocking(float maxSeconds) {
        if (_goodbyeSent || _session == null) return;
        _goodbyeSent = true;
        try {
            var body = new JObject { ["session"] = _session, ["processId"] = _processId, ["reason"] = "quit" };
            var call = new DotNetHttpTransport().Send("POST",
                Url($"/agent/goodbye?session={Uri.EscapeDataString(_session)}"),
                body.ToString(Formatting.None), _settings.Token.Value.Trim(), Math.Max(1, (int) Math.Ceiling(maxSeconds)));
            var deadline = DateTime.UtcNow.AddSeconds(maxSeconds);
            while (!call.Done && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(20);
        } catch (Exception e) {
            _logger.LogDebug($"goodbye failed: {e.Message}");
        }
    }

    public AgentLink(
        MonoBehaviour host,
        HarnessSettings settings,
        CommandDispatcher dispatcher,
        EventLog events,
        ManualLogSource logger,
        Func<JObject> helloInfo
    ) {
        _host = host;
        _settings = settings;
        _dispatcher = dispatcher;
        _events = events;
        _logger = logger;
        _helloInfo = helloInfo;
        _baseUrl = settings.ServerUrl.Value.Trim().TrimEnd('/');
        InstanceName = _requestedName = settings.ResolveInstanceName();
        _transport = settings.Transport.Value == TransportMode.HttpClient
            ? new DotNetHttpTransport()
            : new UnityWebRequestTransport(host, settings.CertificateSha256.Value);
    }

    public void Start() {
        _host.StartCoroutine(MainLoop());
        _host.StartCoroutine(ResultLoop());
        _host.StartCoroutine(EventLoop());
    }

    private string Url(string path) => _baseUrl + path;

    private HttpCall Send(string method, string path, JToken? body, int timeoutSeconds) =>
        _transport.Send(method, Url(path), body?.ToString(Formatting.None), _settings.Token.Value.Trim(),
            timeoutSeconds);

    /// <summary>Switches to HttpClient if UnityWebRequest refuses plain http (Auto mode only).</summary>
    private bool MaybeSwitchTransport(HttpCall call) {
        if (_settings.Transport.Value != TransportMode.Auto || _transport is DotNetHttpTransport) return false;
        var err = call.Error ?? "";
        if (err.IndexOf("insecure", StringComparison.OrdinalIgnoreCase) < 0) return false;
        _logger.LogWarning("UnityWebRequest refused plain http (game player settings); switching to HttpClient");
        _transport = new DotNetHttpTransport();
        return true;
    }

    private void LogOnce(string message) {
        if (message == _lastErrorLogged) return;
        _lastErrorLogged = message;
        _logger.LogWarning(message);
    }

    private IEnumerator Backoff() {
        yield return new WaitForSecondsRealtime(_backoff);
        _backoff = Mathf.Min(_backoff * 2f, 30f);
    }

    private IEnumerator MainLoop() {
        while (true) {
            if (_session == null) {
                yield return Hello();
                if (_session == null) {
                    yield return Backoff();
                    continue;
                }
            }

            var call = Send("GET", $"/agent/poll?session={Uri.EscapeDataString(_session)}&wait={PollWaitSeconds}",
                null, PollWaitSeconds + 20);
            yield return call.Wait();

            if (call.StatusCode == 404 || call.StatusCode == 410 || call.StatusCode == 401) {
                LogOnce($"Harness session ended (HTTP {call.StatusCode}); reconnecting");
                _session = null;
                continue;
            }

            if (!call.Success) {
                LogOnce($"Harness poll failed: {call.Error ?? "HTTP " + call.StatusCode}");
                yield return Backoff();
                continue;
            }

            _backoff = 1f;
            HandlePollResponse(call.Text);
        }
        // ReSharper disable once IteratorNeverReturns
    }

    private IEnumerator Hello() {
        JObject body;
        try {
            body = _helloInfo();
        } catch (Exception e) {
            body = new JObject { ["helloInfoError"] = e.Message };
        }

        // Always the configured name: the daemon derives "-2"/slot names from it.
        body["instance"] = _requestedName;
        body["processId"] = _processId;
        body["lastLocalEventSeq"] = _events.LastSeq;

        var call = Send("POST", "/agent/hello", body, 20);
        yield return call.Wait();

        if (!call.Success && MaybeSwitchTransport(call)) {
            call = Send("POST", "/agent/hello", body, 20);
            yield return call.Wait();
        }

        if (call.StatusCode == 401 || call.StatusCode == 403) {
            LogOnce("Harness daemon rejected the token (check Token in the config)");
            yield break;
        }

        if (!call.Success) {
            LogOnce($"Could not reach harness daemon at {_baseUrl}: {call.Error ?? "HTTP " + call.StatusCode}");
            yield break;
        }

        try {
            var resp = JObject.Parse(call.Text);
            _session = resp.Value<string>("session");
            var assigned = resp.Value<string>("instance");
            if (!string.IsNullOrEmpty(assigned)) InstanceName = assigned!;
            // Resume pushing events after what the daemon already has from this process.
            var daemonHas = resp.Value<long?>("lastEventSeq") ?? 0;
            _sentEventSeq = Math.Min(daemonHas, _events.LastSeq);
            _backoff = 1f;
            _lastErrorLogged = "";
            _logger.LogInfo($"Connected to harness daemon {_baseUrl} as '{InstanceName}' via {_transport.Name}");
            _events.AddState("harness.connected", new JObject { ["instance"] = InstanceName, ["url"] = _baseUrl });
        } catch (Exception e) {
            LogOnce($"Invalid hello response from harness daemon: {e.Message}");
            _session = null;
        }
    }

    private void HandlePollResponse(string text) {
        JArray? commands;
        try {
            var parsed = JObject.Parse(text);
            commands = parsed["commands"] as JArray;
            // The daemon may rename the instance after hello (SSMP instance slot).
            if (parsed.Value<string>("instance") is { Length: > 0 } name && name != InstanceName) {
                _logger.LogInfo($"Harness instance name is now '{name}' (was '{InstanceName}')");
                InstanceName = name;
            }
        } catch (Exception e) {
            LogOnce($"Invalid poll response: {e.Message}");
            return;
        }

        if (commands == null) return;
        foreach (var c in commands) {
            if (c is not JObject cmd) continue;
            var id = cmd.Value<string>("id") ?? Guid.NewGuid().ToString("N");
            var name = cmd.Value<string>("command") ?? "";
            var args = cmd["args"] as JObject ?? new JObject();
            var timeoutMs = cmd.Value<int?>("timeoutMs") ?? 30000;
            var request = new CommandRequest(id, name, args, Mathf.Max(0.1f, timeoutMs / 1000f));
            try {
                _dispatcher.Execute(request, response => _pendingResults.Add(response));
            } catch (Exception e) {
                _pendingResults.Add(CommandDispatcher.ErrorResponse(request, "exception", e.Message));
            }
        }
    }

    private IEnumerator ResultLoop() {
        while (true) {
            if (_session == null || _pendingResults.Count == 0) {
                yield return null;
                continue;
            }

            var batch = new JArray();
            foreach (var r in _pendingResults) batch.Add(r);
            var count = _pendingResults.Count;

            var call = Send("POST", $"/agent/result?session={Uri.EscapeDataString(_session)}",
                new JObject { ["results"] = batch }, 60);
            yield return call.Wait();

            if (call.Success || call.StatusCode == 404 || call.StatusCode == 410) {
                // Delivered, or the session is gone (the daemon already failed those commands).
                _pendingResults.RemoveRange(0, Math.Min(count, _pendingResults.Count));
            } else {
                LogOnce($"Posting results failed: {call.Error ?? "HTTP " + call.StatusCode}");
                yield return new WaitForSecondsRealtime(1f);
            }
        }
        // ReSharper disable once IteratorNeverReturns
    }

    /// <summary>Collapses repeated messages before forwarding (see RepeatLimiter); counts shown in status.</summary>
    internal RepeatLimiter Limiter { get; } = new();

    /// <summary>Events dropped because a POST of a batch kept failing (e.g. a proxy rejecting its size).</summary>
    internal long DroppedEvents { get; private set; }

    private int _batchLimit = EventBatchSize;

    /// <summary>Highest local event seq the daemon has acknowledged.</summary>
    internal long SentEventSeq => _sentEventSeq;

    private bool ShouldPush(JObject evt) {
        var kind = evt.Value<string>("kind");
        if (kind != "log") return true; // ssmp-test, ssmp-test-invalid, state
        if (evt.Value<bool?>("harness") == true) return true;
        if (evt.Value<bool?>("debugMatch") == true) return true; // events/debug-log: SSMP Debug lines matching the runtime regex
        switch (_settings.PushLogs.Value) {
            case LogPushMode.All:
                return true;
            case LogPushMode.Warnings:
                var level = evt.Value<string>("level") ?? "";
                return level.Contains("Warning") || level.Contains("Error") || level.Contains("Fatal");
            default:
                return false;
        }
    }

    private IEnumerator EventLoop() {
        while (true) {
            yield return new WaitForSecondsRealtime(EventFlushInterval);
            if (_session == null || _events.LastSeq <= _sentEventSeq) continue;

            var events = _events.Since(_sentEventSeq, EventBatchSize * 5);
            if (events.Count == 0) continue;

            var batch = new JArray();
            long lastSeq = _sentEventSeq;
            var now = Time.realtimeSinceStartup;
            foreach (var e in events) {
                lastSeq = e.Value<long>("seq");
                // Test events (ssmp-test, state) are never collapsed: scenarios wait for them individually.
                var kind = e.Value<string>("kind") ?? "";
                if (ShouldPush(e) && (kind is not ("log" or "chat") || e.Value<bool?>("debugMatch") == true ||
                                      Limiter.Allow(kind, e.Value<string>("name"), e.Value<string>("message"), now))) {
                    batch.Add(e);
                }

                if (batch.Count >= _batchLimit) break;
            }

            // Ended windows with suppressed repeats: one summary event each ("<message> ×N").
            foreach (var (skind, sample, suppressed, total) in Limiter.Flush(now)) {
                batch.Add(new JObject {
                    ["kind"] = "harness", ["name"] = "repeats_suppressed", ["seq"] = 0, // 0: not subject to the daemon's resend dedupe
                    ["time"] = DateTime.UtcNow.ToString("o"),
                    ["message"] = $"{sample} ×{total} ({suppressed} not forwarded; plugin `events {{since}}` has them all)",
                    ["data"] = new JObject { ["kind"] = skind, ["sample"] = sample, ["total"] = total, ["suppressed"] = suppressed }
                });
            }

            if (batch.Count == 0) {
                _sentEventSeq = lastSeq;
                continue;
            }

            var call = Send("POST", $"/agent/events?session={Uri.EscapeDataString(_session)}",
                new JObject { ["events"] = batch, ["upToSeq"] = lastSeq }, 30);
            yield return call.Wait();
            if (call.Success) {
                _sentEventSeq = lastSeq;
                _batchLimit = Math.Min(EventBatchSize, _batchLimit * 2);
            } else if (call.StatusCode is 413 or 400 or 500) {
                // The daemon/proxy rejects this batch: retry smaller; a single event that still fails is skipped
                // (counted) instead of blocking the stream forever.
                if (batch.Count <= 1) {
                    DroppedEvents += batch.Count;
                    _sentEventSeq = lastSeq;
                    LogOnce($"Dropped an event the daemon rejected (HTTP {call.StatusCode})");
                } else {
                    _batchLimit = Math.Max(1, batch.Count / 2);
                }
            } else {
                yield return new WaitForSecondsRealtime(1f);
            }
        }
        // ReSharper disable once IteratorNeverReturns
    }
}
