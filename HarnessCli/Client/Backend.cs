using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using HarnessCli.Daemon;

namespace HarnessCli.Client;

/// <summary>What the CLI and scenario runner need from the daemon. Implemented over HTTP or in-process.</summary>
public interface IHarnessBackend : IAsyncDisposable {
    string Description { get; }
    Task<JsonArray> Instances();
    Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs);
    Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false);
    Task<long> LatestEventSeq();
    /// <summary>Cumulative event counts per source (see EventTally.Snapshot); an empty object when the backend has none.</summary>
    Task<JsonObject> EventTally() => Task.FromResult(new JsonObject());
    Task<JsonObject> SsmpServer(string action, JsonObject? args);
}

/// <summary>Talks to a running `harness serve` daemon via its local /api.</summary>
public sealed class HttpBackend(string baseUrl) : IHarnessBackend {
    /// <summary>
    /// The daemon's HttpListener closes a connection 15 s after its last request. A request sent on it at that moment fails ("An error occurred while sending the
    /// request"; a late-batch waits exactly 15 s before it loads the late player), so the client drops idle connections well before.
    /// </summary>
    internal static readonly TimeSpan IdleConnection = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http = new(new SocketsHttpHandler { PooledConnectionIdleTimeout = IdleConnection }) {
        BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan
    };

    public string Description => $"daemon at {baseUrl}";

    public static async Task<bool> IsAlive(string baseUrl) {
        try {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var resp = await http.GetAsync(baseUrl.TrimEnd('/') + "/api/health");
            return resp.IsSuccessStatusCode;
        } catch {
            return false;
        }
    }

    private async Task<JsonObject> Send(HttpMethod method, string path, JsonNode? body = null) {
        using var msg = new HttpRequestMessage(method, path);
        if (body != null) msg.Content = new StringContent(body.ToJsonString(Json.Compact), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(msg);
        var text = await resp.Content.ReadAsStringAsync();
        JsonObject? json = null;
        try {
            json = JsonNode.Parse(text) as JsonObject;
        } catch {
            // fallthrough
        }

        if (json == null) throw new HubException((int) resp.StatusCode, "bad_response", $"Daemon returned HTTP {(int) resp.StatusCode}: {text}");
        if (!resp.IsSuccessStatusCode && json["error"] is JsonObject err) {
            throw new HubException((int) resp.StatusCode, (string?) err["code"] ?? "error", (string?) err["message"] ?? text);
        }

        return json;
    }

    public Task<JsonObject> Health() => Send(HttpMethod.Get, "api/health");

    public async Task<JsonArray> Instances() =>
        (JsonArray) (await Send(HttpMethod.Get, "api/instances"))["instances"]!.DeepClone();

    public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) =>
        Send(HttpMethod.Post, $"api/instances/{Uri.EscapeDataString(instance)}/call",
            new JsonObject { ["command"] = command, ["args"] = args?.DeepClone(), ["timeoutMs"] = timeoutMs });

    public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) {
        var q = $"api/events?since={since}&limit={limit}";
        if (allProcesses) q += "&allProcesses=true";
        if (source != null) q += $"&source={Uri.EscapeDataString(source)}";
        if (kind != null) q += $"&kind={Uri.EscapeDataString(kind)}";
        return Send(HttpMethod.Get, q);
    }

    public async Task<long> LatestEventSeq() => (long?) (await Send(HttpMethod.Get, "api/health"))["lastEventSeq"] ?? 0;

    public Task<JsonObject> EventTally() => Send(HttpMethod.Get, "api/events/tally");

    public Task<JsonObject> SsmpServer(string action, JsonObject? args) =>
        action == "status"
            ? Send(HttpMethod.Get, "api/ssmp-server/status")
            : Send(HttpMethod.Post, $"api/ssmp-server/{action}", args ?? new JsonObject());

    public ValueTask DisposeAsync() {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Hosts a hub + HTTP listener inside this process (used by `run`/`call` when no daemon is running).</summary>
public sealed class InProcessBackend : IHarnessBackend {
    private readonly Hub _hub;
    private readonly DaemonServer _server;

    public InProcessBackend(string token, string listen, Action<string> log) {
        _hub = new Hub(token);
        Flows.SaveWatch.Attach(_hub);
        _server = new DaemonServer(_hub, listen, log);
        _server.Start();
    }

    public string Description => $"in-process hub on {_server.Prefix}";

    public Task<JsonArray> Instances() => Task.FromResult(_hub.Instances());

    public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) =>
        _hub.Call(instance, command, args, timeoutMs);

    public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) =>
        Task.FromResult(_hub.QueryEvents(since, limit, source, kind, allProcesses, null));

    public Task<long> LatestEventSeq() => Task.FromResult(_hub.Events.LastSeq);

    public Task<JsonObject> EventTally() => Task.FromResult(_hub.Events.Tally.Snapshot());

    public async Task<JsonObject> SsmpServer(string action, JsonObject? args) => action switch {
        "start" => await _hub.SsmpServer.StartAsync(args ?? new JsonObject()),
        "stop" => await _hub.SsmpServer.StopAsync(),
        "input" => await _hub.SsmpServer.InputAsync((string?) args?["line"] ?? throw new HubException(400, "bad_request", "Missing 'line'")),
        "status" => _hub.SsmpServer.Status(),
        _ => throw new HubException(400, "bad_request", $"Unknown ssmp-server action '{action}'")
    };

    public async ValueTask DisposeAsync() {
        await _server.DisposeAsync();
        await _hub.DisposeAsync();
    }
}
