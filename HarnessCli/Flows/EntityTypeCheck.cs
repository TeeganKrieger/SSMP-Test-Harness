using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// entity-type-check: one entity type, two instances (host + client) in a census scene where it appears. Verifies over a
/// few seconds that it is registered on both, hp matches, positions/animation/FSM state agree, damage from the client
/// reaches the host, a kill by the client kills it on both and nothing dies twice.
/// </summary>
internal sealed class EntityTypeCheck(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    internal sealed record Check(string Name, bool Pass, string Detail, bool Skipped = false, string? Status = null);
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

        var (checks, last, scene, entity, noScene) = await CheckType(type);
        if (noScene) {
            res.Evidence = $"{type}: no census scene contains this type";
            res.Issues.Add(res.Evidence);
            output.WriteLine($"FAIL {type}: {res.Evidence}");
            res.Units.Add(new UnitOutcome { Id = "entity:" + type, Name = type, Pass = false, Evidence = res.Evidence });
            return 1;
        }

        var failed = checks.Where(c => !c.Pass && !c.Skipped).ToList();
        var line = LineOf(checks);
        var fps = last?["fps"];
        res.Evidence = $"{type} @ {scene}: {line}{(fps != null ? $" fps {fps["host"]}/{fps["client"]}" : "")}";
        if (!EntityStep.OnlyNotTestable(failed)) foreach (var f in failed) res.Issues.Add($"{type}: {f.Name}: {f.Detail}");
        else res.Evidence = "NOT TESTABLE IN THIS WORLD STATE (not a pass): " + res.Evidence;
        if (last != null) {
            res.Metrics["fps"] = fps?.DeepClone();
            res.Metrics["scene"] = scene;
            res.Metrics["entity"] = entity;
        }

        var ok = failed.Count == 0 && checks.Count > 0;
        var notTestable = EntityStep.OnlyNotTestable(failed);
        var path = WriteReport(Host, Client, type, scene, checks, last, ok);
        res.ReportPath = path;
        res.Units.Add(new UnitOutcome { Id = "entity:" + type, Name = type, Pass = ok, Verdict = notTestable ? "not-testable" : null, Evidence = res.Evidence, Checks = ChecksJson(checks), Scene = scene, ReportPath = path, Details = DetailsOf(last) });
        output.WriteLine($"{(ok ? "PASS" : notTestable ? "NOT TESTABLE IN THIS WORLD STATE" : FailLabel(failed))} {res.Evidence}");
        foreach (var f in failed) output.WriteLine($"  - {f.Name}: {f.Detail}");
        return ok || notTestable ? 0 : 1;
    }

    internal static JsonObject DetailsOf(JsonObject? info) => new() { ["sceneHost"] = info?["sceneHost"]?.DeepClone(), ["preferredSceneHost"] = info?["preferredSceneHost"]?.DeepClone() };
    internal static string LineOf(List<Check> checks) => string.Join(" ", checks.Select(c => $"{c.Name}={(c.Skipped ? "skip" : c.Pass ? "ok" : c.Status ?? "FAIL")}"));
    internal static JsonArray ChecksJson(List<Check> checks) => new(checks.Select(c => (JsonNode) new JsonObject { ["name"] = c.Name, ["pass"] = c.Pass, ["skipped"] = c.Skipped, ["detail"] = c.Detail, ["status"] = c.Status }).ToArray());

    /// <summary>"NOT-ACTIVE-ON-HOST" / "PRECONDITION-STALE-STATE" when the first failing check carries a triage status, else "FAIL".</summary>
    internal static string FailLabel(IEnumerable<Check> failed) => failed.Select(c => c.Status).FirstOrDefault(x => x != null)?.ToUpperInvariant() ?? "FAIL";

    /// <summary>Writes &lt;report dir&gt;/entity-checks/&lt;type&gt;-&lt;ts&gt;.json (same shape for single and scene-batched checks).</summary>
    internal static string WriteReport(string host, string client, string type, string scene, List<Check> checks, JsonObject? info, bool pass) {
        var report = new JsonObject {
            ["kind"] = "entity-type-check", ["type"] = type, ["scene"] = scene, ["host"] = host, ["client"] = client, ["at"] = DateTime.UtcNow.ToString("o"),
            ["pass"] = pass, ["checks"] = ChecksJson(checks), ["info"] = info?.DeepClone()
        };
        var dir = Path.Combine(Program.ReportDir(), "entity-checks");
        var path = Path.Combine(dir, $"{System.Text.RegularExpressions.Regex.Replace(type, @"[^A-Za-z0-9_.-]", "_")}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json");
        Hx.WriteAtomic(path, report.ToJsonString(Json.Pretty));
        return path;
    }

    /// <summary>Checks one type in its best census scene (falling back to the others); no session/report side effects.</summary>
    internal async Task<(List<Check> checks, JsonObject? info, string scene, string entity, bool noScene)> CheckType(string type) {
        Host = V("hostInstance", "pc-a");
        Client = V("clientInstance", "pc-a-2");
        var candidates = PickCandidates(type);
        if (candidates.Count == 0) return ([], null, "", "", true);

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

        return (checks, last, scene, entity, false);
    }

    internal static readonly HashSet<string> Busy = new(StringComparer.Ordinal);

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

    internal sealed record Cand(string scene, string gate, string path, string name, int sceneEntities);

    private List<Cand> PickCandidates(string type) {
        if (V("scene").Length > 0) return [new Cand(V("scene"), V("gate", "left1"), V("entityPath"), V("entityName"), 0)];
        var file = CensusLocator.Resolve(V("census"));
        if (!File.Exists(file)) throw new CliError($"census file {file} not found (run `harness flow census` or pass --var scene=<scene>)");
        var doc = JsonNode.Parse(File.ReadAllText(file))!;
        var res = new List<(Cand c, int score)>();
        var slow = Hx.BoolVar(vars, "includeSlow", false) ? new Dictionary<string, string>() : SlowScenes.Load();
        foreach (var (sname, node) in doc["scenes"] as JsonObject ?? new JsonObject()) {
            if (node is not JsonObject r || (string?) r["status"] != "ok" || slow.ContainsKey(sname) || sname == V("skipScene")) continue;
            var ents = (r["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var match = ents.Where(e => Matches(e, type) && (bool?) e["isDead"] != true && (bool?) e["active"] != false).ToList();
            if (match.Count == 0) continue;
            var best = match.OrderByDescending(e => (bool?) e["registered"] == true).ThenBy(e => TargetPicker.Score(e, type, null)).First();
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

    /// <summary>"?Clam Air" (census name of an unregistered type) / "ClamAir" / "Clam Air (2) (Clone)" -> "clamair".</summary>
    internal static string NormType(string? s) {
        var n = BaseName(s).TrimStart('?');
        n = System.Text.RegularExpressions.Regex.Replace(n, @"\s*\(\d+\)\s*$", "");
        return new string(n.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    /// <summary>True for census types of objects that have no entity-registry entry ("?" + object base name).</summary>
    internal static bool IsUnregisteredName(string type) => type.StartsWith('?');

    /// <summary>No live (any state) object of that name on the scene host: the type is simply not present, which for an unregistered type is not a SSMP fault.</summary>
    private static bool NotRegisteredNoObject(List<JsonObject> ents, string type) => !ents.Any(e => Matches(e, type) && (string?) e["ssmpId"] != null);

    internal static bool Matches(JsonObject e, string type) {
        if (string.Equals((string?) e["type"], type, StringComparison.OrdinalIgnoreCase) || string.Equals((string?) e["ssmpType"], type, StringComparison.OrdinalIgnoreCase) ||
            string.Equals((string?) e["baseName"], type, StringComparison.OrdinalIgnoreCase) || string.Equals((string?) e["name"], type, StringComparison.OrdinalIgnoreCase)) return true;
        // Unregistered types are census names with a "?" prefix; the live object is "Clam Air", "Clam Air (1)" or "Clam Air(Clone)", and once SSMP registers
        // the type its ssmpType is "ClamAir". Compare normalised, but only when the requested type is such a name (a plain type must not match by prefix).
        if (!IsUnregisteredName(type)) return false;
        var t = NormType(type);
        return t.Length > 0 && (NormType((string?) e["name"]) == t || NormType((string?) e["baseName"]) == t || NormType((string?) e["ssmpType"]) == t);
    }

    private async Task<List<JsonObject>> Ents(string instance, string? name, bool dead = true) {
        var args = new JsonObject { ["details"] = true, ["includeInactive"] = true, ["includeDead"] = dead };
        if (!string.IsNullOrEmpty(name)) args["name"] = name;
        var r = await Hx.Call(backend, instance, "entities", args, 20000);
        if (!Hx.Ok(r)) return [];
        var list = (Hx.R(r)?["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        list.AddRange((Hx.R(r)?["destroyed"] as JsonArray ?? []).OfType<JsonObject>());
        return list;
    }

    // The entities list holds BOTH SSMP objects of an entity (ssmpRole "host" = the original, "client" = SSMP's clone; see SSMP Entity.cs).
    // On the scene host the original is the real, live one and the clone is hidden; on every other player the clone is shown and the original is
    // inactive. Compare the REAL object of each instance: role "host" on the scene host, "client" on the others. Never "whichever is active":
    // after a kill the original is deactivated and the hidden clone (still alive, full hp) would be picked and read as "alive on the host".
    internal static string RoleOf(string instance, string? sceneHost) => string.Equals(instance, sceneHost, StringComparison.Ordinal) ? "host" : "client";

    internal static JsonObject? Find(List<JsonObject> list, long? id, string path, string? role = null) {
        if (id != null) {
            var byId = list.Where(e => Hx.Long(e["ssmpId"]) == id).ToList();
            // Roles are enforced only when the plugin reports them (ssmpRole): without any, every object counts.
            if (role != null && byId.Any(e => e["ssmpRole"] != null)) {
                // Only objects of the expected role; none left (the original was destroyed and is no longer listed) = gone.
                var roled = byId.Where(e => (string?) e["ssmpRole"] == role).ToList();
                if (roled.Count == 0 && byId.Count > 0) return null;
                if (roled.Count > 0) byId = roled;
            }

            // The entity root first (health managers on sub-parts share the id), then a live object, a destroyed record last.
            var pick = byId.OrderByDescending(e => (bool?) e["ssmpRoot"] != false).ThenByDescending(e => (bool?) e["destroyed"] != true).ThenBy(e => EntityPick.Key(e)).ThenByDescending(e => (bool?) e["active"] == true).FirstOrDefault();
            if (pick != null) return pick;
        }

        return list.FirstOrDefault(e => (string?) e["path"] == path && (bool?) e["destroyed"] != true);
    }

    /// <summary>Name filter that matches both objects of an entity: the original and SSMP's "(Clone)".</summary>
    internal static string BaseName(string? n) {
        return SSMPTestHarness.Shared.EntityLive.StripClone(n);
    }

    internal static bool IsDead(JsonObject? e) => e == null || (bool?) e["isDead"] == true || (bool?) e["active"] == false || (bool?) e["destroyed"] == true;

    internal static double Dist(JsonObject a, JsonObject b) {
        double? ax = Hx.Num(a["position"]?["x"]), ay = Hx.Num(a["position"]?["y"]), bx = Hx.Num(b["position"]?["x"]), by = Hx.Num(b["position"]?["y"]);
        return ax == null || ay == null || bx == null || by == null ? 0 : Math.Sqrt((ax.Value - bx.Value) * (ax.Value - bx.Value) + (ay.Value - by.Value) * (ay.Value - by.Value));
    }

    private async Task<(List<Check>, JsonObject)> RunOnce(string type, Cand c, bool recovered = false) {
        var checks = new List<Check>();
        var info = new JsonObject { ["scene"] = c.scene };
        var seq = await backend.LatestEventSeq();
        var loadMs = Hx.IntVar(vars, "loadTimeoutMs", 60000);
        // Deterministic scene host: the preferred instance (sceneHostInstance, default the host instance) loads first and is in the scene before the
        // other one loads, so it is the SSMP scene host. Loading both at once made it a coin toss that flipped the results between runs.
        var preferred = Hx.PreferredSceneHost(vars, Host, Client);
        var second = preferred == Host ? Client : Host;
        var loads = await Hx.LoadOrdered(backend, preferred, second, c.scene, c.gate, loadMs, Hx.BoolVar(vars, "serialLoad", true));
        info["preferredSceneHost"] = preferred;
        foreach (var (i, l) in loads) {
            if (!Hx.Ok(l)) { checks.Add(new Check("load", false, $"{i}: {Hx.Err(l)}")); info["retry"] = true; info["reason"] = $"{i} load failed"; return (checks, info); }
        }

        var waits = await Task.WhenAll(new[] { Host, Client }.Select(async i => (i, why: await Hx.WaitInScene(backend, i, c.scene, 30000))));
        foreach (var (i, why) in waits) {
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
        checks.Add(new Check("session", sceneHost != null, sceneHost != null ? $"scene host {sceneHost}{(sceneHost != preferred ? $" (preferred {preferred}: SSMP chose the other)" : "")}" : connectedBoth ? "no unique scene host within 15 s" : "SSMP not connected on both instances"));
        if (sceneHost == null) return (checks, info);
        await Task.Delay(Hx.IntVar(vars, "settleMs", 3000), FlowContext.Ct);

        // Target on the host: by path from the census, else the first live entity of the type.
        // The REAL object: the original (role host) on the scene host, whichever instance that is. Never a "(Clone)" of the other side.
        var hostEnts = await Ents(sceneHost, null);
        var target = TargetPicker.Pick(hostEnts, type, c.path.Length > 0 ? c.path : null, V("entityName"), "host");
        if (target == null && IsUnregisteredName(type) && NotRegisteredNoObject(hostEnts, type)) {
            // Not registered with SSMP and no live object of that name in the room: classified, not a failure (no retry either).
            info["notRegistered"] = true;
            checks.Add(new Check("registered", true, $"not-registered: {type} has no entity-registry entry and no object of that name is live here (SSMP does not sync it)", Skipped: true));
            return (checks, info);
        }

        if (target == null) {
            info["retry"] = true;
            // Present but inactive on the scene host at arrival: a save-state issue, reported as its own status (never force-activated).
            var inactive = EntityStep.InactiveOnHost(hostEnts, type, c.path.Length > 0 ? c.path : null);
            if (inactive != null) {
                info["reason"] = "entity inactive on the scene host at arrival";
                info["notActiveOnHost"] = inactive;
                checks.Add(EntityStep.NotActiveCheck("present", inactive, type));
                return (checks, info);
            }

            info["reason"] = "entity not present/alive in the scene on arrival (already killed?)";
            checks.Add(new Check("present", false, (string) info["reason"]!));
            return (checks, info);
        }

        var name = (string?) target["name"];
        var bn = BaseName(name);
        var hRole = RoleOf(Host, sceneHost);
        var cRole = RoleOf(Client, sceneHost);
        var path = (string?) target["path"] ?? "";
        var id = Hx.Long(target["ssmpId"]);
        info["entity"] = $"{name} id={id?.ToString() ?? "-"} {(string?) target["ssmpType"]}";
        var isBoss = (bool?) target["isBossGuess"] == true && !Hx.BoolVar(vars, "allowBoss", false);
        string snap = $"etc-{DateTime.UtcNow:HHmmss}";
        foreach (var i in new[] { Host, Client }) await Hx.Call(backend, i, "scenedata/get", new JsonObject { ["diff"] = "snapshot", ["snapshot"] = snap }, 20000);

        var clientEnts = await Ents(Client, bn);
        var cTarget = Find(clientEnts, id, path, cRole);
        var regHost = id != null;
        var regClient = cTarget != null && Hx.Long(cTarget["ssmpId"]) != null;
        if (!regHost && NotSynced.Reason(V("type")) is { } nsr) {
            checks.Add(new Check("registered", true, "not synced by design: " + nsr, Skipped: true));
            info["notSynced"] = nsr;
            await Restore(snap, c.scene);
            return (checks, info);
        }

        if (!regHost && IsUnregisteredName(type)) {
            // Census type "?Name" = the object has no entity-registry entry: not-registered, classified as a skip like not-synced-types.json (SSMP has nothing to sync).
            checks.Add(new Check("registered", true, $"not-registered: {name} has no ssmpId (type {type} is not in the entity registry)", Skipped: true));
            info["notRegistered"] = true;
            await Restore(snap, c.scene);
            return (checks, info);
        }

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
        int samples = 0, hpDiff = 0, fsmTotal = 0, fsmClientEnabled = 0, fsmStateSame = 0, fsmStateTotal = 0, driftSamples = 0;
        var nonSceneHost = sceneHost == Host ? Client : Host;
        var animTrack = new AnimTrack();
        // Tolerance: the other side may be a few samples behind/ahead (UDP latency, a clip that just ended): animWindowMs (3 s) worth of samples, at least 3.
        var animWindow = Math.Max(3, (int) Math.Ceiling(Hx.IntVar(vars, "animWindowMs", 3000) / (double) sampleMs));
        double maxDrift = 0;
        double prevDrift = 0;
        var zTrack = new ZTrack();
        double? fpsH = null, fpsC = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? hpDetail = null;
        while (sw.ElapsedMilliseconds < observeMs) {
            var h = Find(await Ents(Host, bn), id, path, hRole);
            var cl = Find(await Ents(Client, bn), id, path, cRole);
            if (h == null || cl == null) { await Task.Delay(sampleMs, FlowContext.Ct); continue; }
            samples++;
            var hh = Hx.Num(h["hp"]);
            var ch = Hx.Num(cl["hp"]);
            if (hh != null && ch != null && Math.Abs(hh.Value - ch.Value) > 0.01) { hpDiff++; hpDetail = $"host hp {hh} vs client hp {ch}"; }
            var d = Dist(h, cl);
            maxDrift = Math.Max(maxDrift, d);
            if (d > tol && prevDrift > tol) driftSamples++;
            prevDrift = d;
            // anim: SSMP forwards clip changes of the animator it syncs (root animator, else the first activeSelf child; plugin field animSync), so the live
            // objects must show the same clip; a sample matches when the clip equals one the other side showed within the last animWindow samples.
            animTrack.Add(h, cl, animWindow);
            zTrack.Add(h, cl);

            // fsm: see the comment at the fsm check below. Sample the Control FSM of the live object on each instance.
            var fh = await ControlState(Host, id, hRole);
            var fc = await ControlState(Client, id, cRole);
            if (fh != null && fc != null) {
                fsmTotal++;
                var (stH, enH) = fh.Value; var (stC, enC) = fc.Value;
                if ((nonSceneHost == Host ? enH : enC) == true) fsmClientEnabled++;
                fsmStateTotal++; if (stH == stC) fsmStateSame++;
            }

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
        checks.Add(zTrack.Result(info));

        // anim: SSMP guarantees clip changes of the scene host's entity are played on the other players' clone, so the live clips must agree
        // (within a sample window, see above). Fails only when they (almost) never agree.
        if (animTrack.Total > 0 && !animTrack.Pass) {
            // One retry with a doubled observe window before failing (a clip change that landed between two samples).
            var retry = new AnimTrack();
            var rsw = System.Diagnostics.Stopwatch.StartNew();
            while (rsw.ElapsedMilliseconds < observeMs * 2) {
                var rh = Find(await Ents(Host, bn), id, path, hRole);
                var rc = Find(await Ents(Client, bn), id, path, cRole);
                if (rh != null && rc != null) retry.Add(rh, rc, animWindow);
                await Task.Delay(sampleMs, FlowContext.Ct);
            }

            info["animSamples"] = new JsonObject { ["first"] = animTrack.Samples, ["retry"] = retry.Samples };
            checks.Add(new Check("anim", retry.Pass, $"first window {animTrack.Same}/{animTrack.Total} same clip; retry with doubled window ({observeMs * 2} ms) {retry.Same}/{retry.Total} (within {animWindow} samples)"));
        } else {
            info["animSamples"] = new JsonObject { ["first"] = animTrack.Samples };
            checks.Add(animTrack.Total == 0 ? new Check("anim", true, "no animator on the entity", true) : new Check("anim", true, $"same clip (within {animWindow} samples) in {animTrack.Same}/{animTrack.Total} samples"));
        }

        // fsm: comparing the active Control state of host and client is INVALID by design. In SSMP (like HKMP) only the scene host runs an entity's
        // PlayMaker FSMs; every other player shows a clone whose FSMs are disabled (Entity.ProcessClientFsm sets fsm.enabled = false) and which
        // is driven by synced action data, animation and position packets, so its FSM's active state is just the initial/stale one (0/9 matches
        // in session 14 for ~130 types). What SSMP does guarantee, and what is checked here: the non-scene-host's Control FSM is NOT running
        // (a running FSM on a clone would double-simulate the enemy). The state comparison is reported as information only.
        checks.Add(fsmTotal == 0 ? new Check("fsm", true, "no Control FSM", true)
            : new Check("fsm", fsmClientEnabled * 2 <= fsmTotal, $"non-scene-host ({nonSceneHost}) Control FSM enabled in {fsmClientEnabled}/{fsmTotal} samples (expected disabled); info: states equal in {fsmStateSame}/{fsmStateTotal} (not expected to match)"));

        var hostNow = Find(await Ents(Host, bn), id, path, hRole);
        var hp0 = Hx.Num(hostNow?["hp"]) ?? 0;
        if (!isBoss) {
            // Precondition: both live objects active and alive, else a hit lands on a stale object and shows up as a bogus damage/kill FAIL.
            var stale = EntityStep.Stale(hostNow, Find(await Ents(Client, bn), id, path, cRole));
            if (stale != null) {
                if (parity != null) await parity.Stop(Host, Client);
                if (!recovered) {
                    // One recovery: put the scene data back on both and reload the scene (re-registers the entity), then run the whole check again.
                    output.WriteLine($"  {type}: precondition stale ({stale}); restoring scene data and reloading {c.scene}");
                    await Restore(snap, c.scene);
                    return await RunOnce(type, c, true);
                }

                checks.Add(EntityStep.StaleCheck(stale + "; still stale after scenedata restore + scene reload"));
                info["staleState"] = stale;
                await Restore(snap, c.scene);
                return (checks, info);
            }
        }

        if (isBoss) {
            checks.Add(new Check("damage", true, "boss: use boss-matrix (allowBoss=true to hit it here)", true));
            checks.Add(new Check("kill", true, "boss", true));
        } else {
            // Damage by the client reaches the host.
            var dmg = await EntityStep.Damage(backend, Client, id, hp0, async () => (Hx.Num(Find(await Ents(Host, bn), id, path, hRole)?["hp"]), Hx.Num(Find(await Ents(Client, bn), id, path, cRole)?["hp"])), 400, FlowContext.Ct);
            checks.Add(dmg.Check);

            // Corpse baseline on both players (the kill's corpses are the new ones near the entity).
            var corpsePos = (Hx.Num(hostNow?["position"]?["x"]) ?? 0, Hx.Num(hostNow?["position"]?["y"]) ?? 0);
            var corpsesBeforeH = await Corpses.Snapshot(backend, Host);
            var corpsesBeforeC = await Corpses.Snapshot(backend, Client);
            // Kill by the client: dead on both. A lethal damage hit already was the kill (no second hit on the dead clone).
            var kill = dmg.Lethal ? new JsonObject { ["result"] = new JsonObject { ["hpBefore"] = dmg.HpBefore, ["hpAfter"] = dmg.HpAfter } } : await Hx.Call(backend, Client, "entities/damage", new JsonObject { ["ssmpId"] = id, ["amount"] = 100000, ["ignoreInvulnerable"] = true }, 15000);
            if (!dmg.Lethal && !Hx.Ok(kill)) checks.Add(new Check("kill", false, "client kill hit failed: " + Hx.Err(kill)));
            else {
                var killWait = Hx.IntVar(vars, "killWaitMs", 20000);
                var hpAfterKill = Hx.Num(Hx.R(kill)?["hpAfter"]);
                var outc = await KillJudge.Await(async () => (Find(await Ents(Host, bn), id, path, hRole), Find(await Ents(Client, bn), id, path, cRole)), Hx.Num(Hx.R(kill)?["hpBefore"]) ?? hp0, hpAfterKill, killWait, 400, FlowContext.Ct);
                var killCheck = KillJudge.KillCheck(outc, Client);
                checks.Add(killCheck);
                // Corpses per kill on both players: a result only where the host itself leaves one.
                await Task.Delay(1500, FlowContext.Ct);
                var cH = Corpses.NewNear(corpsesBeforeH, await Corpses.Snapshot(backend, Host), corpsePos.Item1, corpsePos.Item2);
                if (cH.Count == 0) { await Task.Delay(2500, FlowContext.Ct); cH = Corpses.NewNear(corpsesBeforeH, await Corpses.Snapshot(backend, Host), corpsePos.Item1, corpsePos.Item2); }
                var cC = Corpses.NewNear(corpsesBeforeC, await Corpses.Snapshot(backend, Client), corpsePos.Item1, corpsePos.Item2);
                var (cPass, cDetail, cInfo) = Corpses.Judge(cH.Count, cC.Count, Host, Client);
                checks.Add(new Check("corpses", cPass, cDetail + (cH.Count + cC.Count > 0 ? $" [host: {string.Join(", ", cH.Select(o => o.Path))}; client: {string.Join(", ", cC.Select(o => o.Path))}]" : ""), cInfo));
                info["corpses"] = new JsonObject { ["host"] = cH.Count, ["client"] = cC.Count };
                // No repeated death / revival.
                await Task.Delay(3000, FlowContext.Ct);
                var repeats = 0;
                foreach (var i in new[] { Host, Client }) {
                    var ev = await backend.Events(i, seq, 1000, "ssmp-test");
                    repeats += (ev["events"] as JsonArray ?? []).OfType<JsonObject>().Count(e => (string?) e["name"] == "entity_repeated_death");
                }

                checks.Add(KillJudge.RepeatCheck(outc, killCheck, repeats, Find(await Ents(Host, bn), id, path, hRole), Find(await Ents(Client, bn), id, path, cRole)));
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

    private async Task<(string? state, bool? enabled)?> ControlState(string instance, long? id, string? role = null) {
        if (id == null) return null;
        var r = await Hx.Call(backend, instance, "fsm/list", new JsonObject { ["ssmpId"] = id, ["fsm"] = "Control", ["role"] = role }, 10000);
        if (!Hx.Ok(r)) return null;
        var f = (Hx.R(r)?["fsms"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(x => (string?) x["activeState"] != null);
        // "Running" = enabled AND active in the hierarchy: the original of a non-scene-host is inactive by design but its FSM component stays enabled.
        return f == null ? null : ((string?) f["activeState"], (bool?) f["enabled"] == true && (bool?) f["active"] != false);
    }

    /// <summary>Puts SceneData changes the game made (the enemy's persistent kill flag) back so the type can be checked again.</summary>
    private async Task Restore(string snap, string scene) {
        if (!Hx.BoolVar(vars, "restore", true)) return;
        foreach (var i in new[] { Host, Client }) await Hx.Call(backend, i, "scenedata/restore", new JsonObject { ["snapshot"] = snap, ["scene"] = scene }, 20000);
    }
}
