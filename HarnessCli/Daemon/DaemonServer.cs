using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HarnessCli.Daemon;

/// <summary>
/// HTTP front end of the hub. Binds to a local address only (default 127.0.0.1:27960); nginx exposes /agent/.
///   /agent/*  — game plugins; require header X-Harness-Token.
///   /api/*    — local agents/CLI; rejected if the request came through a proxy (X-Forwarded-For, X-Real-IP,
///               Forwarded) or from a non-loopback address. nginx must only proxy /agent/.
/// </summary>
public sealed class DaemonServer : IAsyncDisposable {
    public const int MaxBodyBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(30);

    private readonly Hub _hub;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string> _log;
    private Task? _loop;

    public string Prefix { get; }

    public DaemonServer(Hub hub, string listen, Action<string> log) {
        _hub = hub;
        _log = log;
        Prefix = $"http://{listen}/";
        _listener.Prefixes.Add(Prefix);
    }

    public void Start() {
        _listener.Start();
        _loop = AcceptLoop();
    }

    private async Task AcceptLoop() {
        while (!_cts.IsCancellationRequested) {
            HttpListenerContext ctx;
            try {
                ctx = await _listener.GetContextAsync();
            } catch (Exception) when (_cts.IsCancellationRequested) {
                return;
            } catch (HttpListenerException e) {
                _log($"listener error: {e.Message}");
                continue;
            } catch (ObjectDisposedException) {
                return;
            }

            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx) {
        var req = ctx.Request;
        var path = req.Url?.AbsolutePath ?? "/";
        try {
            JsonNode? response;
            if (path.StartsWith("/agent/", StringComparison.Ordinal)) {
                response = await HandleAgent(ctx, path);
            } else if (path.StartsWith("/api/", StringComparison.Ordinal) || path == "/api") {
                if (!IsLocalDirect(req)) {
                    throw new HubException(403, "forbidden", "/api is only available to local, non-proxied clients");
                }

                response = await HandleApi(ctx, path);
            } else {
                throw new HubException(404, "not_found", "Not found");
            }

            await Write(ctx, 200, response ?? new JsonObject());
        } catch (HubException e) {
            await Write(ctx, e.Status, new JsonObject { ["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message } });
        } catch (JsonException e) {
            await Write(ctx, 400, new JsonObject { ["error"] = new JsonObject { ["code"] = "bad_json", ["message"] = e.Message } });
        } catch (Exception e) {
            _log($"{req.HttpMethod} {path} failed: {e}");
            await Write(ctx, 500, new JsonObject { ["error"] = new JsonObject { ["code"] = "internal", ["message"] = e.Message } });
        }
    }

    private static bool IsLocalDirect(HttpListenerRequest req) {
        if (req.Headers["X-Forwarded-For"] != null || req.Headers["X-Real-IP"] != null ||
            req.Headers["Forwarded"] != null || req.Headers["X-Forwarded-Host"] != null) {
            return false;
        }

        var remote = req.RemoteEndPoint?.Address;
        return remote != null && IPAddress.IsLoopback(remote);
    }

    private static async Task<JsonObject> ReadBody(HttpListenerRequest req) {
        if (req.ContentLength64 > MaxBodyBytes) throw new HubException(413, "too_large", "Request body too large");
        using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        return JsonNode.Parse(text) as JsonObject ?? throw new HubException(400, "bad_json", "Body must be a JSON object");
    }

    private static void RequireMethod(HttpListenerRequest req, string method) {
        if (!string.Equals(req.HttpMethod, method, StringComparison.OrdinalIgnoreCase)) {
            throw new HubException(405, "method_not_allowed", $"Use {method}");
        }
    }

    private async Task<JsonNode?> HandleAgent(HttpListenerContext ctx, string path) {
        var req = ctx.Request;
        if (!_hub.CheckToken(req.Headers["X-Harness-Token"])) {
            throw new HubException(401, "unauthorized", "Missing or wrong X-Harness-Token");
        }

        var session = req.QueryString["session"];
        switch (path) {
            case "/agent/hello":
                RequireMethod(req, "POST");
                var hello = await ReadBody(req);
                hello["remote"] = req.Headers["X-Forwarded-For"] ?? req.RemoteEndPoint?.Address.ToString();
                var result = _hub.Hello(hello);
                _log($"instance '{result["instance"]}' connected");
                return result;
            case "/agent/poll":
                RequireMethod(req, "GET");
                var wait = int.TryParse(req.QueryString["wait"], out var w) ? TimeSpan.FromSeconds(w) : MaxPoll;
                if (wait > MaxPoll) wait = MaxPoll;
                return await _hub.Poll(session, wait, _cts.Token);
            case "/agent/result":
                RequireMethod(req, "POST");
                _hub.PostResults(session, await ReadBody(req));
                return new JsonObject { ["ok"] = true };
            case "/agent/events":
                RequireMethod(req, "POST");
                return _hub.PostEvents(session, await ReadBody(req));
            case "/agent/goodbye":
                RequireMethod(req, "POST");
                var bye = _hub.Goodbye(session, await ReadBody(req));
                if ((bool?) bye["known"] == true) _log($"instance '{bye["instance"]}' said goodbye");
                return bye;
            default:
                throw new HubException(404, "not_found", "Unknown agent endpoint");
        }
    }

    private async Task<JsonNode?> HandleApi(HttpListenerContext ctx, string path) {
        var req = ctx.Request;
        var parts = path.Trim('/').Split('/');
        // parts[0] == "api"
        switch (parts.Length > 1 ? parts[1] : "") {
            case "health":
                return new JsonObject {
                    ["ok"] = true, ["version"] = Program.Version, ["instances"] = _hub.Instances().Count,
                    ["lastEventSeq"] = _hub.Events.LastSeq
                };
            case "instances" when parts.Length == 2:
                return new JsonObject { ["instances"] = _hub.Instances() };
            case "instances" when parts.Length == 4 && parts[3] == "call": {
                RequireMethod(req, "POST");
                var body = await ReadBody(req);
                var command = (string?) body["command"] ?? throw new HubException(400, "bad_request", "Missing 'command'");
                var timeoutMs = (int?) body["timeoutMs"] ?? 30000;
                return await _hub.Call(Uri.UnescapeDataString(parts[2]), command, body["args"] as JsonObject, timeoutMs);
            }
            case "events": {
                var since = long.TryParse(req.QueryString["since"], out var s) ? s : 0;
                var limit = int.TryParse(req.QueryString["limit"], out var l) ? Math.Clamp(l, 0, 20000) : 1000;
                var events = _hub.Events.Query(since, limit, req.QueryString["source"], req.QueryString["kind"]);
                return new JsonObject {
                    ["events"] = new JsonArray(events.Select(e => (JsonNode) e).ToArray()),
                    ["lastSeq"] = events.Count > 0 ? (long) events[^1]["seq"]! : since,
                    ["latestSeq"] = _hub.Events.LastSeq
                };
            }
            case "ssmp-server": {
                var action = parts.Length > 2 ? parts[2] : "status";
                switch (action) {
                    case "status":
                        return _hub.SsmpServer.Status();
                    case "start":
                        RequireMethod(req, "POST");
                        return await _hub.SsmpServer.StartAsync(await ReadBody(req));
                    case "stop":
                        RequireMethod(req, "POST");
                        return await _hub.SsmpServer.StopAsync();
                    case "input":
                        RequireMethod(req, "POST");
                        var line = (string?) (await ReadBody(req))["line"] ??
                                   throw new HubException(400, "bad_request", "Missing 'line'");
                        return await _hub.SsmpServer.InputAsync(line);
                }

                break;
            }
        }

        throw new HubException(404, "not_found", $"Unknown API endpoint {path}");
    }

    private static async Task Write(HttpListenerContext ctx, int status, JsonNode body) {
        try {
            var bytes = Encoding.UTF8.GetBytes(body.ToJsonString(Json.Compact));
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        } catch {
            // client went away
            try {
                ctx.Response.Abort();
            } catch {
                // ignored
            }
        }
    }

    public async ValueTask DisposeAsync() {
        _cts.Cancel();
        try {
            _listener.Stop();
            _listener.Close();
        } catch {
            // ignored
        }

        if (_loop != null) {
            try {
                await _loop;
            } catch {
                // ignored
            }
        }
    }
}
