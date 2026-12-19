using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// entity-type-check: one entity type, two instances (host + client) in a census scene where it appears. Verifies over a
/// few seconds that it is registered on both, hp matches, positions/animation/FSM state agree, damage from the client
/// reaches the host, a kill by the client kills it on both and nothing dies twice.
/// </summary>
internal sealed class EntityTypeCheck(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    private sealed record Check(string Name, bool Pass, string Detail, bool Skipped = false);
    private string Host = "", Client = "";
    private string V(string n, string d = "") => Hx.Var(vars, n, d);

    public async Task<int> Run() {
        Host = V("hostInstance", "pc-a");
        Client = V("clientInstance", "pc-a-2");
        var type = V("type");
        if (type.Length == 0) throw new CliError("entity-type-check needs --var type=<ssmpType or object base name>");
        var res = FlowContext.Result;
        var connected = await Hx.Connected(backend);
        foreach (var i in new[] { Host, Client }) if (!connected.Contains(i)) throw new CliError($"instance {i} not connected (connected: {string.Join(", ", connected)})");

        var candidates = PickCandidates(type);
        if (candidates.Count == 0) {
            res.Evidence = $"{type}: no census scene contains this type";
            res.Issues.Add(res.Evidence);
            output.WriteLine($"FAIL {type}: {res.Evidence}");
            return 1;
        }

        // Two pairs must not test in the same room at once (a third/fourth player changes scene host and hp scaling).
        var tries = Hx.IntVar(vars, "tries", 3);
        candidates = await ReserveOrder(candidates);
        List<Check> checks = new();
        JsonObject? last = null;
        string scene = "", entity = "";
        for (var t = 0; t < Math.Min(tries, candidates.Count); t++) {
            var c = candidates[t];
            scene = c.scene;
            lock (Busy) Busy.Add(c.scene);
            List<Check> cks;
            JsonObject info;
            try {
                (cks, info) = await RunOnce(type, c);
            } finally {
                lock (Busy) Busy.Remove(c.scene);
            }

            checks = cks;
            last = info;
            entity = (string?) info["entity"] ?? "";
            if ((bool?) info["retry"] != true) break;
            output.WriteLine($"  {type}: {scene}: {info["reason"]}; trying the next scene");
        }

        var failed = checks.Where(c => !c.Pass && !c.Skipped).ToList();
        var line = string.Join(" ", checks.Select(c => $"{c.Name}={(c.Skipped ? "skip" : c.Pass ? "ok" : "FAIL")}"));
        var fps = last?["fps"];
        res.Evidence = $"{type} @ {scene}: {line}{(fps != null ? $" fps {fps["host"]}/{fps["client"]}" : "")}";
        foreach (var f in failed) res.Issues.Add($"{type}: {f.Name}: {f.Detail}");
        if (last != null) {
            res.Metrics["fps"] = fps?.DeepClone();
            res.Metrics["scene"] = scene;
            res.Metrics["entity"] = entity;
        }

        var report = new JsonObject {
            ["kind"] = "entity-type-check", ["type"] = type, ["scene"] = scene, ["host"] = Host, ["client"] = Client, ["at"] = DateTime.UtcNow.ToString("o"),
            ["pass"] = failed.Count == 0 && checks.Count > 0, ["checks"] = new JsonArray(checks.Select(c => (JsonNode) new JsonObject { ["name"] = c.Name, ["pass"] = c.Pass, ["skipped"] = c.Skipped, ["detail"] = c.Detail }).ToArray()),
            ["info"] = last?.DeepClone()
        };
        var dir = Path.Combine(Program.ReportDir(), "entity-checks");
        var path = Path.Combine(dir, $"{System.Text.RegularExpressions.Regex.Replace(type, @"[^A-Za-z0-9_.-]", "_")}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
        Hx.WriteAtomic(path, report.ToJsonString(Json.Pretty));
        res.ReportPath = path;
        output.WriteLine($"{(failed.Count == 0 && checks.Count > 0 ? "PASS" : "FAIL")} {res.Evidence}");
        foreach (var f in failed) output.WriteLine($"  - {f.Name}: {f.Detail}");
        return failed.Count == 0 && checks.Count > 0 ? 0 : 1;
    }

    private static readonly HashSet<string> Busy = new(StringComparer.Ordinal);

    /// <summary>Candidates not in use by another running check first; if all are busy, wait (max 60 s) for the first to free up.</summary>
    private async Task<List<Cand>> ReserveOrder(List<Cand> candidates) {
        for (var n = 0; n < 120; n++) {
            lock (Busy) {
                var free = candidates.Where(c => !Busy.Contains(c.scene)).ToList();
                if (free.Count > 0 || candidates.Count == 0) return free.Concat(candidates.Where(c => Busy.Contains(c.scene))).ToList();
            }

            await Task.Delay(500, FlowContext.Ct);
        }

        return candidates;
    }

    private sealed record Cand(string scene, string gate, string path, string name, int sceneEntities);

    private List<Cand> PickCandidates(string type) {
        if (V("scene").Length > 0) return [new Cand(V("scene"), V("gate", "left1"), V("entityPath"), V("entityName"), 0)];
        var file = V("census", Path.Combine(Program.ReportDir(), "census", "census.json"));
        if (!File.Exists(file)) throw new CliError($"census file {file} not found (run `harness flow census` or pass --var scene=<scene>)");
        var doc = JsonNode.Parse(File.ReadAllText(file))!;
        var res = new List<(Cand c, int score)>();
        foreach (var (sname, node) in doc["scenes"] as JsonObject ?? new JsonObject()) {
            if (node is not JsonObject r || (string?) r["status"] != "ok") continue;
            var ents = (r["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var match = ents.Where(e => Matches(e, type) && (bool?) e["isDead"] != true && (bool?) e["active"] != false).ToList();
            if (match.Count == 0) continue;
            var best = match.OrderByDescending(e => (bool?) e["registered"] == true).First();
            // Few other entities = less noise; registered ones first (the check must pass there).
            res.Add((new Cand(sname, (string?) r["gate"] ?? "left1", (string?) best["path"] ?? "", (string?) best["name"] ?? "", ents.Count), (bool?) best["registered"] == true ? 0 : 1000 + ents.Count));
            res[^1] = (res[^1].c, res[^1].score + ents.Count);
        }

        var ordered = res.OrderBy(x => x.score).Select(x => x.c).ToList();
        // preferScene (entity-matrix plans): the representative scene first, the other census scenes as fallback.
        var prefer = V("preferScene");
        if (prefer.Length > 0) ordered = ordered.OrderBy(c => string.Equals(c.scene, prefer, StringComparison.Ordinal) ? 0 : 1).ToList();
        return ordered;
    }

    private static bool Matches(JsonObject e, string type) =>
        string.Equals((string?) e["type"], type, StringComparison.OrdinalIgnoreCase) || string.Equals((string?) e["ssmpType"], type, StringComparison.OrdinalIgnoreCase) ||
        string.Equals((string?) e["baseName"], type, StringComparison.OrdinalIgnoreCase) || string.Equals((string?) e["name"], type, StringComparison.OrdinalIgnoreCase);

    private async Task<List<JsonObject>> Ents(string instance, string? name, bool dead = true) {
        var args = new JsonObject { ["details"] = true, ["includeInactive"] = true, ["includeDead"] = dead };
        if (!string.IsNullOrEmpty(name)) args["name"] = name;
        var r = await Hx.Call(backend, instance, "entities", args, 20000);
        if (!Hx.Ok(r)) return [];
        var list = (Hx.R(r)?["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        list.AddRange((Hx.R(r)?["destroyed"] as JsonArray ?? []).OfType<JsonObject>());
        return list;
    }

    private static JsonObject? Find(List<JsonObject> list, long? id, string path) =>
        (id != null ? list.FirstOrDefault(e => Hx.Long(e["ssmpId"]) == id && (bool?) e["destroyed"] != true) ?? list.FirstOrDefault(e => Hx.Long(e["ssmpId"]) == id) : null) ??
        list.FirstOrDefault(e => (string?) e["path"] == path && (bool?) e["destroyed"] != true);

    private static bool IsDead(JsonObject? e) => e == null || (bool?) e["isDead"] == true || (bool?) e["active"] == false || (bool?) e["destroyed"] == true;

    private static double Dist(JsonObject a, JsonObject b) {
        double? ax = Hx.Num(a["position"]?["x"]), ay = Hx.Num(a["position"]?["y"]), bx = Hx.Num(b["position"]?["x"]), by = Hx.Num(b["position"]?["y"]);
        return ax == null || ay == null || bx == null || by == null ? 0 : Math.Sqrt((ax.Value - bx.Value) * (ax.Value - bx.Value) + (ay.Value - by.Value) * (ay.Value - by.Value));
    }

    private async Task<(List<Check>, JsonObject)> RunOnce(string type, Cand c) {
        var checks = new List<Check>();
        var info = new JsonObject { ["scene"] = c.scene };
        var seq = await backend.LatestEventSeq();
        var loadMs = Hx.IntVar(vars, "loadTimeoutMs", 60000);
        foreach (var i in new[] { Host, Client }) {
            var l = await Hx.Call(backend, i, "scene/load", new JsonObject { ["scene"] = c.scene, ["gate"] = c.gate }, loadMs);
            if (!Hx.Ok(l)) { checks.Add(new Check("load", false, $"{i}: {Hx.Err(l)}")); info["retry"] = true; info["reason"] = $"{i} load failed"; return (checks, info); }
        }

        foreach (var i in new[] { Host, Client }) {
            var why = await Hx.WaitInScene(backend, i, c.scene, 30000);
            if (why != null) { checks.Add(new Check("load", false, $"{i}: {why}")); info["retry"] = true; info["reason"] = why; return (checks, info); }
        }

        if (Hx.BoolVar(vars, "god", true)) foreach (var i in new[] { Host, Client }) await Hx.Call(backend, i, "hero/godmode", new JsonObject { ["on"] = true }, 10000);
        // Exactly one scene host, SSMP connected on both.
        string? sceneHost = null;
        var connectedBoth = true;
        for (var n = 0; n < 30 && sceneHost == null; n++) {
            var hosts = new List<string>();
            connectedBoth = true;
            foreach (var i in new[] { Host, Client }) {
                var st = await Hx.Call(backend, i, "ssmp/status", null, 10000);
                if ((bool?) Hx.R(st)?["connected"] != true) connectedBoth = false;
                if ((bool?) Hx.R(st)?["isSceneHost"] == true) hosts.Add(i);
            }

            if (hosts.Count == 1 && connectedBoth) sceneHost = hosts[0];
            else await Task.Delay(500, FlowContext.Ct);
        }

        info["sceneHost"] = sceneHost;
        checks.Add(new Check("session", sceneHost != null, sceneHost != null ? $"scene host {sceneHost}" : connectedBoth ? "no unique scene host within 15 s" : "SSMP not connected on both instances"));
        if (sceneHost == null) return (checks, info);
        await Task.Delay(Hx.IntVar(vars, "settleMs", 3000), FlowContext.Ct);

        // Target on the host: by path from the census, else the first live entity of the type.
        var hostEnts = await Ents(Host, null);
        var target = (c.path.Length > 0 ? hostEnts.FirstOrDefault(e => (string?) e["path"] == c.path && (bool?) e["isDead"] != true) : null) ??
                     hostEnts.FirstOrDefault(e => (Matches(e, type) || (V("entityName").Length > 0 && ((string?) e["name"])?.Contains(V("entityName"), StringComparison.OrdinalIgnoreCase) == true)) && (bool?) e["isDead"] != true && (bool?) e["active"] != false);
        if (target == null) {
            info["retry"] = true;
            info["reason"] = "entity not present/alive in the scene on arrival (already killed?)";
            checks.Add(new Check("present", false, (string) info["reason"]!));
            return (checks, info);
        }

        var name = (string?) target["name"];
        var path = (string?) target["path"] ?? "";
        var id = Hx.Long(target["ssmpId"]);
        info["entity"] = $"{name} id={id?.ToString() ?? "-"} {(string?) target["ssmpType"]}";
        var isBoss = (bool?) target["isBossGuess"] == true && !Hx.BoolVar(vars, "allowBoss", false);
        string snap = $"etc-{DateTime.UtcNow:HHmmss}";
        foreach (var i in new[] { Host, Client }) await Hx.Call(backend, i, "scenedata/get", new JsonObject { ["diff"] = "snapshot", ["snapshot"] = snap }, 20000);

        var clientEnts = await Ents(Client, name);
        var cTarget = Find(clientEnts, id, path);
        var regHost = id != null;
        var regClient = cTarget != null && Hx.Long(cTarget["ssmpId"]) != null;
        checks.Add(new Check("registered", regHost && regClient && Hx.Long(cTarget!["ssmpId"]) == id,
            regHost ? (cTarget == null ? "host has ssmpId but the client has no such entity" : $"host id {id}, client id {cTarget["ssmpId"]}") : "no ssmpId on the host: entity type is not registered with SSMP"));
        if (!regHost || cTarget == null) {
            // Cannot compare anything further, but still record what the client has.
            info["clientHas"] = cTarget != null;
            await Restore(snap, c.scene);
            return (checks, info);
        }

        // Spawn parity window: from here to the end of the kill step.
        SpawnParity? parity = Hx.BoolVar(vars, "spawnParity", true) ? new SpawnParity(backend, [Host, Client], censusPath: V("census").Length > 0 ? V("census") : null) : null;
        if (parity != null) await parity.Start();
        // Observe: hp / position / animation / FSM state.
        var observeMs = Hx.IntVar(vars, "observeMs", 10000);
        var sampleMs = Math.Max(500, Hx.IntVar(vars, "sampleMs", 1000));
        var tol = double.TryParse(V("driftTolerance", "1.5"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tl) ? tl : 1.5;
        int samples = 0, hpDiff = 0, animSame = 0, animTotal = 0, fsmSame = 0, fsmTotal = 0, driftSamples = 0;
        double maxDrift = 0;
        double prevDrift = 0;
        double? fpsH = null, fpsC = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? hpDetail = null;
        while (sw.ElapsedMilliseconds < observeMs) {
            var h = Find(await Ents(Host, name), id, path);
            var cl = Find(await Ents(Client, name), id, path);
            if (h == null || cl == null) { await Task.Delay(sampleMs, FlowContext.Ct); continue; }
            samples++;
            var hh = Hx.Num(h["hp"]);
            var ch = Hx.Num(cl["hp"]);
            if (hh != null && ch != null && Math.Abs(hh.Value - ch.Value) > 0.01) { hpDiff++; hpDetail = $"host hp {hh} vs client hp {ch}"; }
            var d = Dist(h, cl);
            maxDrift = Math.Max(maxDrift, d);
            if (d > tol && prevDrift > tol) driftSamples++;
            prevDrift = d;
            if ((string?) h["anim"] != null || (string?) cl["anim"] != null) { animTotal++; if ((string?) h["anim"] == (string?) cl["anim"]) animSame++; }
            var fh = await ControlState(Host, id);
            var fc = await ControlState(Client, id);
            if (fh != null && fc != null) { fsmTotal++; if (fh == fc) fsmSame++; }
            if (fpsH == null && sw.ElapsedMilliseconds > observeMs / 2) {
                fpsH = Hx.Num(Hx.R(await Hx.Call(backend, Host, "perf", null, 10000))?["fpsAvg"]);
                fpsC = Hx.Num(Hx.R(await Hx.Call(backend, Client, "perf", null, 10000))?["fpsAvg"]);
            }

            await Task.Delay(sampleMs, FlowContext.Ct);
        }

        info["fps"] = new JsonObject { ["host"] = fpsH != null ? Math.Round(fpsH.Value) : null, ["client"] = fpsC != null ? Math.Round(fpsC.Value) : null };
        info["samples"] = samples; info["maxDrift"] = Math.Round(maxDrift, 2);
        checks.Add(new Check("samples", samples >= 2, $"{samples} paired sample(s) in {observeMs} ms"));
        checks.Add(new Check("hp", hpDiff == 0, hpDetail ?? $"equal in {samples} samples"));
        checks.Add(new Check("drift", driftSamples == 0, $"max {Hx.F(maxDrift)} units, {driftSamples} sample(s) over {Hx.F(tol)} twice in a row"));
        // Animations/FSM states legitimately differ for a moment; fail only when they (almost) never agree.
        checks.Add(animTotal == 0 ? new Check("anim", true, "no animator on the entity", true) : new Check("anim", animSame * 5 >= animTotal, $"same clip in {animSame}/{animTotal} samples"));
        checks.Add(fsmTotal == 0 ? new Check("fsm", true, "no Control FSM", true) : new Check("fsm", fsmSame * 5 >= fsmTotal, $"same Control state in {fsmSame}/{fsmTotal} samples"));

        var hp0 = Hx.Num(Find(await Ents(Host, name), id, path)?["hp"]) ?? 0;
        if (isBoss) {
            checks.Add(new Check("damage", true, "boss: use boss-matrix (allowBoss=true to hit it here)", true));
            checks.Add(new Check("kill", true, "boss", true));
        } else {
            // Damage by the client reaches the host.
            if (hp0 <= 1) checks.Add(new Check("damage", true, $"hp {hp0}: the kill step covers it", true));
            else {
                var hit = await Hx.Call(backend, Client, "entities/damage", new JsonObject { ["ssmpId"] = id, ["amount"] = 1 }, 15000);
                if (!Hx.Ok(hit)) checks.Add(new Check("damage", false, "client hit failed: " + Hx.Err(hit)));
                else {
                    var after = Hx.Num(Hx.R(hit)?["hpAfter"]) ?? hp0 - 1;
                    if (after >= hp0) checks.Add(new Check("damage", true, $"hit did not lower hp ({hp0}->{after}): invulnerable/armoured", true));
                    else {
                        double? hostHp = null, clientHp = null;
                        for (var n = 0; n < 12; n++) {
                            hostHp = Hx.Num(Find(await Ents(Host, name), id, path)?["hp"]);
                            clientHp = Hx.Num(Find(await Ents(Client, name), id, path)?["hp"]);
                            if (hostHp != null && Math.Abs(hostHp.Value - after) < 0.01 && clientHp != null && Math.Abs(clientHp.Value - after) < 0.01) break;
                            await Task.Delay(400, FlowContext.Ct);
                        }

                        checks.Add(new Check("damage", hostHp != null && Math.Abs(hostHp.Value - after) < 0.01, $"client hit {hp0}->{after}; host hp {hostHp}, client hp {clientHp}"));
                    }
                }
            }

            // Kill by the client: dead on both.
            var kill = await Hx.Call(backend, Client, "entities/damage", new JsonObject { ["ssmpId"] = id, ["amount"] = 100000, ["ignoreInvulnerable"] = true }, 15000);
            if (!Hx.Ok(kill)) checks.Add(new Check("kill", false, "client kill hit failed: " + Hx.Err(kill)));
            else {
                bool hd = false, cd = false;
                for (var n = 0; n < 20 && !(hd && cd); n++) {
                    hd = IsDead(Find(await Ents(Host, name), id, path));
                    cd = IsDead(Find(await Ents(Client, name), id, path));
                    if (!(hd && cd)) await Task.Delay(400, FlowContext.Ct);
                }

                checks.Add(new Check("kill", hd && cd, $"dead on host {hd}, on client {cd} (killed by {Client})"));
                // No repeated death / revival.
                await Task.Delay(3000, FlowContext.Ct);
                var repeats = 0;
                foreach (var i in new[] { Host, Client }) {
                    var ev = await backend.Events(i, seq, 1000, "ssmp-test");
                    repeats += (ev["events"] as JsonArray ?? []).OfType<JsonObject>().Count(e => (string?) e["name"] == "entity_repeated_death");
                }

                var revived = !IsDead(Find(await Ents(Host, name), id, path)) || !IsDead(Find(await Ents(Client, name), id, path));
                checks.Add(new Check("no-repeat-death", repeats == 0 && !revived, $"{repeats} entity_repeated_death event(s){(revived ? ", entity alive again" : "")}"));
            }
        }

        if (parity != null) {
            var pr = await parity.Stop(Host, Client);
            info["spawnParity"] = pr;
            checks.Add(new Check("spawn-parity", (bool?) pr["ok"] == true, SpawnParity.Summary(pr)));
        }

        var errs = await Hx.NewErrors(backend, Host, seq, 4);
        errs.AddRange(await Hx.NewErrors(backend, Client, seq, 4));
        if (errs.Count > 0) info["logErrors"] = new JsonArray(errs.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        await Restore(snap, c.scene);
        return (checks, info);
    }

    private async Task<string?> ControlState(string instance, long? id) {
        if (id == null) return null;
        var r = await Hx.Call(backend, instance, "fsm/list", new JsonObject { ["ssmpId"] = id, ["fsm"] = "Control" }, 10000);
        if (!Hx.Ok(r)) return null;
        return (Hx.R(r)?["fsms"] as JsonArray ?? []).OfType<JsonObject>().Select(f => (string?) f["activeState"]).FirstOrDefault(s => s != null);
    }

    /// <summary>Puts SceneData changes the game made (the enemy's persistent kill flag) back so the type can be checked again.</summary>
    private async Task Restore(string snap, string scene) {
        if (!Hx.BoolVar(vars, "restore", true)) return;
        foreach (var i in new[] { Host, Client }) await Hx.Call(backend, i, "scenedata/restore", new JsonObject { ["snapshot"] = snap, ["scene"] = scene }, 20000);
    }
}
