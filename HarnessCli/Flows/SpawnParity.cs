using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Spawn parity: over a test window, record every HealthManager object that APPEARS on each instance (a new object, or a
/// pooled inactive one switched on) by base name with its time since the start, then compare host and client: per base name the
/// counts must agree; host-only / client-only spawns are reported with the spawning type and mechanism when the census
/// "summoners" table knows the prefab (e.g. "Bellhart -> Bell Hatchling via SpawnObjectFromGlobalPool").
/// </summary>
internal sealed class SpawnParity {
    private sealed record Seen(string Name, double AtS, string Path, bool Woken = false);
    private readonly IHarnessBackend _backend;
    private readonly List<string> _instances;
    private readonly Dictionary<string, Dictionary<long, bool>> _state = new();
    private readonly Dictionary<string, List<Seen>> _appeared = new();
    // Activations that were over again ~0.25 s later (single-frame transients, e.g. a pooled object switched on and straight off): evidence, not a spawn.
    private readonly Dictionary<string, List<Seen>> _transient = new();
    internal const int TransientMs = 250;
    // Woken (pre-existing, previously inactive) objects that have a counterpart on another instance: a synced activation, not a spawn (evidence only).
    private readonly Dictionary<string, List<Seen>> _wokenSynced = new();
    // Every entity ever listed per instance: (ssmpId, path without "(Clone)", name without "(Clone)") for counterpart lookups.
    private readonly Dictionary<string, HashSet<(string? Id, string Path, string Name)>> _everSeen = new();
    private readonly int _pollMs;
    private readonly System.Diagnostics.Stopwatch _sw = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly string? _censusPath;
    private readonly HashSet<string> _ignore;

    public SpawnParity(IHarnessBackend backend, IEnumerable<string> instances, int pollMs = 500, string? censusPath = null, IEnumerable<string>? ignoreNames = null) {
        _backend = backend;
        _instances = instances.ToList();
        _pollMs = Math.Max(250, pollMs);
        _censusPath = censusPath;
        _ignore = new HashSet<string>(ignoreNames ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var i in _instances) { _state[i] = new(); _appeared[i] = new(); _transient[i] = new(); _wokenSynced[i] = new(); _everSeen[i] = new(); }
    }

    private async Task<List<JsonObject>> List(string instance) {
        var r = await Hx.Call(_backend, instance, "entities", new JsonObject { ["includeInactive"] = true, ["includeDead"] = true }, 20000);
        return Hx.Ok(r) ? (Hx.R(r)?["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList() : [];
    }

    private static string NoClone(string? x) => SSMPTestHarness.Shared.EntityLive.RemoveCloneMarkers(x);

    private async Task Poll(bool baseline) {
        var pending = new List<(string inst, long id, Seen seen, string? ssmpId)>();
        var lists = new Dictionary<string, List<JsonObject>>();
        foreach (var i in _instances) lists[i] = await List(i);
        // counterpart table first (all instances, all states), so a woken object finds its twin whichever instance is polled first
        foreach (var i in _instances)
            foreach (var e in lists[i]) _everSeen[i].Add(((string?) e["ssmpId"]?.ToString(), NoClone((string?) e["path"]), NoClone((string?) e["name"])));
        bool HasCounterpart(string inst, string? ssmpId, string path, string name) =>
            _instances.Where(o => o != inst).Any(o => _everSeen[o].Any(t => (ssmpId != null && t.Id == ssmpId) || (path.Length > 0 && t.Path == path) || (name.Length > 0 && t.Name == name)));
        foreach (var i in _instances) {
            var seen = _state[i];
            foreach (var e in lists[i]) {
                var id = Hx.Long(e["instanceId"]);
                if (id == null) continue;
                var active = (bool?) e["active"] != false && (bool?) e["isDead"] != true;
                var known = seen.TryGetValue(id.Value, out var was);
                seen[id.Value] = active;
                if (baseline || !active) continue;
                if (!known || !was) {
                    var woken = known && !was;
                    if (woken && (string?) e["name"] is { } nm && !nm.Contains("(Clone)", StringComparison.Ordinal)) continue; // a scripted enemy waking up is not a spawn
                    var sn = new Seen(Hx.BaseName((string?) e["name"]) ?? "?", _sw.Elapsed.TotalSeconds, (string?) e["path"] ?? "", woken);
                    var ssmp = e["ssmpId"]?.ToString();
                    // A (Clone) copy that merely switches on through synced activation: its twin exists on another instance, so it is not a newly created object.
                    if (woken && HasCounterpart(i, ssmp, NoClone((string?) e["path"]), NoClone((string?) e["name"]))) { _wokenSynced[i].Add(sn); continue; }
                    pending.Add((i, id.Value, sn, ssmp));
                }
            }
        }

        if (pending.Count == 0) return;
        // Confirm after ~0.25 s: an activation that is already over is a transient, not a spawn.
        await Task.Delay(TransientMs);
        foreach (var g in pending.GroupBy(p => p.inst)) {
            var still = new HashSet<long>();
            foreach (var e in await List(g.Key)) if (Hx.Long(e["instanceId"]) is { } id && (bool?) e["active"] != false && (bool?) e["isDead"] != true) still.Add(id);
            foreach (var p in g) {
                if (still.Contains(p.id)) _appeared[p.inst].Add(p.seen);
                else { _transient[p.inst].Add(p.seen); _state[p.inst][p.id] = false; }
            }
        }
    }

    public async Task Start() {
        await Poll(baseline: true);
        _sw.Restart();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(FlowContext.Ct);
        _loop = Task.Run(async () => {
            while (!_cts.IsCancellationRequested) {
                try { await Poll(false); await Task.Delay(_pollMs, _cts.Token); } catch (OperationCanceledException) { break; } catch (Exception) { /* a call failed; keep going */ }
            }
        });
    }

    /// <summary>Stops the window and returns the report: ok, hostOnly[], clientOnly[], matched[], timing.</summary>
    public async Task<JsonObject> Stop(string host, string client) {
        if (_cts != null) { _cts.Cancel(); try { await _loop!; } catch { /* stopped */ } }
        try { await Poll(false); } catch { /* final sample best effort */ }
        var summoners = LoadSummoners();
        var h = _appeared[host].Where(s => !_ignore.Contains(s.Name)).ToList();
        var c = _appeared[client].Where(s => !_ignore.Contains(s.Name)).ToList();
        var names = h.Select(s => s.Name).Concat(c.Select(s => s.Name)).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        var hostOnly = new JsonArray();
        var clientOnly = new JsonArray();
        var matched = new JsonArray();
        foreach (var n in names) {
            var hs = h.Where(s => s.Name == n).OrderBy(s => s.AtS).ToList();
            var cs = c.Where(s => s.Name == n).OrderBy(s => s.AtS).ToList();
            var by = Spawner(summoners, n);
            var row = new JsonObject { ["name"] = n, ["host"] = hs.Count, ["client"] = cs.Count, ["spawnedBy"] = by,
                ["hostObjects"] = Objs(hs), ["clientObjects"] = Objs(cs) };
            if (hs.Count > 0) row["hostFirstS"] = Math.Round(hs[0].AtS, 1);
            if (cs.Count > 0) row["clientFirstS"] = Math.Round(cs[0].AtS, 1);
            var k = Math.Min(hs.Count, cs.Count);
            if (k > 0) row["meanLagS"] = Math.Round(Enumerable.Range(0, k).Average(x => cs[x].AtS - hs[x].AtS), 2);
            if (hs.Count > cs.Count) { row["missingOnClient"] = hs.Count - cs.Count; hostOnly.Add(row); }
            else if (cs.Count > hs.Count) { row["missingOnHost"] = cs.Count - hs.Count; clientOnly.Add(row); }
            else matched.Add(row);
        }

        return new JsonObject {
            ["ok"] = hostOnly.Count == 0 && clientOnly.Count == 0, ["windowS"] = Math.Round(_sw.Elapsed.TotalSeconds, 1), ["host"] = host, ["client"] = client,
            ["hostSpawns"] = h.Count, ["clientSpawns"] = c.Count, ["transients"] = Transients(host, client), ["wokenSynced"] = WokenSynced(), ["hostOnly"] = hostOnly, ["clientOnly"] = clientOnly, ["matched"] = matched
        };
    }

    private static JsonArray Objs(List<Seen> l) => new(l.Select(x => (JsonNode) new JsonObject { ["path"] = x.Path, ["kind"] = x.Woken ? "woken" : "new", ["atS"] = Math.Round(x.AtS, 1) }).ToArray());

    private JsonObject WokenSynced() {
        JsonArray Of(string i) => new(_wokenSynced[i].Where(s => !_ignore.Contains(s.Name)).Select(s => (JsonNode) new JsonObject { ["name"] = s.Name, ["atS"] = Math.Round(s.AtS, 1), ["path"] = s.Path, ["kind"] = "woken" }).ToArray());
        return new JsonObject { ["byInstance"] = new JsonObject(_instances.Select(i => new KeyValuePair<string, JsonNode?>(i, Of(i)))), ["note"] = "previously inactive objects that were switched on and have a counterpart on another instance (synced activation): not counted as spawns" };
    }

    private JsonObject Transients(string host, string client) {
        JsonArray Of(string i) => new(_transient[i].Where(s => !_ignore.Contains(s.Name)).Select(s => (JsonNode) new JsonObject { ["name"] = s.Name, ["atS"] = Math.Round(s.AtS, 1), ["path"] = s.Path, ["lastedUnderMs"] = TransientMs }).ToArray());
        return new JsonObject { ["host"] = Of(host), ["client"] = Of(client), ["note"] = $"activations over again after {TransientMs} ms: ignored for parity, evidence only" };
    }

    public static string Summary(JsonObject r) {
        string Part(JsonArray a, string miss) => string.Join(", ", a.OfType<JsonObject>().Select(x => $"{x["name"]} x{x[miss]}{((string?) x["spawnedBy"] is { } s ? " (" + s + ")" : "")}"));
        var tr = r["transients"] as JsonObject;
        var tn = (tr?["host"] as JsonArray)?.Count + (tr?["client"] as JsonArray)?.Count;
        var tx = tn > 0 ? $"; {tr!["host"]!.AsArray().Count} host / {tr["client"]!.AsArray().Count} client transient activation(s) (<{TransientMs} ms) ignored" : "";
        return (bool?) r["ok"] == true
            ? $"spawn parity ok: {r["hostSpawns"]} host / {r["clientSpawns"]} client spawns in {r["windowS"]} s{tx}"
            : $"spawn parity: host-only [{Part((JsonArray) r["hostOnly"]!, "missingOnClient")}] client-only [{Part((JsonArray) r["clientOnly"]!, "missingOnHost")}] in {r["windowS"]} s{tx}";
    }

    // prefab base name -> "SummonerType via Action (mechanism)"
    private Dictionary<string, string> LoadSummoners() {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try {
            var path = CensusLocator.Resolve(_censusPath);
            if (!File.Exists(path)) return d;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject doc) return d;
            foreach (var t in (doc["summoners"] as JsonArray ?? []).OfType<JsonObject>())
                foreach (var s in (t["spawns"] as JsonArray ?? []).OfType<JsonObject>())
                    if ((string?) s["prefab"] is { Length: > 0 } p && !p.StartsWith('$')) d.TryAdd(Hx.BaseName(p)!, $"{t["type"]} via {s["action"]} ({s["mechanism"]})");
        } catch (Exception) {
            // no census: the spawner is unknown
        }

        return d;
    }

    private static string? Spawner(Dictionary<string, string> m, string name) => m.TryGetValue(name, out var v) ? v : null;
}
