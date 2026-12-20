using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// entity-coverage-sweep: visit a list of scenes with 2-3 instances and record, per scene, which HealthManager objects
/// SSMP syncs and which it does not, and where the instances disagree (ssmpId sets, hp, positions), plus new
/// warning/error log lines, fps and net stats. Writes coverage-&lt;ts&gt;.json and .md (a todo list for the SSMP side).
/// Every scene is independent: failures are recorded and the sweep goes on.
/// </summary>
internal sealed class CoverageSweep(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    private const float PositionTolerance = 1.5f;
    private readonly List<string> _instances = new();
    private string Host => _instances[0];
    private HashSet<string> _registryNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly JsonArray _scenes = new();
    private readonly Dictionary<string, JsonObject> _unsyncedTypes = new(StringComparer.Ordinal);
    private string _jsonPath = "";
    private string _mdPath = "";
    private string _othersLine = "";

    private string Var(string name, string def = "") => vars.TryGetValue(name, out var v) && v.Length > 0 ? v : def;
    private int IntVar(string name, int def) => int.TryParse(Var(name), out var v) ? v : def;

    public async Task<int> Run() {
        _instances.Add(Var("hostInstance", "pc-a"));
        _instances.Add(Var("clientInstance", "pc-a-2"));
        if (Var("thirdInstance").Length > 0) _instances.Add(Var("thirdInstance"));
        var scenes = LoadSceneList();
        var startAt = Var("startAt");
        if (startAt.Length > 0) {
            var idx = scenes.FindIndex(s => string.Equals(s.scene, startAt, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new CliError($"startAt: scene '{startAt}' is not in the list");
            scenes = scenes.Skip(idx).ToList();
        }

        var max = IntVar("maxScenes", 0);
        if (max > 0) scenes = scenes.Take(max).ToList();
        LoadRegistry();
        var connected = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToHashSet();
        var missing = _instances.Where(i => !connected.Contains(i)).ToList();
        if (missing.Count > 0) throw new CliError($"Not connected: {string.Join(", ", missing)} (connected: {string.Join(", ", connected)})");

        var ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        Directory.CreateDirectory(Program.ReportDir());
        _jsonPath = Path.Combine(Program.ReportDir(), $"coverage-{ts}.json");
        _mdPath = Path.Combine(Program.ReportDir(), $"coverage-{ts}.md");
        var god = Var("god", "true") == "true";
        if (god) {
            foreach (var i in _instances) await Call(i, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
        }

        output.WriteLine($"coverage sweep: {scenes.Count} scene(s) on {string.Join(", ", _instances)}; report {_mdPath}");
        _othersLine = await OtherInstances();
        output.WriteLine($"other instances: {_othersLine}");
        output.WriteLine($"{"scene",-22} {"status",-8} {"host",-8} {"ents",-9} {"sync",-5} {"unsync",-6} {"idDiff",-6} {"hpDiff",-6} {"posDiff",-7} {"fps",-11} {"errs",-5} stalls(tick/loop)");
        var sw = Stopwatch.StartNew();
        var recoveries = 0;
        for (var si = 0; si < scenes.Count; si++) {
            var (scene, gate) = scenes[si];
            JsonObject row;
            try {
                row = await SweepScene(scene, gate);
            } catch (Exception e) when (e is not OperationCanceledException) {
                row = new JsonObject { ["scene"] = scene, ["gate"] = gate, ["status"] = "error", ["error"] = e.Message };
            }

            // Session lost (instance gone, back at the main menu, or SSMP offline, e.g. a server timeout): this scene's
            // result is meaningless; stop (or recover and retry it) instead of failing every following scene.
            var lostWhy = await SessionLost();
            if (lostWhy != null) {
                row["status"] = "session-lost";
                row["error"] = lostWhy;
                _scenes.Add(row);
                output.WriteLine(RowLine(row));
                WriteReports(sw.Elapsed, done: false);
                if (Var("autoRecover", "false") == "true" && recoveries < IntVar("maxRecoveries", 2)) {
                    recoveries++;
                    var flow = _instances.Count > 2 ? "three-player-up" : "two-player-up";
                    output.WriteLine($"session lost at {scene} ({lostWhy}); autoRecover {recoveries}: running {flow}");
                    var fv = new Dictionary<string, string> { ["hostInstance"] = _instances[0], ["clientInstance"] = _instances[1] };
                    if (_instances.Count > 2) fv["thirdInstance"] = _instances[2];
                    var result = await Program.RunFlowInline(backend, flow, fv, output);
                    if (result == "passed" && await SessionLost() == null) {
                        if (god) {
                            foreach (var i in _instances) await Call(i, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
                        }

                        output.WriteLine($"recovered; retrying {scene}");
                        _scenes.Remove(row);
                        si--;
                        continue;
                    }

                    output.WriteLine($"recovery {flow}: {result}");
                }

                output.WriteLine($"SESSION LOST at {scene}: {lostWhy}. Stopping. Resume with:");
                output.WriteLine($"  harness flow entity-coverage-sweep --var startAt={scene}" +
                                 string.Concat(vars.Where(kv => kv.Value.Length > 0 && (kv.Key is "scenes" || (kv.Key == "sceneFile" && Var("scenes").Length == 0) || kv.Key is "thirdInstance" or "hostInstance" or "clientInstance" or "settleMs"))
                                     .Select(kv => $" --var {kv.Key}={(kv.Value.Contains(' ') ? "\"" + kv.Value + "\"" : kv.Value)}")));
                _stoppedEarly = true;
                break;
            }

            _scenes.Add(row);
            output.WriteLine(RowLine(row));
            var othersNow = await OtherInstances();
            if (othersNow != _othersLine) {
                output.WriteLine($"  other instances changed: {othersNow}");
                _othersLine = othersNow;
            }
            WriteReports(sw.Elapsed, done: false);
        }

        // Leave everyone in a safe, ordinary room (memory/boss rooms can trap a client on the way out).
        var safe = Var("safeScene", "Bay_01");
        if (safe.Length > 0 && !_stoppedEarly) {
            foreach (var i in _instances) {
                var r = await Call(i, "scene/load", new JsonObject { ["scene"] = safe, ["gate"] = Var("safeGate", "left1") }, IntVar("loadTimeoutMs", 60000));
                if ((bool?) r["ok"] != true) output.WriteLine($"{i}: could not load safe scene {safe}: {ErrorText(r)}");
            }
        }

        if (god) {
            foreach (var i in _instances) await Call(i, "hero/godmode", new JsonObject { ["on"] = false }, 10000);
        }

        WriteReports(sw.Elapsed, done: true);
        output.WriteLine($"unsynced types: {_unsyncedTypes.Count} (top: {string.Join(", ", TopTypes().Take(8).Select(t => $"{t["name"]}×{t["count"]}"))})");
        output.WriteLine($"report: {_mdPath} (+ .json)");
        return _scenes.OfType<JsonObject>().Any(s => (string?) s["status"] != "ok") ? 1 : 0;
    }

    // Scene list -------------------------------------------------------------------------------------------------

    private List<(string scene, string gate)> LoadSceneList() {
        var list = new List<(string, string)>();
        var inline = Var("scenes");
        IEnumerable<string> lines;
        if (inline.Length > 0) {
            lines = inline.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        } else {
            var file = ResolveSceneFile(Var("sceneFile", "coverage-default.txt"));
            lines = File.ReadAllLines(file);
        }

        foreach (var raw in lines) {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            var parts = line.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
            var gate = parts.Length > 1 ? parts[1] : parts[0].Contains(':') ? "" : "left1";
            var scene = parts[0];
            if (scene.StartsWith("Memory_", StringComparison.OrdinalIgnoreCase) && Var("allowMemory", "false") != "true") {
                output.WriteLine($"skipping {scene} (memory scenes can trap a client in EXITING_LEVEL; --var allowMemory=true to include)");
                continue;
            }

            if (scene.Contains(':')) { // inline "Scene:gate"
                gate = scene[(scene.IndexOf(':') + 1)..];
                scene = scene[..scene.IndexOf(':')];
            }

            list.Add((scene, gate.Length > 0 ? gate : "left1"));
        }

        if (list.Count == 0) throw new CliError("No scenes to sweep (--var scenes=A,B or --var sceneFile=PATH)");
        return list;
    }

    /// <summary>Directory `harness scenes-gen` writes to: HARNESS_SCENES_DIR, else $XDG_DATA_HOME/ssmp-harness/scenes (~/.local/share/ssmp-harness/scenes).</summary>
    internal static string GeneratedScenesDir() {
        var env = Environment.GetEnvironmentVariable("HARNESS_SCENES_DIR");
        if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(data)) data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(data, "ssmp-harness", "scenes");
    }

    /// <summary>
    /// Scene file lookup, one rule for every tool: the path as given; the GENERATED dir (scenes-gen output, see GeneratedScenesDir); then the shipped
    /// copies (scenes/ next to the flows, next to the binary, ./scenes = the repo). Per file, so a generated all-scenes.txt wins while files that were
    /// never generated (coverage-default.txt, slow-scenes.txt) come from the repo.
    /// </summary>
    internal static string ResolveSceneFile(string name) {
        if (File.Exists(name)) return Path.GetFullPath(name);
        foreach (var dir in new[] {
                     GeneratedScenesDir(), Path.Combine(Program.FlowsDir(), "..", "scenes"), Path.Combine(AppContext.BaseDirectory, "scenes"), "scenes"
                 }) {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return Path.GetFullPath(p);
        }

        throw new CliError($"Scene file '{name}' not found (as given, or in scenes/ next to the flows or the binary)");
    }

    /// <summary>SSMP's entity-registry.json (var registry=PATH, default: the SSMP checkout if present): names it knows.</summary>
    private void LoadRegistry() {
        var path = Var("registry", "/srv/workspace/repos/SSMP/SSMP/SSMP/Resource/entity-registry.json");
        if (!File.Exists(path)) return;
        try {
            var arr = JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
            foreach (var e in arr?.OfType<JsonObject>() ?? []) {
                foreach (var k in new[] { "base_object_name", "internal_name" }) {
                    if ((string?) e[k] is { Length: > 0 } n) _registryNames.Add(n);
                }
            }
        } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) {
            output.WriteLine($"(registry {path} unreadable: {e.Message})");
        }
    }

    // One scene --------------------------------------------------------------------------------------------------

    private async Task<JsonObject> SweepScene(string scene, string gate) {
        var row = new JsonObject { ["scene"] = scene, ["gate"] = gate, ["startedAt"] = DateTime.UtcNow.ToString("o") };
        var seqBefore = await backend.LatestEventSeq();
        var loadMs = IntVar("loadTimeoutMs", 60000);
        var problems = new JsonArray();
        row["problems"] = problems;

        // Host first, then the others (scene/load, not /tp: no teleport rules involved).
        var hostLoad = await Call(Host, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate }, loadMs);
        if ((bool?) hostLoad["ok"] != true) {
            row["status"] = "load-failed";
            row["error"] = $"{Host}: {ErrorText(hostLoad)}";
            return row;
        }

        foreach (var c in _instances.Skip(1)) {
            var r = await Call(c, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate }, loadMs);
            if ((bool?) r["ok"] != true) problems.Add($"{c} load: {ErrorText(r)}");
        }

        // Scene host determined: all instances report the scene, exactly one isSceneHost.
        string? sceneHost = null;
        var deadline = DateTime.UtcNow.AddMilliseconds(IntVar("sceneHostTimeoutMs", 15000));
        while (DateTime.UtcNow < deadline) {
            var hosts = new List<string>();
            var allThere = true;
            foreach (var i in _instances) {
                var st = await Call(i, "status", null, 10000);
                var sc = (string?) st["result"]?["game"]?["scene"];
                if (!string.Equals(sc, scene, StringComparison.Ordinal)) allThere = false;
                if ((bool?) st["result"]?["ssmp"]?["isSceneHost"] == true) hosts.Add(i);
            }

            if (allThere && hosts.Count == 1) {
                sceneHost = hosts[0];
                break;
            }

            await Task.Delay(500);
        }

        if (sceneHost == null) problems.Add("scene host not determined (or not all instances in the scene) within the timeout");
        row["sceneHost"] = sceneHost;
        await Task.Delay(IntVar("settleMs", 3000));

        // Two samples 1 s apart; the first with details for unsynced type guesses.
        var first = new Dictionary<string, List<JsonObject>>();
        var second = new Dictionary<string, List<JsonObject>>();
        foreach (var i in _instances) first[i] = await Entities(i, true);
        await Task.Delay(1000);
        foreach (var i in _instances) second[i] = await Entities(i, false);

        var perInstance = new JsonObject();
        foreach (var i in _instances) {
            var ents = first[i];
            perInstance[i] = new JsonObject {
                ["entities"] = ents.Count, ["synced"] = ents.Count(e => e["ssmpId"] != null),
                ["unsynced"] = ents.Count(e => e["ssmpId"] == null)
            };
        }

        row["instances"] = perInstance;

        // Unsynced: union over instances by path (the same object on every instance).
        var unsynced = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var i in _instances) {
            foreach (var e in first[i].Where(e => e["ssmpId"] == null)) {
                var path = (string?) e["path"] ?? (string?) e["name"] ?? "?";
                if (!unsynced.TryGetValue(path, out var u)) {
                    var baseName = (string?) e["baseName"] ?? (string?) e["name"] ?? "?";
                    u = new JsonObject {
                        ["name"] = (string?) e["name"], ["baseName"] = baseName, ["path"] = path, ["hp"] = e["hp"]?.DeepClone(),
                        ["position"] = e["position"]?.DeepClone(), ["components"] = e["components"]?.DeepClone(),
                        ["fsms"] = e["fsms"]?.DeepClone(), ["parent"] = (string?) e["parent"],
                        ["inRegistry"] = _registryNames.Contains(baseName) || _registryNames.Contains((string?) e["name"] ?? ""),
                        ["seenOn"] = new JsonArray()
                    };
                    unsynced[path] = u;
                }

                ((JsonArray) u["seenOn"]!).Add(i);
            }
        }

        row["unsynced"] = new JsonArray(unsynced.Values.Select(u => (JsonNode) u).ToArray());
        foreach (var u in unsynced.Values) AddUnsyncedType(u, scene);

        // Compare each other instance with the host by ssmpId.
        var idDiffs = new JsonArray();
        var hpDiffs = new JsonArray();
        var posDiffs = new JsonArray();
        var hostA = ById(first[Host]);
        var hostB = ById(second[Host]);
        foreach (var other in _instances.Skip(1)) {
            var oA = ById(first[other]);
            var oB = ById(second[other]);
            var onlyHost = hostB.Keys.Except(oB.Keys).ToList();
            var onlyOther = oB.Keys.Except(hostB.Keys).ToList();
            if (onlyHost.Count > 0 || onlyOther.Count > 0) {
                idDiffs.Add(new JsonObject {
                    ["vs"] = other,
                    ["onlyOn" + Host] = new JsonArray(onlyHost.Select(id => (JsonNode) Brief(hostB[id])).ToArray()),
                    ["onlyOn" + other] = new JsonArray(onlyOther.Select(id => (JsonNode) Brief(oB[id])).ToArray())
                });
            }

            foreach (var id in hostB.Keys.Intersect(oB.Keys)) {
                var h = hostB[id];
                var o = oB[id];
                if (Num(h["hp"]) is { } hh && Num(o["hp"]) is { } oh && Math.Abs(hh - oh) > 0.01) {
                    hpDiffs.Add(new JsonObject { ["ssmpId"] = id, ["name"] = (string?) h["name"], ["vs"] = other, [Host] = hh, [other] = oh });
                }

                // Position: only when both samples disagree (a single lagging sample is not a mismatch).
                if ((bool?) h["active"] == false || (bool?) o["active"] == false || (bool?) h["isDead"] == true) continue;
                var d2 = Dist(h, o);
                var d1 = hostA.TryGetValue(id, out var ha) && oA.TryGetValue(id, out var oa) ? Dist(ha, oa) : d2;
                if (d1 > PositionTolerance && d2 > PositionTolerance) {
                    posDiffs.Add(new JsonObject {
                        ["ssmpId"] = id, ["name"] = (string?) h["name"], ["vs"] = other, ["distance"] = Math.Round(Math.Min(d1, d2), 2),
                        [Host] = h["position"]?.DeepClone(), [other] = o["position"]?.DeepClone()
                    });
                }
            }
        }

        row["idMismatches"] = idDiffs;
        row["hpMismatches"] = hpDiffs;
        row["positionMismatches"] = posDiffs;

        // Perf + net per instance (/netstats forces a fresh net_stats event; the timer one may be up to 5 s old).
        foreach (var i in _instances) await Call(i, "ssmp/command", new JsonObject { ["text"] = "/netstats" }, 10000);
        await Task.Delay(500);
        var perf = new JsonObject();
        foreach (var i in _instances) {
            var p = await Call(i, "perf", null, 10000);
            perf[i] = (bool?) p["ok"] == true ? p["result"]?.DeepClone() : new JsonObject { ["error"] = ErrorText(p) };
        }

        row["perf"] = perf;

        // New warning/error lines (deduplicated, digits ignored) and SSMP's entity registry warnings.
        var logs = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var registryWarnings = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var i in _instances) {
            long since = seqBefore;
            for (var page = 0; page < 20; page++) {
                var ev = await backend.Events(i, since, 1000, "log");
                var arr = ev["events"] as JsonArray ?? [];
                foreach (var e in arr.OfType<JsonObject>()) {
                    var level = (string?) e["level"] ?? "";
                    var msg = (string?) e["message"] ?? "";
                    if (msg.Contains("Ignoring entity registry entry", StringComparison.Ordinal)) registryWarnings.Add(msg.Trim());
                    if (!(level.Contains("Warning") || level.Contains("Error") || level.Contains("Fatal"))) continue;
                    var key = Regex.Replace(msg, @"\d+", "#");
                    if (key.Length > 300) key = key[..300];
                    if (!logs.TryGetValue(key, out var l)) {
                        l = new JsonObject { ["level"] = level, ["message"] = msg.Length > 400 ? msg[..400] : msg, ["count"] = 0, ["instances"] = new JsonArray() };
                        logs[key] = l;
                    }

                    l["count"] = (int) l["count"]! + 1;
                    if (!((JsonArray) l["instances"]!).Any(x => (string?) x == i)) ((JsonArray) l["instances"]!).Add(i);
                }

                if (arr.Count < 1000) break;
                since = (long?) arr[^1]?["seq"] ?? since;
            }
        }

        // SSMP test events of interest in this scene window: scene host transfers, suppressed test events, entity id
        // collisions, black thread hp kept, repeated deaths, dropped remote health updates, slot-0 saves, refused teleports.
        var ssmpEvents = new JsonArray();
        var counts = new JsonObject();
        foreach (var i in _instances) {
            var ev = await backend.Events(i, seqBefore, 1000, "ssmp-test");
            foreach (var e in (ev["events"] as JsonArray ?? []).OfType<JsonObject>()) {
                var name = (string?) e["name"];
                if (name is not ("scene_host_transfer" or "test_events_suppressed" or "player_disconnect" or "entity_id_collision" or
                    "black_thread_hp_kept" or "entity_repeated_death" or "entity_health_remote" or "save_slot0_blocked" or "teleport_refused" or "server_tick_stall" or "net_loop_stall")) continue;
                var d = e["data"] as JsonObject;
                // Remote health updates: only the dropped ones are interesting (applied ones are normal traffic).
                if (name == "entity_health_remote" && (string?) d?["result"] == "applied") continue;
                var countKey = name switch {
                    "entity_id_collision" => "idCollisions", "black_thread_hp_kept" => "hpKept",
                    "entity_health_remote" => "healthDropped", "entity_repeated_death" => "repeatedDeaths",
                    // ongoing:true is the watchdog's first report of the same stall: count each stall once.
                    "server_tick_stall" => (bool?) d?["ongoing"] == true ? null : "tickStalls", "net_loop_stall" => "loopStalls", _ => null
                };
                if (countKey != null) counts[countKey] = ((int?) counts[countKey] ?? 0) + 1;
                ssmpEvents.Add(new JsonObject {
                    ["instance"] = i, ["name"] = name, ["side"] = (string?) d?["side"],
                    ["summary"] = name == "scene_host_transfer"
                        ? (string?) d?["side"] == "server"
                            ? $"server: {d?["scene"]} -> {d?["newHostName"]} ({d?["reason"]})"
                            : $"{(((bool?) d?["becameHost"]) == true ? "became host" : "demoted")} in {d?["scene"]}"
                        : name == "server_tick_stall" ? $"server tick stall {d?["durationMs"]} ms{((bool?) d?["ongoing"] == true ? " (ongoing)" : "")} {d?["activity"]}"
                        : name == "net_loop_stall" ? $"{d?["side"]} send loop stall {d?["durationMs"]} ms"
                        : name == "entity_id_collision" ? $"{d?["object"]} hash {d?["stableId"]} taken by {d?["existing"]} -> id {d?["id"]}"
                        : name == "black_thread_hp_kept" ? $"{d?["object"]} hp kept {d?["hp"]} (game set {d?["gameHp"]})"
                        : name == "entity_health_remote" ? $"{d?["object"]} {d?["previousHp"]}->{d?["newHp"]} DROPPED (epoch {d?["epoch"]} < local {d?["localEpoch"]})"
                        : d?.ToJsonString(Json.Compact)
                });
            }
        }

        row["ssmpEvents"] = ssmpEvents;
        row["ssmpCounts"] = counts;
        row["logs"] = new JsonArray(logs.Values.Select(l => (JsonNode) l).ToArray());
        row["registryWarnings"] = new JsonArray(registryWarnings.Select(w => (JsonNode) w).ToArray());
        row["status"] = problems.Count == 0 ? "ok" : "partial";
        return row;
    }

    private async Task<List<JsonObject>> Entities(string instance, bool details) {
        var r = await Call(instance, "entities", new JsonObject { ["details"] = details, ["includeDead"] = false }, 20000);
        if ((bool?) r["ok"] != true) return [];
        return (r["result"]?["entities"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(e => (bool?) e["active"] != false && (bool?) e["isDead"] != true).ToList();
    }

    private static Dictionary<long, JsonObject> ById(List<JsonObject> ents) {
        var d = new Dictionary<long, JsonObject>();
        foreach (var e in ents) {
            if ((long?) e["ssmpId"] is { } id) d.TryAdd(id, e);
        }

        return d;
    }

    private static JsonObject Brief(JsonObject e) => new() {
        ["ssmpId"] = e["ssmpId"]?.DeepClone(), ["name"] = (string?) e["name"], ["ssmpType"] = (string?) e["ssmpType"],
        ["position"] = e["position"]?.DeepClone()
    };

    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static double Dist(JsonObject a, JsonObject b) {
        var ax = Num(a["position"]?["x"]);
        var ay = Num(a["position"]?["y"]);
        var bx = Num(b["position"]?["x"]);
        var by = Num(b["position"]?["y"]);
        if (ax == null || ay == null || bx == null || by == null) return 0;
        return Math.Sqrt((ax.Value - bx.Value) * (ax.Value - bx.Value) + (ay.Value - by.Value) * (ay.Value - by.Value));
    }

    private void AddUnsyncedType(JsonObject u, string scene) {
        var name = (string?) u["baseName"] ?? "?";
        if (!_unsyncedTypes.TryGetValue(name, out var t)) {
            t = new JsonObject {
                ["name"] = name, ["count"] = 0, ["scenes"] = new JsonArray(), ["inRegistry"] = (bool?) u["inRegistry"] == true,
                ["components"] = u["components"]?.DeepClone(), ["fsms"] = u["fsms"]?.DeepClone(), ["examplePath"] = (string?) u["path"]
            };
            _unsyncedTypes[name] = t;
        }

        t["count"] = (int) t["count"]! + 1;
        if (!((JsonArray) t["scenes"]!).Any(x => (string?) x == scene)) ((JsonArray) t["scenes"]!).Add(scene);
    }

    private IEnumerable<JsonObject> TopTypes() =>
        _unsyncedTypes.Values.OrderByDescending(t => ((JsonArray) t["scenes"]!).Count).ThenByDescending(t => (int) t["count"]!)
            .ThenBy(t => (string?) t["name"], StringComparer.Ordinal);

    private bool _stoppedEarly;

    /// <summary>Why the multiplayer session is gone (instance disconnected, main menu, SSMP not connected), or null.</summary>
    private async Task<string?> SessionLost() {
        var lost = await LostInstances();
        if (lost.Count > 0) return $"instance(s) disconnected from the harness: {string.Join(", ", lost)}";
        var why = new List<string>();
        foreach (var i in _instances) {
            var st = await Call(i, "status", null, 15000);
            if ((bool?) st["ok"] != true) {
                why.Add($"{i}: status failed ({ErrorText(st)})");
                continue;
            }

            var gs = (string?) st["result"]?["game"]?["gameState"];
            if (gs == "MAIN_MENU") why.Add($"{i}: at the main menu");
            else if (st["result"]?["ssmp"]?["present"] is JsonValue p && (bool?) p == true && (bool?) st["result"]?["ssmp"]?["connected"] != true)
                why.Add($"{i}: SSMP not connected");
        }

        return why.Count > 0 ? string.Join("; ", why) : null;
    }

    /// <summary>State of every connected instance that is NOT part of the sweep (a stuck one slows the machine: fps columns drop).</summary>
    private async Task<string> OtherInstances() {
        try {
            var others = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().Where(i => !_instances.Contains(i)).ToList();
            if (others.Count == 0) return "none";
            var parts = new List<string>();
            foreach (var i in others) {
                var st = await Call(i, "status", null, 4000);
                if ((bool?) st["ok"] != true) { parts.Add($"{i}: UNRESPONSIVE ({ErrorText(st)})"); continue; }
                var g = st["result"]?["game"];
                var transition = (bool?) g?["isInSceneTransition"] == true ? ", in scene transition" : "";
                parts.Add($"{i}: {(string?) g?["gameState"] ?? "?"} in {(string?) g?["scene"] ?? "?"}{transition}" +
                          (st["result"]?["ssmp"]?["connected"] is JsonValue c && (bool?) c != true ? ", SSMP not connected" : ""));
            }

            return string.Join("; ", parts);
        } catch (Exception e) {
            return "unknown (" + e.Message + ")";
        }
    }

    private async Task<List<string>> LostInstances() {
        var connected = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToHashSet();
        return _instances.Where(i => !connected.Contains(i)).ToList();
    }

    private async Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
        try {
            return await backend.Call(instance, command, args, timeoutMs);
        } catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) {
            return new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "transport", ["message"] = e.Message } };
        }
    }

    private static string ErrorText(JsonObject r) =>
        r["error"] is JsonObject e ? $"{(string?) e["code"]}: {(string?) e["message"]}" : "failed";

    // Output -----------------------------------------------------------------------------------------------------

    private string RowLine(JsonObject r) {
        string Count(string key) => (r[key] as JsonArray)?.Count.ToString(CultureInfo.InvariantCulture) ?? "-";
        var inst = r["instances"] as JsonObject;
        var ents = inst == null ? "-" : string.Join("/", _instances.Select(i => (string?) inst[i]?["entities"]?.ToString() ?? "?"));
        var synced = inst?[Host]?["synced"]?.ToString() ?? "-";
        var fps = r["perf"] is JsonObject p
            ? string.Join("/", _instances.Select(i => Num(p[i]?["fpsAvg"]) is { } f ? Math.Round(f).ToString(CultureInfo.InvariantCulture) : "?"))
            : "-";
        var host = (string?) r["sceneHost"] ?? "-";
        var line = $"{Trunc((string?) r["scene"], 22),-22} {(string?) r["status"],-8} {Trunc(host, 8),-8} {ents,-9} {synced,-5} {Count("unsynced"),-6} " +
                   $"{Count("idMismatches"),-6} {Count("hpMismatches"),-6} {Count("positionMismatches"),-7} {fps,-11} {Count("logs"),-5} {StallCol(r)}";
        if (r["ssmpCounts"] is JsonObject sc && sc.Count > 0) line += "  " + string.Join(" ", sc.Where(kv => kv.Key is not ("tickStalls" or "loopStalls")).Select(kv => $"{kv.Key}={kv.Value}"));
        if (r["error"] != null) line += $"  {Trunc((string?) r["error"], 80)}";
        return line;
    }

    /// <summary>server_tick_stall/net_loop_stall events in the scene window (server tick stalls / send loop stalls).</summary>
    private static string StallCol(JsonObject r) =>
        r["ssmpCounts"] is JsonObject sc ? $"{(int?) sc["tickStalls"] ?? 0}/{(int?) sc["loopStalls"] ?? 0}" : "-";

    private static string Trunc(string? s, int n) => s == null ? "" : s.Length <= n ? s : s[..(n - 1)] + "…";

    private void WriteReports(TimeSpan elapsed, bool done) {
        var json = new JsonObject {
            ["kind"] = "entity-coverage-sweep", ["done"] = done, ["elapsedSeconds"] = Math.Round(elapsed.TotalSeconds),
            ["instances"] = new JsonArray(_instances.Select(i => (JsonNode) i).ToArray()),
            ["positionTolerance"] = PositionTolerance, ["registryNames"] = _registryNames.Count,
            ["unsyncedTypes"] = new JsonArray(TopTypes().Select(t => t.DeepClone()).ToArray()),
            ["scenes"] = _scenes.DeepClone()
        };
        File.WriteAllText(_jsonPath, json.ToJsonString(Json.Pretty));
        File.WriteAllText(_mdPath, Markdown(elapsed, done));
    }

    private string Markdown(TimeSpan elapsed, bool done) {
        var sb = new StringBuilder();
        sb.AppendLine($"# Entity coverage sweep {(done ? "" : "(in progress)")}");
        sb.AppendLine();
        sb.AppendLine($"Instances: {string.Join(", ", _instances)} (host first). Scenes: {_scenes.Count}. Elapsed: {elapsed:hh\\:mm\\:ss}. " +
                      $"Positions compared at > {PositionTolerance} units in two samples 1 s apart. JSON: `{Path.GetFileName(_jsonPath)}`.");
        sb.AppendLine();
        sb.AppendLine($"Other connected instances at the start: {_othersLine} (a stuck one makes the fps columns drop).");
        sb.AppendLine();
        sb.AppendLine("| Scene | Status | Scene host | Entities | Synced (host) | Unsynced | ssmpId diffs | hp diffs | pos diffs | fps | rtt ms | SSMP entities | entity pkts/s in | id collisions | hp kept (black thread) | hp updates dropped | warn/err | server_tick_stall | net_loop_stall |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var r in _scenes.OfType<JsonObject>()) {
            var inst = r["instances"] as JsonObject;
            string C(string k) => (r[k] as JsonArray)?.Count.ToString(CultureInfo.InvariantCulture) ?? "-";
            string N(string k) => r["ssmpCounts"] is JsonObject sc ? ((int?) sc[k] ?? 0).ToString(CultureInfo.InvariantCulture) : "-";
            var fps = r["perf"] is JsonObject p
                ? string.Join("/", _instances.Select(i => Num(p[i]?["fpsAvg"]) is { } f ? Math.Round(f).ToString(CultureInfo.InvariantCulture) : "?"))
                : "-";
            sb.AppendLine($"| {r["scene"]} | {r["status"]}{(r["error"] != null ? ": " + Md((string?) r["error"]) : "")} | {r["sceneHost"] ?? "-"} | " +
                          $"{(inst == null ? "-" : string.Join("/", _instances.Select(i => inst[i]?["entities"]?.ToString() ?? "?")))} | " +
                          $"{inst?[Host]?["synced"]?.ToString() ?? "-"} | {C("unsynced")} | {C("idMismatches")} | {C("hpMismatches")} | {C("positionMismatches")} | {fps} | " +
                          $"{NetCol(r, "rtt")} | {NetCol(r, "entities")} | {NetCol(r, "entityIn")} | {N("idCollisions")} | {N("hpKept")} | {N("healthDropped")} | {C("logs")} | {N("tickStalls")} | {N("loopStalls")} |");
        }

        sb.AppendLine();
        sb.AppendLine("## TODO: unsynced enemy types");
        sb.AppendLine();
        sb.AppendLine("HealthManager objects without an SSMP id (active, alive), grouped by base name. `in registry` = the name is in " +
                      "SSMP's entity-registry.json, so it is known but was not synced in that scene.");
        sb.AppendLine();
        foreach (var t in TopTypes()) {
            var scenes = string.Join(", ", ((JsonArray) t["scenes"]!).Select(s => (string?) s));
            var comps = t["components"] is JsonArray c && c.Count > 0 ? $" components: {string.Join(", ", c.Select(x => (string?) x))};" : "";
            var fsms = t["fsms"] is JsonArray f && f.Count > 0 ? $" fsms: {string.Join(", ", f.Select(x => (string?) x))};" : "";
            sb.AppendLine($"- [ ] **{Md((string?) t["name"])}** ×{t["count"]} in {scenes}{((bool?) t["inRegistry"] == true ? " (in registry)" : "")};" +
                          $"{comps}{fsms} e.g. `{t["examplePath"]}`");
        }

        foreach (var r in _scenes.OfType<JsonObject>()) {
            var hasDetail = new[] { "idMismatches", "hpMismatches", "positionMismatches", "problems", "registryWarnings" }
                .Any(k => r[k] is JsonArray { Count: > 0 }) || r["logs"] is JsonArray { Count: > 0 } || r["ssmpEvents"] is JsonArray { Count: > 0 };
            if (!hasDetail) continue;
            sb.AppendLine();
            sb.AppendLine($"## {r["scene"]}");
            foreach (var p in (r["problems"] as JsonArray ?? [])) sb.AppendLine($"- problem: {Md((string?) p)}");
            foreach (var d in (r["idMismatches"] as JsonArray ?? []).OfType<JsonObject>()) {
                foreach (var (k, v) in d) {
                    if (k == "vs" || v is not JsonArray { Count: > 0 } a) continue;
                    sb.AppendLine($"- [ ] ssmpIds {k} (vs {d["vs"]}): {string.Join(", ", a.Select(x => $"{x?["ssmpId"]} {x?["name"]}"))}");
                }
            }

            foreach (var h in (r["hpMismatches"] as JsonArray ?? []).OfType<JsonObject>()) {
                sb.AppendLine($"- [ ] hp differs: ssmpId {h["ssmpId"]} {h["name"]}: {Host} {h[Host]} vs {h["vs"]} {h[(string) h["vs"]!]}");
            }

            foreach (var p in (r["positionMismatches"] as JsonArray ?? []).OfType<JsonObject>()) {
                sb.AppendLine($"- [ ] position differs by {p["distance"]}: ssmpId {p["ssmpId"]} {p["name"]} ({Host} {p[Host]?.ToJsonString()} vs {p["vs"]} {p[(string) p["vs"]!]?.ToJsonString()})");
            }

            foreach (var w in (r["registryWarnings"] as JsonArray ?? [])) sb.AppendLine($"- registry: {Md((string?) w)}");
            foreach (var e in (r["ssmpEvents"] as JsonArray ?? []).OfType<JsonObject>()) sb.AppendLine($"- {e["instance"]} {e["name"]}: {Md((string?) e["summary"])}");
            foreach (var l in (r["logs"] as JsonArray ?? []).OfType<JsonObject>()) {
                sb.AppendLine($"- {l["level"]} ×{l["count"]} ({string.Join(",", ((JsonArray) l["instances"]!).Select(x => (string?) x))}): `{Md((string?) l["message"])}`");
            }
        }

        return sb.ToString();
    }

    /// <summary>"a/b/c" of one net_stats field (perf.net, SSMP's client view) per instance.</summary>
    private string NetCol(JsonObject r, string field) =>
        r["perf"] is JsonObject p
            ? string.Join("/", _instances.Select(i => Num(p[i]?["net"]?[field]) is { } v ? Math.Round(v, 1).ToString(CultureInfo.InvariantCulture) : "?"))
            : "-";

    private static string Md(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ").Replace("`", "'");
}
