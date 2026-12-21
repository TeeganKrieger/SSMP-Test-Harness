using System.Diagnostics;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using Check = HarnessCli.Flows.EntityTypeCheck.Check;

namespace HarnessCli.Flows;

/// <summary>
/// entity-scene-check: several entity types checked in ONE scene load per pair. Load + god + scene host + settle once; then register / sample
/// (hp, drift, anim, fsm) concurrently for every type; then damage and kill one type at a time (bosses last, they are read-only here).
/// Per-type results have the same checks and the same report file as <see cref="EntityTypeCheck"/>; a type that cannot be checked here
/// (not present on arrival, killed by another kill, scene changed under it) is re-checked on its own in another census scene.
/// </summary>
internal sealed class EntitySceneCheck(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, TextWriter output) {
    private string Host = "", Client = "";
    // Role of the REAL object on each instance (see EntityTypeCheck.Find): "host" = original on the scene host, "client" = SSMP's clone elsewhere.
    private string HRole = "host", CRole = "client";
    private string V(string n, string d = "") => Hx.Var(vars, n, d);

    private sealed class T(string type, string rowId) {
        public string Type = type, RowId = rowId, Name = "", Path = "";
        public long? Id;
        public bool Boss, Done, Retry, Revived, Killed;
        public string? RetryReason;
        public string Scene = "";
        public string Entity = "";
        public List<Check> Checks = new();
        public JsonObject Info = new();
        public int Samples, HpDiff, FsmTotal, FsmClientEnabled, FsmStateSame, FsmStateTotal, DriftSamples;
        public double MaxDrift, PrevDrift;
        public string? HpDetail;
        public readonly AnimTrack Anim = new();
        public readonly ZTrack Z = new();
        public bool Stale;
        public JsonObject? NotActive;
        public JsonObject? Parity;

        public KillJudge.Outcome? Outcome;
        public Check? KillCheck;
    }

    public async Task<int> Run() {
        Host = V("hostInstance", "pc-a");
        Client = V("clientInstance", "pc-a-2");
        var scene = V("scene");
        var gate = V("gate", "left1");
        var types = Hx.ListVar(vars, "types");
        if (scene.Length == 0 || types.Count == 0) throw new CliError("entity-scene-check needs --var scene=<scene> --var types=A,B,C");
        var rowIds = Hx.ListVar(vars, "rowIds");
        var res = FlowContext.Result;
        var connected = await Hx.Connected(backend);
        foreach (var i in new[] { Host, Client }) if (!connected.Contains(i)) throw new CliError($"instance {i} not connected (connected: {string.Join(", ", connected)})");

        var census = CensusLocator.Resolve(V("census"));
        var censusScene = File.Exists(census) ? (JsonNode.Parse(File.ReadAllText(census))?["scenes"]?[scene] as JsonObject) : null;
        var censusEnts = (censusScene?["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var states = types.Select((t, i) => new T(t, i < rowIds.Count ? rowIds[i] : "ent-" + t)).ToList();
        foreach (var t in states) {
            var best = censusEnts.Where(e => EntityTypeCheck.Matches(e, t.Type) && (bool?) e["isDead"] != true && (bool?) e["active"] != false).OrderByDescending(e => (bool?) e["registered"] == true).ThenBy(e => TargetPicker.Score(e, t.Type, null)).FirstOrDefault();
            t.Path = (string?) best?["path"] ?? "";
            t.Name = (string?) best?["name"] ?? "";
            t.Scene = scene;
        }

        var sw = Stopwatch.StartNew();
        var batchInfo = new JsonObject { ["scene"] = scene };
        lock (EntityTypeCheck.Busy) EntityTypeCheck.Busy.Add(scene);
        try {
            await RunBatch(states, scene, gate, batchInfo);
        } finally {
            lock (EntityTypeCheck.Busy) EntityTypeCheck.Busy.Remove(scene);
        }

        foreach (var t in states.Where(x => x.Retry)) {
            output.WriteLine($"  {t.Type}: {t.RetryReason}; checking it on its own in another scene");
            // A stale-state type is re-checked first in the same scene (its own load + one scenedata restore/reload recovery); the others skip this scene.
            var sv = new Dictionary<string, string>(vars, StringComparer.Ordinal) { ["type"] = t.Type, ["skipScene"] = t.Stale ? "" : scene, ["preferScene"] = t.Stale ? scene : "", ["scene"] = "", ["entityPath"] = "", ["entityName"] = "" };
            var (checks, info, sc, entity, noScene) = await new EntityTypeCheck(backend, sv, output).CheckType(t.Type);
            t.Retry = false;
            if (noScene) {
                t.Checks = [t.NotActive != null ? EntityStep.NotActiveCheck("present", t.NotActive, t.Type) : t.Stale ? EntityStep.StaleCheck(t.RetryReason ?? "") : new Check("present", false, $"{t.RetryReason}; no other census scene has this type")];
                if (t.NotActive != null) t.Info["notActiveOnHost"] = t.NotActive.DeepClone();
                t.Info = new JsonObject();
            } else {
                t.Checks = checks;
                t.Info = info ?? new JsonObject();
                t.Scene = sc;
                t.Entity = entity;
            }
        }

        var passN = 0;
        var ntN = 0;
        foreach (var t in states) {
            var failed = t.Checks.Where(c => !c.Pass && !c.Skipped).ToList();
            var ok = failed.Count == 0 && t.Checks.Count > 0;
            var fps = t.Info["fps"] ?? batchInfo["fps"];
            var evidence = $"{t.Type} @ {t.Scene}: {EntityTypeCheck.LineOf(t.Checks)}{(fps != null ? $" fps {fps["host"]}/{fps["client"]}" : "")}";
            if (t.Info["fps"] == null && fps != null) t.Info["fps"] = fps.DeepClone();
            var path = EntityTypeCheck.WriteReport(Host, Client, t.Type, t.Scene, t.Checks, t.Info, ok);
            var nt = EntityStep.OnlyNotTestable(failed);
            if (nt) ntN++;
            var u = new UnitOutcome { Id = "entity:" + t.Type, RowId = t.RowId, Name = t.Type, Pass = ok, Verdict = nt ? "not-testable" : null, DurationMs = sw.ElapsedMilliseconds / states.Count, Evidence = evidence, Checks = EntityTypeCheck.ChecksJson(t.Checks), Scene = t.Scene, ReportPath = path, Details = EntityTypeCheck.DetailsOf(t.Info.Count > 0 ? t.Info : batchInfo) };
            foreach (var f in failed) { u.Issues.Add($"{t.Type}: {f.Name}: {f.Detail}"); if (!nt) res.Issues.Add($"{t.Type}: {f.Name}: {f.Detail}"); }
            res.Units.Add(u);
            if (ok) passN++;
            output.WriteLine($"{(ok ? "PASS" : nt ? "NOT TESTABLE IN THIS WORLD STATE" : EntityTypeCheck.FailLabel(failed))} {evidence}");
            foreach (var f in failed) output.WriteLine($"  - {f.Name}: {f.Detail}");
        }

        res.Metrics["fps"] = batchInfo["fps"]?.DeepClone();
        res.Metrics["scene"] = scene;
        res.Evidence = $"{states.Count} type(s) @ {scene}: {passN} pass, {states.Count - passN - ntN} fail, {ntN} not testable in this world state ({sw.Elapsed.TotalSeconds:0} s)";
        return passN + ntN == states.Count ? 0 : 1;
    }

    private async Task<List<JsonObject>> ListAll(string instance) {
        var r = await Hx.Call(backend, instance, "entities", new JsonObject { ["details"] = true, ["includeInactive"] = true, ["includeDead"] = true }, 20000);
        if (!Hx.Ok(r)) return [];
        var list = (Hx.R(r)?["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        list.AddRange((Hx.R(r)?["destroyed"] as JsonArray ?? []).OfType<JsonObject>());
        return list;
    }

    private async Task<(string? state, bool? enabled)?> ControlState(string instance, long? id, string? role = null) {
        if (id == null) return null;
        var r = await Hx.Call(backend, instance, "fsm/list", new JsonObject { ["ssmpId"] = id, ["fsm"] = "Control", ["role"] = role }, 10000);
        if (!Hx.Ok(r)) return null;
        var f = (Hx.R(r)?["fsms"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(x => (string?) x["activeState"] != null);
        // "Running" = enabled AND active in the hierarchy: the original of a non-scene-host is inactive by design but its FSM component stays enabled.
        return f == null ? null : ((string?) f["activeState"], (bool?) f["enabled"] == true && (bool?) f["active"] != false);
    }

    private void RetryAll(List<T> ts, string why) {
        foreach (var t in ts) { t.Retry = true; t.RetryReason = why; t.Checks.Clear(); }
    }

    private async Task RunBatch(List<T> ts, string scene, string gate, JsonObject batchInfo) {
        var seq = await backend.LatestEventSeq();
        var loadMs = Hx.IntVar(vars, "loadTimeoutMs", 60000);
        var both = new[] { Host, Client };
        var preferred = Hx.PreferredSceneHost(vars, Host, Client);
        var loads = await Hx.LoadOrdered(backend, preferred, preferred == Host ? Client : Host, scene, gate, loadMs, Hx.BoolVar(vars, "serialLoad", true));
        batchInfo["preferredSceneHost"] = preferred;
        foreach (var (i, l) in loads) if (!Hx.Ok(l)) { RetryAll(ts, $"{i} load of {scene} failed: {Hx.Err(l)}"); return; }
        var waits = await Task.WhenAll(both.Select(async i => (i, why: await Hx.WaitInScene(backend, i, scene, 30000))));
        foreach (var (i, why) in waits) if (why != null) { RetryAll(ts, $"{i}: {why}"); return; }

        if (Hx.BoolVar(vars, "god", true)) await Task.WhenAll(both.Select(i => Hx.Call(backend, i, "hero/godmode", new JsonObject { ["on"] = true }, 10000)));
        // Exactly one scene host, SSMP connected on both.
        string? sceneHost = null;
        var connectedBoth = true;
        for (var n = 0; n < 30 && sceneHost == null; n++) {
            var sts = await Task.WhenAll(both.Select(async i => (i, st: await Hx.Call(backend, i, "ssmp/status", null, 10000))));
            var hosts = new List<string>();
            connectedBoth = true;
            foreach (var (i, st) in sts) {
                if ((bool?) Hx.R(st)?["connected"] != true) connectedBoth = false;
                if ((bool?) Hx.R(st)?["isSceneHost"] == true) hosts.Add(i);
            }

            if (hosts.Count == 1 && connectedBoth) sceneHost = hosts[0];
            else await Task.Delay(500, FlowContext.Ct);
        }

        batchInfo["sceneHost"] = sceneHost;
        foreach (var t in ts) {
            t.Info["scene"] = scene;
            t.Info["sceneHost"] = sceneHost;
            t.Info["preferredSceneHost"] = preferred;
            t.Checks.Add(new Check("session", sceneHost != null, sceneHost != null ? $"scene host {sceneHost}{(sceneHost != preferred ? $" (preferred {preferred}: SSMP chose the other)" : "")}" : connectedBoth ? "no unique scene host within 15 s" : "SSMP not connected on both instances"));
            if (sceneHost == null) t.Done = true;
        }

        if (sceneHost == null) return;
        await Task.Delay(Hx.IntVar(vars, "settleMs", 2000), FlowContext.Ct);

        var snap = $"esc-{DateTime.UtcNow:HHmmss}";
        await Task.WhenAll(both.Select(i => Hx.Call(backend, i, "scenedata/get", new JsonObject { ["diff"] = "snapshot", ["snapshot"] = snap }, 20000)));
        // Activation-needed types (var `activate`: recipe-style steps from `gen-plan entity-matrix`): make the inactive/pooled objects live on the scene host first.
        var activation = V("activate").Length > 0;
        if (activation) {
            var doc = new JsonObject { ["description"] = "entity activation (generated by gen-plan)", ["steps"] = JsonNode.Parse(V("activate")) };
            var failed = await Recipes.Run(backend, sceneHost, new Recipes.Recipe("activate", "(plan)", doc), null, null, l => output.WriteLine("  " + l), FlowContext.Ct);
            if (failed != null) output.WriteLine($"  activation step failed: {failed}");
            batchInfo["activation"] = failed ?? "ran";
            await Task.Delay(Hx.IntVar(vars, "activateWaitMs", 2500), FlowContext.Ct);
        }

        var lists = await Task.WhenAll(both.Select(ListAll));
        HRole = EntityTypeCheck.RoleOf(Host, sceneHost); CRole = EntityTypeCheck.RoleOf(Client, sceneHost);
        // Targets come from the scene host's list (its original objects); the other instance's list holds the clones.
        var hostEnts = sceneHost == Host ? lists[0] : lists[1];
        var clientEnts = sceneHost == Host ? lists[1] : lists[0];
        foreach (var t in ts) {
            var target = TargetPicker.Pick(hostEnts, t.Type, t.Path.Length > 0 ? t.Path : null, null, "host");
            if (target == null && EntityTypeCheck.IsUnregisteredName(t.Type) && !hostEnts.Any(e => EntityTypeCheck.Matches(e, t.Type) && e["ssmpId"] != null)) {
                t.Info["notRegistered"] = true;
                t.Checks.Add(new Check("registered", true, $"not-registered: {t.Type} has no entity-registry entry and no object of that name is live here (SSMP does not sync it)", Skipped: true));
                t.Done = true; continue;
            }

            var inactive = target == null ? EntityStep.InactiveOnHost(hostEnts, t.Type, t.Path.Length > 0 ? t.Path : null) : null;
            if (target == null && activation) {
                t.Checks.Add(inactive != null ? EntityStep.NotActiveCheck("activation", inactive, t.Type) : new Check("activation", false, "the activation steps did not make an object of this type active on the scene host (census path evidence was not enough: see the plan's activation steps)"));
                t.Info["activation"] = inactive != null ? "not-active-on-host" : "no-effect";
                if (inactive != null) t.Info["notActiveOnHost"] = inactive;
                t.Done = true; continue;
            }

            if (target == null) { t.NotActive = inactive; t.Retry = true; t.RetryReason = "entity not present/alive in the scene on arrival (already killed?)"; t.Checks.Clear(); continue; }
            t.Name = (string?) target["name"] ?? "";
            t.Path = (string?) target["path"] ?? "";
            t.Id = Hx.Long(target["ssmpId"]);
            t.Entity = $"{t.Name} id={t.Id?.ToString() ?? "-"} {(string?) target["ssmpType"]}";
            t.Info["entity"] = t.Entity;
            t.Boss = (bool?) target["isBossGuess"] == true && !Hx.BoolVar(vars, "allowBoss", false);
            var cTarget = EntityTypeCheck.Find(clientEnts, t.Id, t.Path, sceneHost == Host ? CRole : HRole);
            var regHost = t.Id != null;
            var regClient = cTarget != null && Hx.Long(cTarget["ssmpId"]) != null;
            if (!regHost && NotSynced.Reason(t.Type) is { } nsr) { t.Checks.Add(new Check("registered", true, "not synced by design: " + nsr, Skipped: true)); t.Info["clientHas"] = cTarget != null; t.Done = true; continue; }
            if (!regHost && EntityTypeCheck.IsUnregisteredName(t.Type)) {
                t.Info["notRegistered"] = true;
                t.Checks.Add(new Check("registered", true, $"not-registered: {t.Name} has no ssmpId (type {t.Type} is not in the entity registry)", Skipped: true));
                t.Done = true; continue;
            }

            t.Checks.Add(new Check("registered", regHost && regClient && Hx.Long(cTarget!["ssmpId"]) == t.Id,
                regHost ? (cTarget == null ? "host has ssmpId but the client has no such entity" : $"host id {t.Id}, client id {cTarget["ssmpId"]}") : "no ssmpId on the host: entity type is not registered with SSMP"));
            if (!regHost || cTarget == null) { t.Info["clientHas"] = cTarget != null; t.Done = true; }
        }

        var live = ts.Where(t => !t.Done && !t.Retry).ToList();
        if (live.Count > 0) {
            await Observe(live, sceneHost, batchInfo);
            await KillPhase(live, scene, seq);
        }

        var errs = await Hx.NewErrors(backend, Host, seq, 4);
        errs.AddRange(await Hx.NewErrors(backend, Client, seq, 4));
        if (errs.Count > 0) foreach (var t in ts) t.Info["logErrors"] = new JsonArray(errs.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        if (Hx.BoolVar(vars, "restore", true)) await Task.WhenAll(both.Select(i => Hx.Call(backend, i, "scenedata/restore", new JsonObject { ["snapshot"] = snap, ["scene"] = scene }, 20000)));
    }

    /// <summary>hp / drift / anim / FSM of every live type, sampled together: two entity lists per sample, FSM states every fsmEvery-th sample.</summary>
    private async Task Observe(List<T> live, string sceneHost, JsonObject batchInfo) {
        var observeMs = Hx.IntVar(vars, "observeMs", 4000);
        var sampleMs = Math.Max(250, Hx.IntVar(vars, "sampleMs", 500));
        var fsmEvery = Math.Max(1, Hx.IntVar(vars, "fsmEvery", 2));
        var animWindow = Math.Max(3, (int) Math.Ceiling(Hx.IntVar(vars, "animWindowMs", 3000) / (double) sampleMs));
        var tol = double.TryParse(V("driftTolerance", "1.5"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tl) ? tl : 1.5;
        var nonSceneHost = sceneHost == Host ? Client : Host;
        var gate = new SemaphoreSlim(6);
        double? fpsH = null, fpsC = null;
        var sw = Stopwatch.StartNew();
        for (var n = 0; sw.ElapsedMilliseconds < observeMs || n < 2; n++) {
            var tick = sw.ElapsedMilliseconds;
            var lists = await Task.WhenAll(new[] { Host, Client }.Select(ListAll));
            var paired = new List<(T t, JsonObject h, JsonObject c)>();
            foreach (var t in live) {
                var h = EntityTypeCheck.Find(lists[0], t.Id, t.Path, HRole);
                var cl = EntityTypeCheck.Find(lists[1], t.Id, t.Path, CRole);
                if (h == null || cl == null) continue;
                paired.Add((t, h, cl));
                t.Samples++;
                var hh = Hx.Num(h["hp"]);
                var ch = Hx.Num(cl["hp"]);
                if (hh != null && ch != null && Math.Abs(hh.Value - ch.Value) > 0.01) { t.HpDiff++; t.HpDetail = $"host hp {hh} vs client hp {ch}"; }
                var d = EntityTypeCheck.Dist(h, cl);
                t.MaxDrift = Math.Max(t.MaxDrift, d);
                if (d > tol && t.PrevDrift > tol) t.DriftSamples++;
                t.PrevDrift = d;
                t.Anim.Add(h, cl, animWindow);
                t.Z.Add(h, cl);
            }

            if (n % fsmEvery == 0) {
                await Task.WhenAll(paired.Select(async p => {
                    await gate.WaitAsync(FlowContext.Ct);
                    try {
                        var fh = ControlState(Host, p.t.Id, HRole);
                        var fc = ControlState(Client, p.t.Id, CRole);
                        var (a, b) = (await fh, await fc);
                        if (a == null || b == null) return;
                        lock (p.t) {
                            p.t.FsmTotal++;
                            if ((nonSceneHost == Host ? a.Value.enabled : b.Value.enabled) == true) p.t.FsmClientEnabled++;
                            p.t.FsmStateTotal++; if (a.Value.state == b.Value.state) p.t.FsmStateSame++;
                        }
                    } finally { gate.Release(); }
                }));
            }

            if (fpsH == null && sw.ElapsedMilliseconds > observeMs / 2) {
                var f = await Task.WhenAll(new[] { Host, Client }.Select(i => Hx.Call(backend, i, "perf", null, 10000)));
                fpsH = Hx.Num(Hx.R(f[0])?["fpsAvg"]);
                fpsC = Hx.Num(Hx.R(f[1])?["fpsAvg"]);
            }

            var left = sampleMs - (sw.ElapsedMilliseconds - tick);
            if (left > 0 && sw.ElapsedMilliseconds < observeMs) await Task.Delay((int) left, FlowContext.Ct);
        }

        // Anim compare failed: one retry with a doubled observe window (all failing types sampled together) before it counts.
        var animFail = live.Where(t => t.Anim.Total > 0 && !t.Anim.Pass).ToList();
        var retries = animFail.ToDictionary(t => t, _ => new AnimTrack());
        if (animFail.Count > 0) {
            var rsw = Stopwatch.StartNew();
            while (rsw.ElapsedMilliseconds < observeMs * 2) {
                var tick = rsw.ElapsedMilliseconds;
                var rl = await Task.WhenAll(new[] { Host, Client }.Select(ListAll));
                foreach (var t in animFail) {
                    var h = EntityTypeCheck.Find(rl[0], t.Id, t.Path, HRole);
                    var cl = EntityTypeCheck.Find(rl[1], t.Id, t.Path, CRole);
                    if (h != null && cl != null) retries[t].Add(h, cl, animWindow);
                }

                var wait = sampleMs - (rsw.ElapsedMilliseconds - tick);
                if (wait > 0) await Task.Delay((int) wait, FlowContext.Ct);
            }
        }

        var fps = new JsonObject { ["host"] = fpsH != null ? Math.Round(fpsH.Value) : null, ["client"] = fpsC != null ? Math.Round(fpsC.Value) : null };
        batchInfo["fps"] = fps;
        foreach (var t in live) {
            t.Info["fps"] = fps.DeepClone();
            t.Info["samples"] = t.Samples; t.Info["maxDrift"] = Math.Round(t.MaxDrift, 2);
            t.Checks.Add(new Check("samples", t.Samples >= 2, $"{t.Samples} paired sample(s) in {observeMs} ms"));
            t.Checks.Add(new Check("hp", t.HpDiff == 0, t.HpDetail ?? $"equal in {t.Samples} samples"));
            t.Checks.Add(new Check("drift", t.DriftSamples == 0, $"max {Hx.F(t.MaxDrift)} units, {t.DriftSamples} sample(s) over {Hx.F(tol)} twice in a row"));
            t.Checks.Add(t.Z.Result(t.Info));
            if (retries.TryGetValue(t, out var rt)) {
                t.Info["animSamples"] = new JsonObject { ["first"] = t.Anim.Samples, ["retry"] = rt.Samples };
                t.Checks.Add(new Check("anim", rt.Pass, $"first window {t.Anim.Same}/{t.Anim.Total} same clip; retry with doubled window ({observeMs * 2} ms) {rt.Same}/{rt.Total} (within {animWindow} samples)"));
            } else {
                t.Info["animSamples"] = new JsonObject { ["first"] = t.Anim.Samples };
                t.Checks.Add(t.Anim.Total == 0 ? new Check("anim", true, "no animator on the entity", true) : new Check("anim", true, $"same clip (within {animWindow} samples) in {t.Anim.Same}/{t.Anim.Total} samples"));
            }
            // fsm: only the scene host runs an entity's FSMs; the other player's clone must NOT run its Control FSM (state equality is information only). See EntityTypeCheck.
            t.Checks.Add(t.FsmTotal == 0 ? new Check("fsm", true, "no Control FSM", true)
                : new Check("fsm", t.FsmClientEnabled * 2 <= t.FsmTotal, $"non-scene-host ({nonSceneHost}) Control FSM enabled in {t.FsmClientEnabled}/{t.FsmTotal} samples (expected disabled); info: states equal in {t.FsmStateSame}/{t.FsmStateTotal} (not expected to match)"));
        }
    }

    /// <summary>One type at a time: client hits by 1, then kills; spawn parity window around it. Bosses last (and read-only), types that may change the scene last.</summary>
    private async Task KillPhase(List<T> live, string scene, long seq) {
        var postKillMs = Hx.IntVar(vars, "postKillMs", 1500);
        var sceneChanged = false;
        foreach (var t in live.OrderBy(x => x.Boss).ThenBy(x => x.Type, StringComparer.Ordinal)) {
            if (sceneChanged) { t.Retry = true; t.RetryReason = "the scene changed during an earlier kill"; t.Checks.Clear(); continue; }
            if (t.Boss) {
                t.Checks.Add(new Check("damage", true, "boss: use boss-matrix (allowBoss=true to hit it here)", true));
                t.Checks.Add(new Check("kill", true, "boss", true));
                t.Checks.Add(new Check("spawn-parity", true, "boss: read-only here", true));
                continue;
            }

            var now = EntityTypeCheck.Find(await ListAll(Host), t.Id, t.Path, HRole);
            if (EntityTypeCheck.IsDead(now)) { t.Retry = true; t.RetryReason = "the entity died before its turn (killed by another check?)"; t.Checks.Clear(); continue; }
            SpawnParity? parity = Hx.BoolVar(vars, "spawnParity", true) ? new SpawnParity(backend, [Host, Client], censusPath: V("census").Length > 0 ? V("census") : null) : null;
            if (parity != null) await parity.Start();
            var hp0 = Hx.Num(now?["hp"]) ?? 0;
            // Precondition: host original and client clone both active and alive; otherwise the hit would land on a stale object.
            var staleWhy = EntityStep.Stale(now, EntityTypeCheck.Find(await ListAll(Client), t.Id, t.Path, CRole));
            if (staleWhy != null) {
                if (parity != null) await parity.Stop(Host, Client);
                t.Retry = true; t.Stale = true; t.RetryReason = "precondition: stale state: " + staleWhy; t.Checks.Clear();
                continue;
            }

            var corpseX = Hx.Num(now?["position"]?["x"]) ?? 0; var corpseY = Hx.Num(now?["position"]?["y"]) ?? 0;
            var corpsesBeforeH = await Corpses.Snapshot(backend, Host);
            var corpsesBeforeC = await Corpses.Snapshot(backend, Client);
            var dmg = await EntityStep.Damage(backend, Client, t.Id, hp0, async () => {
                var l = await Task.WhenAll(new[] { Host, Client }.Select(ListAll));
                return (Hx.Num(EntityTypeCheck.Find(l[0], t.Id, t.Path, HRole)?["hp"]), Hx.Num(EntityTypeCheck.Find(l[1], t.Id, t.Path, CRole)?["hp"]));
            }, 300, FlowContext.Ct);
            t.Checks.Add(dmg.Check);

            // A lethal damage hit already was the kill: judge it without a second hit on the dead clone.
            var kill = dmg.Lethal ? new JsonObject { ["result"] = new JsonObject { ["hpBefore"] = dmg.HpBefore, ["hpAfter"] = dmg.HpAfter } } : await Hx.Call(backend, Client, "entities/damage", new JsonObject { ["ssmpId"] = t.Id, ["amount"] = 100000, ["ignoreInvulnerable"] = true }, 15000);
            if (!dmg.Lethal && !Hx.Ok(kill)) t.Checks.Add(new Check("kill", false, "client kill hit failed: " + Hx.Err(kill)));
            else {
                var killWait = Hx.IntVar(vars, "killWaitMs", 20000);
                var hpAfterKill = Hx.Num(Hx.R(kill)?["hpAfter"]);
                t.Outcome = await KillJudge.Await(async () => {
                    var l = await Task.WhenAll(new[] { Host, Client }.Select(ListAll));
                    return (EntityTypeCheck.Find(l[0], t.Id, t.Path, HRole), EntityTypeCheck.Find(l[1], t.Id, t.Path, CRole));
                }, Hx.Num(Hx.R(kill)?["hpBefore"]) ?? hp0, hpAfterKill, killWait, 300, FlowContext.Ct);
                t.Killed = true;
                t.KillCheck = KillJudge.KillCheck(t.Outcome, Client);
                t.Checks.Add(t.KillCheck);
            }

            // Spawns right after the kill (death effects, summons) belong to this type's window.
            if (t.Killed) {
                await Task.Delay(postKillMs, FlowContext.Ct);
                // Corpses per kill on both players (a result only where the host itself leaves one); a corpse can appear a little after the death, so look again once when the host has none yet.
                var cH = Corpses.NewNear(corpsesBeforeH, await Corpses.Snapshot(backend, Host), corpseX, corpseY);
                if (cH.Count == 0) { await Task.Delay(2500, FlowContext.Ct); cH = Corpses.NewNear(corpsesBeforeH, await Corpses.Snapshot(backend, Host), corpseX, corpseY); }
                var cC = Corpses.NewNear(corpsesBeforeC, await Corpses.Snapshot(backend, Client), corpseX, corpseY);
                var (cPass, cDetail, cInfo) = Corpses.Judge(cH.Count, cC.Count, Host, Client);
                t.Checks.Add(new Check("corpses", cPass, cDetail + (cH.Count + cC.Count > 0 ? $" [host: {string.Join(", ", cH.Select(o => o.Path))}; client: {string.Join(", ", cC.Select(o => o.Path))}]" : ""), cInfo));
            }
            if (parity != null) t.Parity = await parity.Stop(Host, Client);
            // Did anything leave the scene (a kill can trigger a transition)? Then the remaining types are re-checked on their own.
            foreach (var i in new[] { Host, Client }) {
                var g = Hx.R(await Hx.Call(backend, i, "status", null, 10000))?["game"];
                if ((string?) g?["scene"] != scene || (bool?) g?["isInSceneTransition"] == true) sceneChanged = true;
            }
        }

        // No repeated death / revival: one wait for everyone killed.
        var killed = live.Where(t => t.Killed && !t.Retry).ToList();
        if (killed.Count > 0) {
            await Task.Delay(Hx.IntVar(vars, "repeatWaitMs", 2000), FlowContext.Ct);
            var events = new List<JsonObject>();
            foreach (var i in new[] { Host, Client }) {
                var ev = await backend.Events(i, seq, 1000, "ssmp-test");
                events.AddRange((ev["events"] as JsonArray ?? []).OfType<JsonObject>().Where(e => (string?) e["name"] == "entity_repeated_death"));
            }

            string? Obj(JsonObject e) => (string?) e["object"] ?? (string?) e["data"]?["object"] ?? (string?) e["fields"]?["object"];
            var unattributed = events.Count(e => Obj(e) == null || !killed.Any(t => Obj(e) == t.Name));
            var l = await Task.WhenAll(new[] { Host, Client }.Select(ListAll));
            foreach (var t in killed) {
                var repeats = events.Count(e => Obj(e) == t.Name) + unattributed;
                t.Checks.Add(KillJudge.RepeatCheck(t.Outcome!, t.KillCheck!, repeats, EntityTypeCheck.Find(l[0], t.Id, t.Path, HRole), EntityTypeCheck.Find(l[1], t.Id, t.Path, CRole)));
            }
        }

        foreach (var t in live.Where(x => x.Parity != null && !x.Retry)) {
            t.Info["spawnParity"] = t.Parity!.DeepClone();
            t.Checks.Add(new Check("spawn-parity", (bool?) t.Parity["ok"] == true, SpawnParity.Summary(t.Parity)));
        }
    }
}
