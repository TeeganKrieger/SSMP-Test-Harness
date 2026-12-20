using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// census: visit every scene of a list (split over N instances, concurrently), record each HealthManager entity (type, hp,
/// SSMP registered or not) and the persistent items (classified with SSMP's save-field-classes.json). Resumable: the
/// result file census.json is the state; finished scenes are skipped on the next run. Writes census.json + census.md.
/// </summary>
internal sealed class Census(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    private readonly object _lock = new();
    private readonly JsonObject _scenes = new();
    private readonly HashSet<string> _dead = new();
    private SaveClasses _classes = null!;
    private string _jsonPath = "", _mdPath = "";
    private DateTime _started = DateTime.UtcNow;
    private List<string> _instances = new();
    private int _total, _done;
    private readonly Dictionary<string, string> _perInstanceNote = new();

    private string V(string n, string d = "") => Hx.Var(vars, n, d);
    private int I(string n, int d) => Hx.IntVar(vars, n, d);

    /// <summary>Scene variants that hang scene/load (see scenes/unloadable-scenes.txt).</summary>
    internal static readonly System.Text.RegularExpressions.Regex UnloadableName = new(@"(_boss$|_boss_|_caravan$|_festival$|_pre$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public async Task<int> Run() {
        _classes = SaveClasses.Load(V("classes").Length > 0 ? V("classes") : null, V("registry").Length > 0 ? V("registry") : null, m => output.WriteLine($"(warning: {m})"));
        if (Hx.BoolVar(vars, "reaggregate", false)) return Reaggregate();
        var connected = await Hx.Connected(backend);
        _instances = Hx.ListVar(vars, "instances");
        if (_instances.Count == 0) _instances = connected;
        var missing = _instances.Where(i => !connected.Contains(i)).ToList();
        if (_instances.Count == 0 || missing.Count > 0) throw new CliError($"census: instances not connected: {string.Join(", ", missing.Count > 0 ? missing : _instances)} (connected: {string.Join(", ", connected)})");

        var outDir = V("out").Length > 0 ? V("out") : Path.Combine(Program.ReportDir(), "census");
        Directory.CreateDirectory(outDir);
        _jsonPath = Path.Combine(outDir, "census.json");
        _mdPath = Path.Combine(outDir, "census.md");
        if (Hx.BoolVar(vars, "resume", true) && File.Exists(_jsonPath)) {
            try {
                var old = JsonNode.Parse(File.ReadAllText(_jsonPath)) as JsonObject;
                foreach (var (k, v) in old?["scenes"] as JsonObject ?? new JsonObject()) _scenes[k] = v?.DeepClone();
                MarkKnownUnloadable();
                if (DateTime.TryParse((string?) old?["startedAt"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var st)) _started = st;
            } catch (System.Text.Json.JsonException) {
                output.WriteLine($"(existing {_jsonPath} unreadable; starting fresh)");
            }
        }

        var list = await SceneList.Load(backend, vars, _instances[0], output);
        var retryFailed = Hx.BoolVar(vars, "retryFailed", false);
        var retryUnloadable = Hx.BoolVar(vars, "retryUnloadable", false);
        var todo = list.Where(s => !(_scenes[s.scene] is JsonObject r && ((string?) r["status"] == "ok" || ((string?) r["status"] == "unloadable" && !retryUnloadable) || ((string?) r["status"] != "not-run" && !retryFailed)))).ToList();
        var maxScenes = I("maxScenes", 0);
        if (maxScenes > 0) todo = todo.Take(maxScenes).ToList();
        _total = todo.Count;
        output.WriteLine($"census: {todo.Count} scene(s) to do ({list.Count - todo.Count} already recorded) on {string.Join(", ", _instances)}; out {outDir}");
        var queue = new ConcurrentQueue<(string scene, string gate, int attempt)>(todo.Select(t => (t.scene, t.gate, 0)));
        var god = Hx.BoolVar(vars, "god", true);
        var workers = _instances.Select(i => Worker(i, queue, god)).ToList();
        await Task.WhenAll(workers);
        // Leftovers (all instances died): record as not-run so a resume picks them up.
        while (queue.TryDequeue(out var left)) {
            lock (_lock) _scenes[left.scene] = new JsonObject { ["scene"] = left.scene, ["gate"] = left.gate, ["status"] = "not-run", ["error"] = "no live instance left" };
        }

        var safe = V("safeScene", "Bay_01");
        foreach (var i in _instances.Where(i => !_dead.Contains(i))) {
            if (god) await Hx.Call(backend, i, "hero/godmode", new JsonObject { ["on"] = false }, 10000);
            if (safe.Length > 0 && safe != "none") await Hx.Call(backend, i, "scene/load", new JsonObject { ["scene"] = safe, ["gate"] = "left1" }, 60000);
        }

        var agg = Write(final: true);
        var t = agg["totals"]!;
        var res = FlowContext.Result;
        res.Evidence = $"{t["ok"]}/{t["scenes"]} scenes ok, {t["entities"]} entities ({t["registered"]} registered, {t["unregistered"]} not), {t["types"]} types ({t["unregisteredTypes"]} unregistered), {t["failed"]} failed";
        res.ReportPath = _mdPath;
        if ((int) t["failed"]! > 0) res.Issues.Add($"{t["failed"]} scene(s) failed to load or not run (census.md)");
        if ((int) t["unloadable"]! > 0) output.WriteLine($"({t["unloadable"]} scene(s) marked unloadable by the load watchdog: not counted as failures)");
        if (_dead.Count > 0) res.Issues.Add($"instance(s) died during census: {string.Join(", ", _dead)}");
        output.WriteLine($"census done: {res.Evidence}; {_mdPath}");
        return (int) t["failed"]! == 0 && _dead.Count == 0 ? 0 : 1;
    }

    private int Reaggregate() {
        var outDir = V("out").Length > 0 ? V("out") : Path.Combine(Program.ReportDir(), "census");
        _jsonPath = Path.Combine(outDir, "census.json");
        _mdPath = Path.Combine(outDir, "census.md");
        if (!File.Exists(_jsonPath)) throw new CliError($"reaggregate: {_jsonPath} not found");
        var old = JsonNode.Parse(File.ReadAllText(_jsonPath)) as JsonObject ?? throw new CliError("reaggregate: census.json is not an object");
        foreach (var (k, v) in old["scenes"] as JsonObject ?? new JsonObject()) _scenes[k] = v?.DeepClone();
        MarkKnownUnloadable();
        _instances = (old["instances"] as JsonArray ?? []).Select(x => (string) x!).ToList();
        if (DateTime.TryParse((string?) old["startedAt"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var st)) _started = st;
        var agg = Write(final: true);
        output.WriteLine($"reaggregated {_scenes.Count} scene(s): {agg["totals"]!["activeTypes"]} active types, {agg["totals"]!["inactiveOnlyTypes"]} inactive-only; {_mdPath}");
        return 0;
    }

    /// <summary>Old results: scenes of the known-unloadable variants that failed to load are "unloadable", not failures.</summary>
    private void MarkKnownUnloadable() {
        foreach (var (k, v) in _scenes)
            if (v is JsonObject r && (string?) r["status"] == "load-failed" && UnloadableName.IsMatch(k)) r["status"] = "unloadable";
    }

    private async Task Worker(string instance, ConcurrentQueue<(string scene, string gate, int attempt)> queue, bool god) {
        if (god) await Hx.Call(backend, instance, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
        while (!FlowContext.Ct.IsCancellationRequested && queue.TryDequeue(out var item)) {
            JsonObject row;
            try {
                row = await VisitScene(instance, item.scene, item.gate);
            } catch (Exception e) when (e is not OperationCanceledException) {
                row = new JsonObject { ["scene"] = item.scene, ["gate"] = item.gate, ["instance"] = instance, ["status"] = "error", ["error"] = e.Message };
            }

            var alive = await Alive(instance);
            if (alive != null && (string?) row["status"] == "load-failed" && !alive.StartsWith("disconnected") && !alive.StartsWith("status unavailable")) {
                // Load watchdog: the scene hung the loader (instance stuck in a transition). Abort via to-main-menu (+ the plan's rebring), mark the scene unloadable.
                row["status"] = "unloadable";
                row["reason"] = $"hang: {alive}";
                row["error"] = $"{row["error"]} (watchdog: {alive})";
                output.WriteLine($"[{instance}] {item.scene} hung the loader ({alive}); recovering (to-main-menu + rebring), scene marked unloadable");
                var back = FlowContext.ForceRecover != null && await FlowContext.ForceRecover(instance);
                if (back) {
                    if (god) await Hx.Call(backend, instance, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
                    Record(row, instance);
                    continue;
                }

                Record(row, instance);
                lock (_lock) _dead.Add(instance);
                output.WriteLine($"[{instance}] DEAD: could not be brought back after {item.scene}; its remaining work goes to the other instances");
                return;
            }

            if (alive != null) {
                // The instance (or its session) is gone: this scene's result says nothing about the scene.
                if (item.attempt < 2) queue.Enqueue((item.scene, item.gate, item.attempt + 1));
                else Record(row, instance);
                lock (_lock) _dead.Add(instance);
                output.WriteLine($"[{instance}] DEAD after {item.scene}: {alive}; its remaining work goes to the other instances");
                return;
            }

            Record(row, instance);
        }
    }

    private void Record(JsonObject row, string instance) {
        lock (_lock) {
            _scenes[(string) row["scene"]!] = row;
            _done++;
            var ents = row["entities"] as JsonArray;
            output.WriteLine($"[{_done}/{_total}] {instance,-8} {Hx.Trunc((string?) row["scene"], 26),-26} {(string?) row["status"],-11} " +
                             $"ents {ents?.Count.ToString() ?? "-"} (unreg {ents?.Count(e => (bool?) e?["registered"] != true).ToString() ?? "-"}) items {(row["items"] as JsonArray)?.Count.ToString() ?? "-"}" +
                             ((string?) row["error"] is { } er ? "  " + Hx.Trunc(er, 90) : ""));
            Write(final: false);
        }
    }

    /// <summary>null when the instance is fine; else why not (after one /unstick attempt).</summary>
    private async Task<string?> Alive(string instance) {
        for (var attempt = 0; attempt < 2; attempt++) {
            var st = await Hx.Call(backend, instance, "status", null, 15000);
            if (!Hx.Ok(st)) {
                if (!(await Hx.Connected(backend)).Contains(instance)) return "disconnected from the harness";
            } else {
                var g = Hx.R(st)?["game"];
                var gs = (string?) g?["gameState"];
                if (gs == "MAIN_MENU") return "at the main menu";
                var ssmp = Hx.R(st)?["ssmp"];
                var stuck = (bool?) g?["isInSceneTransition"] == true || gs is "EXITING_LEVEL" or "LOADING" or "ENTERING_LEVEL";
                if (!stuck) return null;
                if (attempt == 0) {
                    await Hx.Call(backend, instance, "ssmp/command", new JsonObject { ["text"] = "/unstick" }, 10000);
                    await Task.Delay(6000, FlowContext.Ct);
                    continue;
                }

                return $"stuck in {gs}{(ssmp != null ? "" : "")}";
            }

            await Task.Delay(3000, FlowContext.Ct);
        }

        return "status unavailable";
    }

    private readonly Stopwatch _labelSw = Stopwatch.StartNew();

    /// <summary>Overlay: "Census: scene X (i/n)" on the visiting instance, with an ETA from the average scene time.</summary>
    private void LabelScene(string instance, string scene) {
        try {
            int done, total;
            lock (_lock) { done = _done; total = _total; }
            var args = new JsonObject { ["phase"] = $"Census: scene {scene} ({Math.Min(done + 1, total)}/{total})", ["progress"] = $"{done}/{total}" };
            if (done > 0) args["eta"] = OverlayLabel.Eta(_labelSw.Elapsed.TotalSeconds / done * (total - done));
            OverlayLabel.Set(backend, [instance], args);
        } catch {
            // best effort
        }
    }

    private async Task<JsonObject> VisitScene(string instance, string scene, string gate) {
        var sw = Stopwatch.StartNew();
        var row = new JsonObject { ["scene"] = scene, ["gate"] = gate, ["instance"] = instance, ["at"] = DateTime.UtcNow.ToString("o") };
        var seq = await backend.LatestEventSeq();
        var wd = I("sceneWatchdogMs", 60000); // total budget for scene/load + arriving in the scene
        var ltm = I("loadTimeoutMs", 60000);
        if (SlowScenes.Load().ContainsKey(scene)) { wd = Math.Max(wd, I("slowSceneWatchdogMs", 180000)); ltm = Math.Max(ltm, wd); row["slowScene"] = true; }
        row["timeoutMs"] = wd;
        LabelScene(instance, scene);
        var load = await Hx.Call(backend, instance, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate }, Math.Min(ltm, wd));
        if (!Hx.Ok(load)) {
            row["status"] = "load-failed";
            row["error"] = Hx.Err(load);
            row["reason"] = LoadFailReason(Hx.Err(load));
            return row;
        }

        var why = await Hx.WaitInScene(backend, instance, scene, (int) Math.Max(3000, wd - sw.ElapsedMilliseconds));
        if (why != null) {
            row["status"] = "load-failed";
            row["error"] = why;
            row["reason"] = LoadFailReason(why);
            return row;
        }

        await Task.Delay(I("settleMs", 2500), FlowContext.Ct);
        // fps over the settled period only (the window ends now, so it starts after the load: the load frames are excluded).
        var window = Math.Max(0.5, (I("settleMs", 2500) - 400) / 1000.0);
        var perfR = await Hx.Call(backend, instance, "perf", new JsonObject { ["window"] = window }, 10000);
        if (Hx.Ok(perfR) && Hx.R(perfR) is JsonObject perf) {
            row["fpsAvg"] = perf["fpsAvg"]?.DeepClone();
            row["fpsCap"] = perf["fpsCap"]?.DeepClone();
            row["fpsMin"] = perf["fpsMin"]?.DeepClone();
            row["fpsWindowS"] = window;
        }

        var ssmp = await Hx.Call(backend, instance, "ssmp/status", null, 10000);
        var connected = Hx.Ok(ssmp) && (bool?) Hx.R(ssmp)?["connected"] == true;
        row["ssmpConnected"] = connected;
        row["sceneHost"] = Hx.Ok(ssmp) ? Hx.R(ssmp)?["isSceneHost"]?.DeepClone() : null;
        var ents = await Hx.Call(backend, instance, "entities", new JsonObject { ["details"] = true, ["spawns"] = true, ["includeInactive"] = true, ["includeDead"] = true }, 30000);
        if (!Hx.Ok(ents)) {
            row["status"] = "error";
            row["error"] = "entities: " + Hx.Err(ents);
            return row;
        }

        var entities = new JsonArray();
        foreach (var e in (Hx.R(ents)?["entities"] as JsonArray ?? []).OfType<JsonObject>()) {
            var name = (string?) e["name"];
            var bn = (string?) e["baseName"] ?? Hx.BaseName(name);
            var regType = _classes.RegistryType(name, bn);
            var isActive = (bool?) e["active"] != false;
            var ssmpType = (string?) e["ssmpType"];
            entities.Add(new JsonObject {
                ["name"] = name, ["baseName"] = bn, ["path"] = (string?) e["path"], ["hp"] = e["hp"]?.DeepClone(), ["initHp"] = e["initHp"]?.DeepClone(),
                ["active"] = e["active"]?.DeepClone(), ["isDead"] = e["isDead"]?.DeepClone(), ["position"] = e["position"]?.DeepClone(),
                ["enemyType"] = (string?) e["enemyType"], ["isBossGuess"] = e["isBossGuess"]?.DeepClone(),
                ["components"] = e["components"]?.DeepClone(), ["fsms"] = e["fsms"]?.DeepClone(), ["spawns"] = e["spawns"] is JsonArray { Count: > 0 } sp ? sp.DeepClone() : null,
                ["ssmpId"] = e["ssmpId"]?.DeepClone(), ["ssmpType"] = ssmpType, ["ssmpRoot"] = e["ssmpRoot"]?.DeepClone(), ["ssmpRole"] = e["ssmpRole"]?.DeepClone(), ["invincible"] = e["invincible"]?.DeepClone(), ["registered"] = e["ssmpId"] != null,
                ["registryType"] = regType, ["type"] = ssmpType ?? regType ?? "?" + bn,
                ["state"] = EntityState(isActive, name)
            });
        }

        row["entities"] = entities;
        var items = new JsonArray();
        if (Hx.BoolVar(vars, "items", true)) {
            var cand = await Hx.Call(backend, instance, "scenedata/list-candidates", new JsonObject { ["scene"] = scene }, 30000);
            if (Hx.Ok(cand)) {
                foreach (var it in (Hx.R(cand)?["items"] as JsonArray ?? []).OfType<JsonObject>()) {
                    var id = (string?) it["id"] ?? "";
                    var kind = ((string?) it["type"] ?? "").ToLowerInvariant().Contains("int") ? "int" : "bool";
                    var (cls, cat) = _classes.ClassifyItem((string?) it["scene"] ?? scene, id, kind);
                    items.Add(new JsonObject {
                        ["id"] = id, ["type"] = (string?) it["type"], ["current"] = it["current"]?.DeepClone(), ["class"] = cls, ["category"] = cat,
                        ["activation"] = (string?) it["activation"], ["path"] = (string?) it["path"], ["components"] = it["components"]?.DeepClone()
                    });
                }
            } else row["itemsError"] = Hx.Err(cand);
        }

        row["items"] = items;
        row["errors"] = new JsonArray((await Hx.NewErrors(backend, instance, seq)).Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        row["status"] = "ok";
        row["ms"] = sw.ElapsedMilliseconds;
        return row;
    }

    /// <summary>Why a scene did not load: timeout (scene/load or arrival exceeded the budget), scene-not-found, main-menu (instance dropped out) or error.</summary>
    internal static string LoadFailReason(string? err) {
        var e = err ?? "";
        if (e.Contains("scene_not_found", StringComparison.OrdinalIgnoreCase)) return "scene-not-found";
        if (e.Contains("main menu", StringComparison.OrdinalIgnoreCase)) return "main-menu";
        if (e.Contains("timeout", StringComparison.OrdinalIgnoreCase) || e.Contains("did not complete", StringComparison.OrdinalIgnoreCase) || e.Contains("not in ", StringComparison.OrdinalIgnoreCase) && e.Contains(" ms", StringComparison.Ordinal)) return "timeout";
        return "error";
    }

    /// <summary>active | pooled (inactive "(Clone)" instance of an object pool) | inactive.</summary>
    internal static string EntityState(bool active, string? name) => active ? "active" : name != null && name.Contains("(Clone)", StringComparison.Ordinal) ? "pooled" : "inactive";

    // Aggregation + output ----------------------------------------------------------------------------------------

    internal static JsonObject Aggregate(JsonObject scenes, IEnumerable<string> instances, DateTime started, bool done) {
        var types = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        int ents = 0, reg = 0, items = 0, itemsWorld = 0, itemsPersonal = 0, ok = 0, anySsmp = 0, entsActive = 0, entsInactive = 0, entsPooled = 0;
        var failed = new JsonArray();
        var unloadable = new JsonArray();
        // summoners: type -> (prefab|mechanism|action|fsm|state) -> {count, scenes}; baseName -> type for resolving spawned prefabs.
        var summ = new SortedDictionary<string, Dictionary<string, JsonObject>>(StringComparer.Ordinal);
        var typeOfBase = new Dictionary<string, string>(StringComparer.Ordinal);
        var perInst = new SortedDictionary<string, (int scenes, double sum, int n, double min)>(StringComparer.Ordinal);
        foreach (var (name, node) in scenes) {
            if (node is not JsonObject r) continue;
            if ((string?) r["status"] == "unloadable") {
                unloadable.Add(new JsonObject { ["scene"] = name, ["error"] = (string?) r["error"], ["reason"] = (string?) r["reason"] });
                continue;
            }

            if ((string?) r["status"] != "ok") {
                failed.Add(new JsonObject { ["scene"] = name, ["status"] = (string?) r["status"], ["reason"] = (string?) r["reason"], ["error"] = (string?) r["error"] });
                continue;
            }

            ok++;
            if ((bool?) r["ssmpConnected"] == true) anySsmp++;
            if ((string?) r["instance"] is { } inst) {
                perInst.TryGetValue(inst, out var pi);
                pi.scenes++;
                if (r["fpsAvg"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number) { pi.sum += (double) r["fpsAvg"]!; pi.n++; }
                if (r["fpsMin"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number) pi.min = pi.min == 0 ? (double) r["fpsMin"]! : Math.Min(pi.min, (double) r["fpsMin"]!);
                perInst[inst] = pi;
            }
            foreach (var e in (r["entities"] as JsonArray ?? []).OfType<JsonObject>()) {
                ents++;
                var state = EntityState((bool?) e["active"] != false, (string?) e["name"]);
                var isActive = state == "active";
                if (isActive) entsActive++; else if (state == "pooled") { entsPooled++; entsInactive++; } else entsInactive++;
                var type = (string?) e["type"] ?? "?";
                if ((string?) e["baseName"] is { } bnm && !typeOfBase.ContainsKey(bnm)) typeOfBase[bnm] = type;
                foreach (var sp in (e["spawns"] as JsonArray ?? []).OfType<JsonObject>()) {
                    if (!summ.TryGetValue(type, out var m)) summ[type] = m = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                    var key = $"{sp["prefab"]}|{sp["mechanism"]}|{sp["action"]}|{sp["fsm"]}|{sp["state"]}";
                    if (!m.TryGetValue(key, out var rec))
                        m[key] = rec = new JsonObject { ["prefab"] = (string?) sp["prefab"], ["mechanism"] = (string?) sp["mechanism"], ["action"] = (string?) sp["action"], ["fsm"] = (string?) sp["fsm"], ["state"] = (string?) sp["state"], ["from"] = (string?) sp["from"], ["entities"] = 0, ["scenes"] = new JsonArray() };
                    rec["entities"] = (int) rec["entities"]! + 1;
                    if (!((JsonArray) rec["scenes"]!).Any(x => (string?) x == name)) ((JsonArray) rec["scenes"]!).Add(name);
                }

                if (!types.TryGetValue(type, out var t)) {
                    t = new JsonObject { ["type"] = type, ["known"] = !type.StartsWith('?'), ["count"] = 0, ["registeredCount"] = 0, ["unregisteredCount"] = 0, ["scenes"] = new JsonArray(), ["names"] = new JsonArray(), ["bossGuess"] = false, ["registryKnown"] = false,
                        ["activeCount"] = 0, ["inactiveCount"] = 0, ["pooledCount"] = 0, ["activeScenes"] = new JsonArray() };
                    types[type] = t;
                }

                t["count"] = (int) t["count"]! + 1;
                if (isActive) {
                    t["activeCount"] = (int) t["activeCount"]! + 1;
                    var asc = (JsonArray) t["activeScenes"]!;
                    if (!asc.Any(x => (string?) x == name)) asc.Add(name);
                } else {
                    t["inactiveCount"] = (int) t["inactiveCount"]! + 1;
                    if (state == "pooled") t["pooledCount"] = (int) t["pooledCount"]! + 1;
                }

                if ((bool?) e["registered"] == true) { reg++; t["registeredCount"] = (int) t["registeredCount"]! + 1; } else t["unregisteredCount"] = (int) t["unregisteredCount"]! + 1;
                if (e["registryType"] != null) t["registryKnown"] = true;
                if ((bool?) e["isBossGuess"] == true) t["bossGuess"] = true;
                var sc = (JsonArray) t["scenes"]!;
                if (!sc.Any(x => (string?) x == name)) sc.Add(name);
                var nm = (JsonArray) t["names"]!;
                if (nm.Count < 6 && (string?) e["baseName"] is { } bn && !nm.Any(x => (string?) x == bn)) nm.Add(bn);
            }

            foreach (var it in (r["items"] as JsonArray ?? []).OfType<JsonObject>()) {
                items++;
                if ((string?) it["class"] == "world") itemsWorld++; else if ((string?) it["class"] == "personal") itemsPersonal++;
            }
        }

        foreach (var t in types.Values) {
            var rc = (int) t["registeredCount"]!;
            var uc = (int) t["unregisteredCount"]!;
            t["registered"] = anySsmp == 0 ? "unknown (no SSMP connection during census)" : uc == 0 ? "yes" : rc == 0 ? "no" : "partial";
            t["sceneCount"] = ((JsonArray) t["scenes"]!).Count;
            t["activeSceneCount"] = ((JsonArray) t["activeScenes"]!).Count;
        }

        var summoners = new JsonArray();
        foreach (var (stype, m) in summ) {
            var spawned = new JsonArray();
            foreach (var rec in m.Values.OrderBy(r => (string?) r["prefab"], StringComparer.Ordinal).ThenBy(r => (string?) r["action"], StringComparer.Ordinal)) {
                var pf = (string?) rec["prefab"] ?? "";
                var pb = Hx.BaseName(pf.TrimStart('$')) ?? pf;
                var node = (JsonObject) rec.DeepClone();
                node["spawnedType"] = pf.Length > 0 && !pf.StartsWith('$') && typeOfBase.TryGetValue(pb, out var tt) ? tt : null;
                spawned.Add(node);
            }

            var mechs = new JsonArray(m.Values.Select(r => (string?) r["mechanism"]).Where(x => x != null).Distinct().OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
            summoners.Add(new JsonObject { ["type"] = stype, ["mechanisms"] = mechs, ["spawns"] = spawned });
        }

        var ordered = types.Values.OrderByDescending(t => (int) t["activeSceneCount"]!).ThenByDescending(t => (int) t["sceneCount"]!).ThenByDescending(t => (int) t["count"]!).ThenBy(t => (string?) t["type"], StringComparer.Ordinal).ToList();
        var unreg = ordered.Where(t => (int) t["unregisteredCount"]! > 0).ToList();
        return new JsonObject {
            ["kind"] = "census", ["version"] = 1, ["startedAt"] = started.ToString("o"), ["updatedAt"] = DateTime.UtcNow.ToString("o"), ["done"] = done,
            ["instances"] = new JsonArray(instances.Select(i => (JsonNode) JsonValue.Create(i)!).ToArray()),
            ["ssmpScenes"] = anySsmp,
            ["totals"] = new JsonObject {
                ["scenes"] = scenes.Count, ["ok"] = ok, ["failed"] = failed.Count, ["unloadable"] = unloadable.Count, ["entities"] = ents,
                ["entitiesActive"] = entsActive, ["entitiesInactive"] = entsInactive, ["entitiesPooled"] = entsPooled,
                ["activeTypes"] = types.Values.Count(t => (int) t["activeCount"]! > 0), ["inactiveOnlyTypes"] = types.Values.Count(t => (int) t["activeCount"]! == 0), ["registered"] = reg, ["unregistered"] = ents - reg,
                ["types"] = types.Count, ["unregisteredTypes"] = unreg.Count, ["items"] = items, ["itemsWorld"] = itemsWorld, ["itemsPersonal"] = itemsPersonal
            },
            ["perInstance"] = new JsonObject(perInst.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?) new JsonObject {
                ["scenes"] = kv.Value.scenes, ["fpsAvg"] = kv.Value.n > 0 ? Math.Round(kv.Value.sum / kv.Value.n, 1) : null, ["fpsMin"] = kv.Value.min > 0 ? Math.Round(kv.Value.min, 1) : null
            }))),
            ["types"] = new JsonArray(ordered.Select(t => (JsonNode) t).ToArray()),
            ["unregisteredTypes"] = new JsonArray(unreg.Select(t => (JsonNode) t.DeepClone()).ToArray()),
            ["summoners"] = summoners,
            ["failedScenes"] = failed, ["unloadableScenes"] = unloadable
        };
    }

    private JsonObject Write(bool final) {
        lock (_lock) {
            var agg = Aggregate(_scenes, _instances, _started, final);
            var full = new JsonObject();
            foreach (var (k, v) in agg) full[k] = v?.DeepClone();
            full["scenes"] = _scenes.DeepClone();
            Hx.WriteAtomic(_jsonPath, full.ToJsonString(Json.Pretty));
            Hx.WriteAtomic(_mdPath, Markdown(agg));
            // Remember the latest census for the tools that read it (CensusLocator), unless this is a scratch dir outside the report dir.
            if (V("out").Length == 0 || Path.GetFullPath(V("out")).StartsWith(Program.ReportDir(), StringComparison.Ordinal)) CensusLocator.Remember(_jsonPath);
            return agg;
        }
    }

    internal static string Markdown(JsonObject agg) {
        var t = (JsonObject) agg["totals"]!;
        var sb = new StringBuilder();
        sb.AppendLine($"# Census {((bool?) agg["done"] == true ? "" : "(in progress)")}");
        sb.AppendLine();
        sb.AppendLine($"Instances: {string.Join(", ", (agg["instances"] as JsonArray ?? []).Select(x => (string?) x))}. Scenes {t["scenes"]} (ok {t["ok"]}, failed/not run {t["failed"]}). " +
                      $"Entities {t["entities"]} (active {t["entitiesActive"]}, inactive {t["entitiesInactive"]} of which pooled clones {t["entitiesPooled"]}): registered {t["registered"]}, unregistered {t["unregistered"]}. " +
                      $"Types {t["types"]} ({t["activeTypes"]} active, {t["inactiveOnlyTypes"]} only ever inactive/pooled; {t["unregisteredTypes"]} with unregistered members). Unloadable scenes {t["unloadable"]}. " +
                      $"Persistent items {t["items"]} (world {t["itemsWorld"]}, personal {t["itemsPersonal"]}). SSMP connected in {agg["ssmpScenes"]} scene(s).");
        if (agg["perInstance"] is JsonObject pin && pin.Count > 0) {
            sb.AppendLine();
            sb.AppendLine("## Performance per instance");
            sb.AppendLine();
            sb.AppendLine("| Instance | Scenes | Avg fps (settled, mean of scene samples) | Min fps (settled, worst scene) |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (var (k, v) in pin) sb.AppendLine($"| {Hx.Md(k)} | {v?["scenes"]} | {v?["fpsAvg"]?.ToString() ?? "-"} | {v?["fpsMin"]?.ToString() ?? "-"} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Unregistered types (ranked by scenes, then count)");
        sb.AppendLine();
        sb.AppendLine("Type `?Name` = no SSMP type and no entity-registry.json entry (name shown). `registry` = the name is in the registry but this object was not synced.");
        sb.AppendLine();
        foreach (var x in (agg["unregisteredTypes"] as JsonArray ?? []).OfType<JsonObject>()) {
            sb.AppendLine($"- **{Hx.Md((string?) x["type"])}** x{x["count"]} (unreg {x["unregisteredCount"]}) in {x["sceneCount"]} scene(s){((bool?) x["registryKnown"] == true ? " [registry]" : "")}{((bool?) x["bossGuess"] == true ? " [boss?]" : "")}: " +
                          string.Join(", ", ((JsonArray) x["scenes"]!).Take(8).Select(s => (string?) s)) + (((JsonArray) x["scenes"]!).Count > 8 ? ", ..." : ""));
        }

        sb.AppendLine();
        var allTypes = (agg["types"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        sb.AppendLine("## Active entity types");
        sb.AppendLine();
        sb.AppendLine("Active = enabled at sample time. The Inactive column counts disabled instances of the same type (pooled `(Clone)`s count separately in brackets).");
        sb.AppendLine();
        sb.AppendLine("| Type | Active | Inactive (pooled) | Registered | Active in scenes | Example names |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var x in allTypes.Where(x => (int) x["activeCount"]! > 0)) {
            sb.AppendLine($"| {Hx.Md((string?) x["type"])} | {x["activeCount"]} | {x["inactiveCount"]} ({x["pooledCount"]}) | {x["registered"]} | {x["activeSceneCount"]}: {Hx.Md(string.Join(", ", ((JsonArray) x["activeScenes"]!).Take(5).Select(s => (string?) s)))} | {Hx.Md(string.Join(", ", ((JsonArray) x["names"]!).Select(s => (string?) s)))} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Inactive / pooled-only entity types");
        sb.AppendLine();
        sb.AppendLine("Never active when sampled (pool templates, disabled variants, spawned-later enemies).");
        sb.AppendLine();
        sb.AppendLine("| Type | Inactive (pooled) | Registered | Scenes | Example names |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var x in allTypes.Where(x => (int) x["activeCount"]! == 0)) {
            sb.AppendLine($"| {Hx.Md((string?) x["type"])} | {x["inactiveCount"]} ({x["pooledCount"]}) | {x["registered"]} | {x["sceneCount"]}: {Hx.Md(string.Join(", ", ((JsonArray) x["scenes"]!).Take(5).Select(s => (string?) s)))} | {Hx.Md(string.Join(", ", ((JsonArray) x["names"]!).Select(s => (string?) s)))} |");
        }

        if (agg["summoners"] is JsonArray sm && sm.Count > 0) {
            sb.AppendLine();
            sb.AppendLine("## Summoners (entity types with FSM/component spawn actions; `harness summoner-table` exports CSV)");
            sb.AppendLine();
            foreach (var x in sm.OfType<JsonObject>()) {
                sb.AppendLine($"- **{Hx.Md((string?) x["type"])}** [{string.Join(",", (x["mechanisms"] as JsonArray ?? []).Select(m => (string?) m))}]: " +
                              string.Join("; ", (x["spawns"] as JsonArray ?? []).OfType<JsonObject>().Take(10).Select(r => $"{(string.IsNullOrEmpty((string?) r["prefab"]) ? "?" : (string?) r["prefab"])}{((string?) r["spawnedType"] is { } stt ? " (" + stt + ")" : "")} via {r["action"]}")));
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Unloadable scenes (load watchdog)");
        sb.AppendLine();
        foreach (var f in (agg["unloadableScenes"] as JsonArray ?? []).OfType<JsonObject>()) sb.AppendLine($"- {f["scene"]}: {Hx.Md((string?) f["error"])}");
        sb.AppendLine();
        sb.AppendLine("## Scenes that failed or were not run");
        sb.AppendLine();
        foreach (var f in (agg["failedScenes"] as JsonArray ?? []).OfType<JsonObject>()) sb.AppendLine($"- {f["scene"]} ({f["status"]}{((string?) f["reason"] is { } rs ? ", reason " + rs : "")}): {Hx.Md((string?) f["error"])}");
        return sb.ToString();
    }
}

/// <summary>
/// Known slow / hanging scenes (scenes/slow-scenes.txt): scene/load timed out at 60 s in census2 or left an instance stuck in EXITING_LEVEL.
/// Census, entity-type-check candidates and the plan generators skip them unless includeSlow=true (plans: --include-slow); when included they
/// get the longer slowSceneWatchdogMs (default 180000) instead of sceneWatchdogMs. Root cause of the game hang is not investigated here.
/// </summary>
internal static class SlowScenes {
    public static Dictionary<string, string> Load() {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        try {
            foreach (var raw in File.ReadAllLines(CoverageSweep.ResolveSceneFile("slow-scenes.txt"))) {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var hash = line.IndexOf('#');
                var name = (hash >= 0 ? line[..hash] : line).Trim().Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (name != null) d[name] = hash >= 0 ? line[(hash + 1)..].Trim() : "slow";
            }
        } catch (CliError) {
            // no list shipped: nothing is skipped
        }

        return d;
    }
}

/// <summary>The census/sweep scene list: file (scenes/all-scenes.txt), inline scenes=A,B:gate, or sceneFile=live (`scenes/list`).</summary>
internal static class SceneList {
    public static async Task<List<(string scene, string gate)>> Load(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string instance, TextWriter output) {
        var includeUnverified = Hx.BoolVar(vars, "includeUnverified", false);
        var includeExcluded = Hx.BoolVar(vars, "includeExcluded", false);
        var lines = new List<string>();
        var inline = Hx.Var(vars, "scenes");
        var file = Hx.Var(vars, "sceneFile", "all-scenes.txt");
        if (inline.Length > 0) lines.AddRange(inline.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        else if (file == "live") {
            var r = await Hx.Call(backend, instance, "scenes/list", new JsonObject { ["includeExcluded"] = includeExcluded, ["source"] = "addressables" }, 20000);
            if (!Hx.Ok(r)) throw new CliError($"scenes/list on {instance}: {Hx.Err(r)} (the plugin needs the version with scenes/list; use sceneFile=all-scenes.txt)");
            foreach (var s in (Hx.R(r)?["scenes"] as JsonArray ?? []).OfType<JsonObject>()) lines.Add(((bool?) s["excluded"] == true ? "!" : "") + (string?) s["name"]);
        } else lines.AddRange(File.ReadAllLines(CoverageSweep.ResolveSceneFile(file)));
        var res = new List<(string, string)>();
        var seen = new HashSet<string>();
        var slow = inline.Length == 0 && !Hx.BoolVar(vars, "includeSlow", false) ? SlowScenes.Load() : new Dictionary<string, string>();
        var skippedSlow = new List<string>();
        foreach (var raw in lines) {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            var excluded = line.StartsWith('!');
            var unverified = line.StartsWith('?');
            line = line.TrimStart('!', '?');
            if ((excluded && !includeExcluded) || (unverified && !includeUnverified)) continue;
            var parts = line.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
            var scene = parts[0];
            var gate = parts.Length > 1 ? parts[1] : "left1";
            if (scene.Contains(':')) { gate = scene[(scene.IndexOf(':') + 1)..]; scene = scene[..scene.IndexOf(':')]; }
            if (slow.ContainsKey(scene)) { skippedSlow.Add(scene); continue; }
            if (seen.Add(scene)) res.Add((scene, gate));
        }

        if (skippedSlow.Count > 0) output.WriteLine($"({skippedSlow.Count} known slow/hanging scene(s) skipped: includeSlow=true to include; list in scenes/slow-scenes.txt)");

        if (Hx.BoolVar(vars, "includeUnloadable", false) && file != "live") {
            foreach (var raw in File.ReadAllLines(CoverageSweep.ResolveSceneFile("unloadable-scenes.txt"))) {
                var line = raw.Split('#')[0].Trim();
                if (line.Length > 0 && seen.Add(line.Split((char[]?) null)[0])) res.Add((line.Split((char[]?) null)[0], "left1"));
            }
        }

        var startAt = Hx.Var(vars, "startAt");
        if (startAt.Length > 0) {
            var idx = res.FindIndex(s => s.Item1.Equals(startAt, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new CliError($"startAt: scene '{startAt}' is not in the list");
            res = res.Skip(idx).ToList();
        }

        if (res.Count == 0) throw new CliError("No scenes (scenes=A,B or sceneFile=...)");
        return res;
    }
}
