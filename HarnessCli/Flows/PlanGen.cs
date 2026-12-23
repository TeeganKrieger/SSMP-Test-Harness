using System.Text.Json.Nodes;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>`harness gen-plan bringup|entity-matrix|boss-matrix|world-matrix`: writes session plans (see README "Comprehensive validation").</summary>
internal static class PlanGen {
    /// <summary>Builds a plan (also used by `session --tier`, which regenerates the plan from the stored generator arguments).</summary>
    internal static JsonObject Build(Args a) {
        var kind = a.Positional.FirstOrDefault() ?? throw new UsageException("gen-plan needs a kind: bringup | entity-matrix | boss-matrix | world-matrix");
        var plan = kind switch {
            "bringup" => Bringup(a),
            "entity-matrix" => EntityMatrix(a),
            "boss-matrix" => BossMatrix(a),
            "world-matrix" => WorldMatrix(a),
            _ => throw new UsageException($"unknown plan kind '{kind}'")
        };
        // Stored so `harness session PLAN --tier X` can regenerate the plan for another tier (without --out; the options are re-parsed).
        var argv = new JsonArray();
        for (var i = 0; i < a.Raw.Count; i++) {
            if (a.Raw[i] is "--out" or "--tier") { i++; continue; }
            if (a.Raw[i].StartsWith("--out=") || a.Raw[i].StartsWith("--tier=")) continue;
            argv.Add(a.Raw[i]);
        }

        plan["generator"] = new JsonObject { ["kind"] = kind, ["argv"] = argv };
        return plan;
    }

    public static int Command(Args a) {
        var kind = a.Positional.FirstOrDefault() ?? "";
        var plan = Build(a);
        var outPath = a.Option("out") ?? Path.Combine(Program.ReportDir(), "plans", $"{kind}.json");
        Hx.WriteAtomic(outPath, plan.ToJsonString(Json.Pretty));
        var steps = (plan["steps"] as JsonArray)?.Count ?? 0;
        Console.WriteLine($"{kind}: {steps} step(s) -> {outPath}" + (plan["unplanned"] is JsonArray { Count: > 0 } u ? $" ({u.Count} unplanned, see \"unplanned\" in the file)" : ""));
        // Warnings (e.g. a boss dropped because no pair host matches its preferSceneHost) must reach the console, not only the plan file.
        foreach (var w in (plan["warnings"] as JsonArray)?.Select(w => w?.ToString()).Where(w => !string.IsNullOrEmpty(w)) ?? []) Console.WriteLine("WARNING: " + w);
        Console.WriteLine($"run: harness session {outPath}   (resume after a crash: --resume)");
        return 0;
    }

    // --- shared ---------------------------------------------------------------------------------------------------
    /// <summary>--topology shared (default: ONE SSMP server hosted by the first instance / --server-host, every pair joins it) | per-pair (each pair hosts its own server).</summary>
    /// <summary>
    /// The bodies of a boss fight in the order they are killed: the boss (bossEntityName) then its partners, or defeatCriteria.defeatOrder when the kill order matters (forebrothers: the Slasher first, then the
    /// Thrower; the Thrower killed first is re-activated when the Slasher dies and never ends in a dead state). The first name is the defeat step's bossName, the rest are its partners; boss-start / hp sync keep bossEntityName.
    /// </summary>
    internal static List<string> DefeatBossNames(JsonNode b, string boss) {
        if (b["defeatCriteria"]?["defeatOrder"] is JsonArray order) {
            var l = order.Select(n => n?.ToString() ?? "").Where(n => n.Length > 0).ToList();
            if (l.Count > 0) return l;
        }

        var list = new List<string> { boss };
        list.AddRange((b["partners"] as JsonArray)?.Select(n => n?.ToString() ?? "").Where(n => n.Length > 0) ?? []);
        return list;
    }

    internal static string Topology(Args a) {
        var t = (a.Option("topology") ?? "shared").ToLowerInvariant();
        if (t is not ("shared" or "per-pair")) throw new UsageException($"--topology must be shared or per-pair, got '{t}'");
        return t;
    }

    /// <summary>
    /// Admin (server host) of a pair's /worlddata commands. shared: the instance that actually hosts the ONE server = --server-host, else the first instance of the plan when
    /// the plan brings the session up itself, else (--no-bringup: an existing session) the host of the default pairs (pc-a), never merely the first pair's host
    /// (`--pairs pc-a-3:pc-a-4` used to make pc-a-3, a plain client, the admin). per-pair: each pair's own host (the pool variable ${hostInstance}).
    /// </summary>
    internal static string AdminOf(Args a, List<string> all) {
        if (Topology(a) == "per-pair") return "${hostInstance}";
        if (a.Option("server-host") is { Length: > 0 } sh) return sh;
        return a.Flag("no-bringup") ? Pairs.Parse(DefaultPairs)[0].host : all[0];
    }

    /// <summary>
    /// Server port of a pair's own server (per-pair topology): --port-base (default 26960) + the pair index. The index is --pair-index, else derived from the host's
    /// default name (pc-a = 0, pc-a-3 = 1, pc-a-5 = 2, pc-a-7 = 3: a single-pair plan for pair B must not use pair A's port), else the position in the plan's pair list.
    /// </summary>
    internal static int PairPort(Args a, string host, int position) {
        var basePort = int.TryParse(a.Option("port-base"), out var pb) ? pb : 26960;
        return basePort + PairIndex(a, host, position);
    }

    /// <summary>Index of a pair: --pair-index, else derived from the host's default name (pc-a = 0, pc-a-3 = 1, pc-a-5 = 2, pc-a-7 = 3), else the position in the plan's pair list.</summary>
    internal static int PairIndex(Args a, string host, int position) {
        if (int.TryParse(a.Option("pair-index"), out var pi)) return pi;
        var m = System.Text.RegularExpressions.Regex.Match(host, @"^pc-a(?:-(\d+))?$");
        return m.Success ? (m.Groups[1].Success ? (int.Parse(m.Groups[1].Value) - 1) / 2 : 0) : position;
    }

    /// <summary>Default save slot of the k-th (0 = host, 1 = client) instance of a pair: pair A 1/2, pair B 3/4, pair C 5/6, pair D 7/8 (hidden test slots; multiplayer folder only; each pair its own files).</summary>
    internal static string PairSlot(int pairIndex, int k) => ((pairIndex * 2 + k) % SaveSnapshotPolicy.LastHiddenSlot + 1).ToString();

    /// <summary>
    /// Default save slot of an instance by its NAME: pc-a = 1, pc-a-2 = 2, ... pc-a-8 = 8 (pair A 1/2, pair B 3/4, pair C 5/6, pair D 7/8), whatever else is in the plan: a plan for pair B
    /// alone must never touch slots 1/2 (slot 1 is the personal 100% save copy). Other names: position + 1.
    /// </summary>
    internal static string DefaultSlot(string instance, int position) {
        var m = System.Text.RegularExpressions.Regex.Match(instance, @"^pc-a(?:-(\d+))?$");
        if (m.Success) {
            var n = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
            if (SaveSnapshotPolicy.IsSlotNumber(n)) return n.ToString();
        }

        return (position + 1).ToString();
    }

    /// <summary>Slot of all[i]: --slots / explicit override by position, else the name-based default.</summary>
    internal static string SlotOf(Args a, List<string> all, int i, string? slotsOverride = null) {
        var given = (slotsOverride ?? a.Option("slots") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return i < given.Count ? given[i] : DefaultSlot(all[i], i);
    }

    /// <summary>
    /// Port of the SSMP server the plan's instances use. per-pair: that pair's own port. shared (default): the one server is hosted by the first instance, so its pair's port
    /// (pair A 26960, pair B 26961: `--pairs pc-a-3:pc-a-4` is NOT pair A's server). --port overrides.
    /// </summary>
    internal static int ServerPort(Args a, List<string> all, string host) {
        if (int.TryParse(a.Option("port"), out var explicitPort)) return explicitPort;
        return PairPort(a, Topology(a) == "per-pair" ? host : all[0], 0);
    }

    private static JsonObject With(this JsonObject o, string key, string? value) { if (value != null) o[key] = value; return o; }

    private static JsonObject WithPort(this JsonObject o, string? port) { if (port != null) o["port"] = port; return o; }

    /// <summary>Both pairs by default (slots 1-4; pairs C and D are opt-in with --pairs; work is taken from one shared queue, so the faster pair does more).</summary>
    internal const string DefaultPairs = "pc-a:pc-a-2,pc-a-3:pc-a-4";

    private static (List<(string name, string host, string client)> pairs, List<string> all) PairsOf(Args a) {
        // --instances A,B,C,...: ALL instances joined to ONE server (first = host/slot 1, the others are clients; bring-up is always one server, see BringupSteps).
        // The consecutive pairs derived from it are only the work pools of pooled plans; world-matrix uses just the host and the client list.
        if (a.Option("instances") is { Length: > 0 } inst) {
            var list = inst.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
            if (list.Count < 2) throw new CliError("--instances needs at least two instances (host first)");
            var derived = new List<(string name, string host, string client)>();
            for (var i = 0; i + 1 < list.Count; i += 2) derived.Add((((char) ('A' + derived.Count)).ToString(), list[i], list[i + 1]));
            return (derived, list);
        }

        var pairs = Pairs.Parse(a.Option("pairs") ?? DefaultPairs);
        var all = pairs.SelectMany(p => new[] { p.host, p.client }).ToList();
        return (pairs, all);
    }

    private static JsonObject Skeleton(string name, Args a, List<(string name, string host, string client)> pairs, List<string> all, bool pooled, string? slotsOverride = null) {
        var plan = new JsonObject {
            ["name"] = name,
            ["description"] = $"Generated by `harness gen-plan {name}` on {DateTime.UtcNow:yyyy-MM-dd}. Resume with `harness session FILE --resume`.",
            ["vars"] = new JsonObject(), ["instances"] = new JsonArray(all.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()),
            ["defaults"] = new JsonObject { ["timeoutMs"] = int.Parse(a.Option("step-timeout") ?? "300000"), ["recover"] = true, ["checkpointEvery"] = int.Parse(a.Option("checkpoint-every") ?? "25"), ["abortOnSaveChange"] = true }
        };
        if (pooled) {
            plan["pools"] = new JsonObject {
                ["pairs"] = new JsonArray(pairs.Select(p => (JsonNode) new JsonObject {
                    ["name"] = p.name, ["vars"] = new JsonObject {
                        ["hostInstance"] = p.host, ["clientInstance"] = p.client,
                        ["hostSlot"] = SlotOf(a, all, all.IndexOf(p.host), slotsOverride), ["clientSlot"] = SlotOf(a, all, all.IndexOf(p.client), slotsOverride), ["port"] = ServerPort(a, all, p.host).ToString()
                    }, ["instances"] = new JsonArray(JsonValue.Create(p.host), JsonValue.Create(p.client))
                }).ToArray())
            };
        }

        return plan;
    }

    private static JsonObject FlowStep(string id, string name, string flow, JsonObject? vars, string? instance = null, int? timeoutMs = null, string? pool = null) {
        var s = new JsonObject { ["id"] = id, ["name"] = name, ["flow"] = flow };
        if (instance != null) s["instance"] = instance;
        if (pool != null) s["pool"] = pool;
        if (timeoutMs != null) s["timeoutMs"] = timeoutMs;
        if (vars != null) s["vars"] = vars;
        return s;
    }

    /// <summary>Host = first instance (slot 1, hosts the one SSMP server); every other instance joins it with the next slot.</summary>
    private static (List<JsonObject> steps, JsonObject rebring) BringupSteps(List<string> all, Args a, string? slotsOverride = null, int? port = null, bool withUsernames = true) {
        var slots = (slotsOverride ?? a.Option("slots") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        var names = (a.Option("usernames") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        string Slot(int i) => i < slots.Count ? slots[i] : DefaultSlot(all[i], i);
        // Not given (--usernames A,B,C): "" = each instance's own SSMP settings name (never invented names like Host/Client).
        string User(int i) => i < names.Count ? names[i] : "";
        var steps = new List<JsonObject>();
        var rebring = new JsonObject();
        // Unique SSMP usernames first: a copied settings file gives every instance the host's name and the connect times out silently.
        if (withUsernames) steps.Add(FlowStep("up-usernames", "unique SSMP usernames", "ensure-usernames",
            new JsonObject { ["instances"] = string.Join(",", all), ["names"] = string.Join(",", Enumerable.Range(0, all.Count).Select(User)) }, null, 60000));
        var hostVars = new JsonObject { ["slot"] = Slot(0), ["username"] = User(0), ["fullSync"] = "true" };
        if (port != null) hostVars["port"] = port.Value.ToString();
        var hostStep = FlowStep("up-" + all[0], $"host {all[0]} slot {Slot(0)}", "host", hostVars, all[0], 420000);
        steps.Add(hostStep);
        rebring[all[0]] = new JsonArray(hostStep.DeepClone());
        for (var i = 1; i < all.Count; i++) {
            var joinVars = new JsonObject { ["slot"] = Slot(i), ["username"] = User(i), ["address"] = a.Option("address") ?? "127.0.0.1" };
            if (port != null) joinVars["port"] = port.Value.ToString();
            var j = FlowStep("up-" + all[i], $"join {all[i]} slot {Slot(i)}", "join", joinVars, all[i], 420000);
            steps.Add(j);
            rebring[all[i]] = new JsonArray(j.DeepClone());
        }

        if (all.Count >= 2) steps.Add(FlowStep(port != null ? "up-check-" + all[0] : "up-check", "check-pair", "check-pair", new JsonObject { ["hostInstance"] = all[0], ["clientInstance"] = all[1], ["hostUsername"] = User(0), ["clientUsername"] = User(1) }, null, 60000));
        return (steps, rebring);
    }

    private static void Prelude(JsonObject plan, JsonArray steps, List<string> all, Args a, string? slots = null, TierCtx? tier = null, List<(string name, string host, string client)>? pairs = null) {
        // ensure: verify against the EXISTING baseline; only when there is none a baseline is taken (loud message). --reset-baseline re-takes it on purpose.
        steps.Add(new JsonObject { ["id"] = "integrity-baseline", ["name"] = a.Flag("reset-baseline") ? "save-integrity baseline (RESET on purpose)" : "save-integrity: verify against existing baseline (created only if none)", ["checkpoint"] = "save-integrity", ["mode"] = a.Flag("reset-baseline") ? "baseline" : "ensure", ["instance"] = all[0], ["ledgerUnit"] = "smoke:integrity" });
        if (a.Flag("no-bringup")) return;
        var (b, rb) = BringupSteps(all, a, slots, ServerPort(a, all, all[0]));
        if (pairs != null && Topology(a) == "per-pair") {
            // Every pair hosts its OWN server (own port; e.g. two Gale profiles with different SSMP versions): host = pair host, client joins it.
            var slotList = (slots ?? a.Option("slots") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            b = [];
            rb = new JsonObject();
            var first = true;
            for (var pi = 0; pi < pairs.Count; pi++) {
                var pr = pairs[pi];
                var sl = string.Join(",", Enumerable.Range(pi * 2, 2).Select(k => k < slotList.Count ? slotList[k] : PairSlot(PairIndex(a, pr.host, pi), k % 2)));
                var (pb, prb) = BringupSteps([pr.host, pr.client], a, sl, PairPort(a, pr.host, pi), first);
                if (first) {
                    // ensure-usernames covers all instances once
                    pb[0]["vars"]!["instances"] = string.Join(",", all);
                    pb[0]["vars"]!["names"] = string.Join(",", all.Select(_ => ""));
                    first = false;
                }

                b.AddRange(pb);
                foreach (var kv in prb) rb[kv.Key] = kv.Value?.DeepClone();
            }
        }

        foreach (var s in b) {
            // Reuse a session that is already up (host hosting / client connected in gameplay): no main-menu round trip, no re-join.
            if ((string?) s["flow"] is "host" or "join") s["skipIfUp"] = true;
            if ((string?) s["flow"] == "check-pair") s["ledgerUnit"] = "smoke:join";
            steps.Add(s);
        }

        plan["rebring"] = rb;
        if (tier != null && all.Count >= 2 && (bool?) tier.Cfg.Quick["teleport"] != false) {
            var smoke = new HashSet<string>(StringComparer.Ordinal) { "smoke:teleport" };
            var pick = TierSelector.Select(["smoke:teleport"], tier.Tier, tier.Ledger, tier.Areas, tier.Src, 0, tier.Rng, smoke);
            if (pick.Any(c => c.Run)) {
                var st = FlowStep("smoke-teleport", "teleport check (/tp into the host's scene)", "same-scene", new JsonObject {
                    ["hostInstance"] = all[0], ["clientInstance"] = all[1], ["scene"] = (string?) tier.Cfg.Quick["teleportScene"] ?? "Bone_04" }, null, 240000);
                st["ledgerUnit"] = "smoke:teleport";
                steps.Add(st);
            }
        }
    }

    private static JsonObject BringupPlan(Args a) {
        var (pairs, all) = PairsOf(a);
        var plan = Skeleton("bringup", a, pairs, all, false);
        var steps = new JsonArray();
        Prelude(plan, steps, all, a, null, null, Topology(a) == "per-pair" ? pairs : null);
        plan["topology"] = Topology(a);
        plan["steps"] = steps;
        return plan;
    }

    private static JsonObject Bringup(Args a) => BringupPlan(a);

    // --- entity matrix ---------------------------------------------------------------------------------------------
    /// <summary>
    /// Types are grouped by SCENE (greedy set cover over the census: the scene that holds the most still-unplanned active types first; ties: fewer
    /// other active enemies, faster load) and each group is ONE `entity-scene-check` step = one scene load per pair. The tier (quick / normal /
    /// full) decides which types are planned at all (see TierSelector); the cover runs over those only. Per-type report rows keep their ids
    /// (ent-NNN-Type, numbered over all candidate types so they do not change with the tier). --no-batch: one entity-type-check step per type.
    /// </summary>
    private static JsonObject EntityMatrix(Args a) {
        var census = CensusLocator.Resolve(a.Option("census"));
        if (!File.Exists(census)) throw new CliError($"census file {census} not found (run `harness flow census` first, or pass --census FILE)");
        var doc = JsonNode.Parse(File.ReadAllText(census))!;
        var (pairs, all) = PairsOf(a);
        var tier = TierCtx.Make(a);
        var plan = Skeleton("entity-matrix", a, pairs, all, true);
        var steps = new JsonArray();
        Prelude(plan, steps, all, a, null, tier, plan["name"]?.ToString() == "entity-matrix" ? pairs : null);
        var only = (a.Option("types") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unplanned = new JsonArray();
        // type -> best (scene, entity) by (registered first, fewest other active entities, fastest load).
        var best = new SortedDictionary<string, (string scene, string gate, JsonObject ent, int others, long ms, bool reg)>(StringComparer.Ordinal);
        var typesByScene = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var sceneCost = new Dictionary<string, (int active, long ms)>(StringComparer.Ordinal);
        var sceneGate = new Dictionary<string, string>(StringComparer.Ordinal);
        var slow = a.Flag("include-slow") ? new Dictionary<string, string>() : SlowScenes.Load();
        foreach (var (sname, node) in doc["scenes"] as JsonObject ?? new JsonObject()) {
            if (node is not JsonObject r || (string?) r["status"] != "ok" || slow.ContainsKey(sname)) continue; // known slow/hanging scenes: --include-slow
            var ents = (r["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var active = ents.Where(e => (bool?) e["active"] != false && (bool?) e["isDead"] != true).ToList();
            long ms = (long?) r["ms"] ?? long.MaxValue;
            sceneCost[sname] = (active.Count, ms);
            sceneGate[sname] = (string?) r["gate"] ?? "left1";
            foreach (var e in ents) {
                var type = (string?) e["type"] ?? "?";
                if (!active.Contains(e)) continue;
                if (!typesByScene.TryGetValue(sname, out var set)) typesByScene[sname] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(type);
                var cand = (sname, (string?) r["gate"] ?? "left1", e, active.Count - 1, ms, (bool?) e["registered"] == true);
                if (!best.TryGetValue(type, out var cur) || Better(cand, cur)) best[type] = cand;
            }
        }

        // Every census type lands in exactly one bucket with a reason (planned | boss-matrix | activation-needed | not-synced | unknown).
        var slowSet = slow.Keys.ToHashSet(StringComparer.Ordinal);
        var classes = TypeBuckets.Classify(doc, DataFiles.Load("bosses.json"), DataFiles.Load("not-synced-types.json"), new ClassifyOptions(a.Flag("only-registered"), a.Flag("skip-boss"), slowSet));
        var byType = classes.ToDictionary(c => c.Type, StringComparer.Ordinal);
        foreach (var c in classes.Where(c => c.BucketName != Bucket.Planned && !(c.BucketName == Bucket.ActivationNeeded && !a.Flag("no-activation")))) {
            if (only.Count > 0 && !only.Contains(c.Type)) continue;
            unplanned.Add(c.ToJson());
        }

        // candidate types after the explicit filters; ids numbered over this list (stable across tiers)
        var candidates = new List<string>();
        var rowId = new Dictionary<string, string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var (type, b) in best) {
            if (only.Count > 0 && !only.Contains(type)) continue;
            if (byType[type].BucketName != Bucket.Planned) continue;
            candidates.Add(type);
            rowId[type] = $"ent-{++n:000}-{System.Text.RegularExpressions.Regex.Replace(type, @"[^A-Za-z0-9]", "")}";
        }

        // activation-needed types: planned too, in scene batches with an activation step (entity-scene-check var `activate`)
        var actTypes = a.Flag("no-activation") ? new List<TypeClass>() : classes.Where(c => c.BucketName == Bucket.ActivationNeeded && (only.Count == 0 || only.Contains(c.Type))).ToList();
        foreach (var c in actTypes) rowId[c.Type] = $"ent-{++n:000}-{System.Text.RegularExpressions.Regex.Replace(c.Type, @"[^A-Za-z0-9]", "")}";

        var smoke = tier.Tier == Tier.Quick ? QuickEntities(tier, candidates, best.ToDictionary(kv => kv.Key, kv => (kv.Value.others, kv.Value.ms, kv.Value.reg), StringComparer.Ordinal)) : null;
        var actSet = actTypes.Select(c => c.Type).ToHashSet(StringComparer.Ordinal);
        var chosen = tier.Choose(candidates.Concat(actSet).Select(t => "entity:" + t), smoke?.Select(t => "entity:" + t).ToHashSet(StringComparer.Ordinal)).Select(u => u[7..]).OrderBy(t => t, StringComparer.Ordinal).ToList();
        var runTypes = chosen.Where(t => !actSet.Contains(t)).ToList();
        var runAct = actTypes.Where(c => chosen.Contains(c.Type)).ToList();
        var maxBatch = int.TryParse(a.Option("max-batch"), out var mb) ? mb : tier.Cfg.MaxTypesPerScene;
        var stepTimeout = int.Parse(a.Option("step-timeout") ?? "240000");
        var overhead = tier.Cfg.EntitySceneOverheadSeconds;
        double Secs(IEnumerable<string> ts) => ts.Sum(t => tier.Seconds("entity:" + t));
        var byScene = typesByScene.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>) kv.Value, StringComparer.Ordinal);
        var runBatchesSeconds = 0.0;
        var batches = new List<SceneBatch>();
        if (a.Flag("no-batch")) {
            foreach (var type in runTypes) {
                var b = best[type];
                steps.Add(FlowStep(rowId[type], $"{type} @ {b.scene}", "entity-type-check", new JsonObject {
                    ["type"] = type, ["census"] = Path.GetFullPath(census), ["preferScene"] = b.scene, ["gate"] = b.gate, ["hostInstance"] = "${hostInstance}", ["clientInstance"] = "${clientInstance}",
                    ["observeMs"] = a.Option("observe-ms") ?? "10000"
                }, null, stepTimeout, "pairs"));
                runBatchesSeconds += Secs([type]) + overhead;
            }
        } else {
            var (grouped, uncovered) = SceneCover.Group(byScene, sceneCost, runTypes, maxBatch);
            foreach (var t in uncovered) unplanned.Add(new JsonObject { ["type"] = t, ["bucket"] = Bucket.Unknown, ["reason"] = "planned but no census scene to batch it in" });
            // longest batches first: the shared queue then balances the pairs (work stealing) with small batches at the end
            batches = grouped.OrderByDescending(g => g.Types.Count).ThenBy(g => g.Scene, StringComparer.Ordinal).ToList();
            var k = 0;
            foreach (var g in batches) {
                var vars = new JsonObject {
                    ["scene"] = g.Scene, ["gate"] = sceneGate.GetValueOrDefault(g.Scene, "left1"), ["types"] = string.Join(",", g.Types), ["rowIds"] = string.Join(",", g.Types.Select(t => rowId[t])),
                    ["census"] = Path.GetFullPath(census), ["hostInstance"] = "${hostInstance}", ["clientInstance"] = "${clientInstance}"
                };
                foreach (var (opt, v) in new[] { ("observe-ms", "observeMs"), ("sample-ms", "sampleMs"), ("settle-ms", "settleMs"), ("fsm-every", "fsmEvery"), ("anim-window-ms", "animWindowMs"), ("post-kill-ms", "postKillMs"), ("repeat-wait-ms", "repeatWaitMs") }) {
                    var val = a.Option(opt) ?? tier.Cfg.Doc["samples"]?[v]?.ToString();
                    if (!string.IsNullOrEmpty(val)) vars[v] = val;
                }

                runBatchesSeconds += overhead + Secs(g.Types);
                var step = FlowStep($"entb-{++k:000}-{System.Text.RegularExpressions.Regex.Replace(g.Scene, @"[^A-Za-z0-9]", "")}", $"{g.Scene}: {g.Types.Count} type(s)", "entity-scene-check", vars, null,
                    Math.Max(stepTimeout, 120000 + g.Types.Count * 60000), "pairs");
                steps.Add(step);
            }
        }

        // Activation batches: one entity-scene-check per scene with the union of the types' activation steps (run on the scene host before sampling).
        var actBatches = 0;
        foreach (var grp in runAct.Where(c => c.Activation != null).GroupBy(c => (string) c.Activation!["scene"]!).OrderBy(g => g.Key, StringComparer.Ordinal)) {
            foreach (var chunk in grp.Chunk(Math.Max(1, maxBatch))) {
                var actSteps = new JsonArray();
                foreach (var c in chunk) foreach (var st in (JsonArray) c.Activation!["steps"]!) actSteps.Add(st!.DeepClone());
                var vars = new JsonObject {
                    ["scene"] = grp.Key, ["gate"] = (string?) chunk[0].Activation!["gate"] ?? "left1", ["types"] = string.Join(",", chunk.Select(c => c.Type)), ["rowIds"] = string.Join(",", chunk.Select(c => rowId[c.Type])),
                    ["census"] = Path.GetFullPath(census), ["hostInstance"] = "${hostInstance}", ["clientInstance"] = "${clientInstance}", ["activate"] = actSteps.ToJsonString()
                };
                foreach (var (opt, v) in new[] { ("observe-ms", "observeMs"), ("sample-ms", "sampleMs"), ("settle-ms", "settleMs"), ("fsm-every", "fsmEvery"), ("anim-window-ms", "animWindowMs"), ("post-kill-ms", "postKillMs"), ("repeat-wait-ms", "repeatWaitMs") }) {
                    var val = a.Option(opt) ?? tier.Cfg.Doc["samples"]?[v]?.ToString();
                    if (!string.IsNullOrEmpty(val)) vars[v] = val;
                }

                runBatchesSeconds += overhead + Secs(chunk.Select(c => c.Type));
                steps.Add(FlowStep($"enta-{++actBatches:000}-{System.Text.RegularExpressions.Regex.Replace(grp.Key, @"[^A-Za-z0-9]", "")}", $"{grp.Key}: {chunk.Length} activation type(s)", "entity-scene-check", vars, null,
                    Math.Max(stepTimeout, 120000 + chunk.Length * 60000), "pairs"));
            }
        }

        foreach (var c in runAct.Where(c => c.Activation == null)) unplanned.Add(c.ToJson());

        // Estimates: ledger timings per type where known, else tiers.json defaults; full = the same cover over every candidate type.
        var fullBatches = SceneCover.Group(byScene, sceneCost, candidates, maxBatch).Batches;
        var fullSeconds = fullBatches.Sum(g => overhead + Secs(g.Types));
        var bring = a.Flag("no-bringup") ? 0 : tier.Cfg.BringupSecondsPerInstance * all.Count;
        var estMin = (bring + runBatchesSeconds / pairs.Count) / 60.0;
        var fullMin = (bring + fullSeconds / pairs.Count) / 60.0;
        var skippedMin = tier.Choices.Where(c => !c.Run).Sum(c => tier.Seconds(c.Unit)) / pairs.Count / 60.0;
        plan["description"] = $"{plan["description"]} {tier.Describe("entity-matrix", estMin, fullMin)}; {batches.Count} scene batch(es), {pairs.Count} pair(s).";
        plan["estimate"] = new JsonObject { ["types"] = runTypes.Count, ["batches"] = batches.Count, ["pairs"] = pairs.Count, ["minutes"] = Math.Round(estMin), ["fullMinutes"] = Math.Round(fullMin) };
        plan["tier"] = tier.Meta(estMin, fullMin, skippedMin);
        plan["steps"] = steps;
        plan["unplanned"] = unplanned;
        plan["buckets"] = new JsonObject(Bucket.All.Select(b => new KeyValuePair<string, JsonNode?>(b, classes.Count(c => c.BucketName == b))));
        plan["buckets"]!["total"] = classes.Count;
        Console.WriteLine($"census types: {classes.Count} = " + string.Join(", ", Bucket.All.Select(b => $"{b} {classes.Count(c => c.BucketName == b)}")) + $"; {actBatches} activation batch(es)");
        Console.WriteLine(tier.Describe("entity-matrix", estMin, fullMin) + $"; {batches.Count} scene batch(es) on {pairs.Count} pair(s)");
        return plan;
    }

    /// <summary>Quick-tier entity smoke set: tiers.json quick.entities if given, else one type per major mechanism (fsm-name signature groups of the SSMP entity registry, largest first), cheapest scene first.</summary>
    internal static List<string> QuickEntities(TierCtx tier, List<string> candidates, IReadOnlyDictionary<string, (int others, long ms, bool reg)> cost) {
        var explicitList = tier.Cfg.QuickList("entities").Where(candidates.Contains).ToList();
        if (explicitList.Count > 0) return explicitList;
        var n = (int?) tier.Cfg.Quick["entityMechanisms"] ?? 6;
        var registered = candidates.Where(t => cost[t].reg).ToList();
        var reg = tier.Src?.FileAt("HEAD", "SSMP/Resource/entity-registry.json");
        var sig = new Dictionary<string, string>(StringComparer.Ordinal);
        try {
            foreach (var e in (reg != null ? JsonNode.Parse(reg) as JsonArray : null) ?? []) {
                if (e is not JsonObject o || (string?) o["type"] is not { } t) continue;
                var s = string.Join("+", (o["fsm_names"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").OrderBy(x => x, StringComparer.Ordinal)) + "/" + string.Join("+", (o["components"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").OrderBy(x => x, StringComparer.Ordinal));
                sig.TryAdd(t, s);
            }
        } catch (System.Text.Json.JsonException) {
            sig.Clear();
        }

        return PickMechanisms(registered, sig, cost, n);
    }

    /// <summary>One type per mechanism signature (largest group first, then name); the cheapest census scene wins inside a group. Without signatures: the cheapest types.</summary>
    internal static List<string> PickMechanisms(List<string> registered, IReadOnlyDictionary<string, string> signature, IReadOnlyDictionary<string, (int others, long ms, bool reg)> cost, int n) {
        int Order(string t) => cost[t].others;
        if (signature.Count == 0) return registered.OrderBy(Order).ThenBy(t => cost[t].ms).ThenBy(t => t, StringComparer.Ordinal).Take(n).ToList();
        return registered.GroupBy(t => signature.GetValueOrDefault(t, "?" + t)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(n)
            .Select(g => g.OrderBy(Order).ThenBy(t => cost[t].ms).ThenBy(t => t, StringComparer.Ordinal).First()).ToList();
    }

    private static bool Better((string scene, string gate, JsonObject ent, int others, long ms, bool reg) a, (string scene, string gate, JsonObject ent, int others, long ms, bool reg) b) {
        if (a.reg != b.reg) return a.reg;
        if (a.others != b.others) return a.others < b.others;
        if (a.ms != b.ms) return a.ms < b.ms;
        return string.CompareOrdinal(a.scene, b.scene) < 0;
    }

    // --- boss matrix -----------------------------------------------------------------------------------------------
    private static string? BossFile(Args a) {
        foreach (var p in new[] { a.Option("bosses"), Path.Combine(Overrides.Dir("data"), "bosses.json"), Path.Combine(AppContext.BaseDirectory, "data", "bosses.json"), Path.Combine(Program.FlowsDir(), "..", "data", "bosses.json"), "data/bosses.json" }) {
            if (p != null && File.Exists(p)) return Path.GetFullPath(p);
        }

        return null;
    }

    internal static HashSet<string> UnloadableScenes() {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try {
            foreach (var raw in File.ReadAllLines(CoverageSweep.ResolveSceneFile("unloadable-scenes.txt"))) {
                var line = raw.Split('#')[0].Trim();
                if (line.Length > 0) set.Add(line.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries)[0]);
            }
        } catch (CliError) {
            // no list shipped
        }

        return set;
    }

    /// <summary>
    /// Save slots of the boss matrix: 1-8 (5..8 hidden test slots) of the MULTIPLAYER save folder (slot 1 is a test copy of the owner's 100% save, used for tests
    /// from the start; flags are restored afterwards from a snapshot), never the default single-player folder (SaveGuard refuses it in the plugin).
    /// Default: 1,2,3,4 (two pairs: host 1 / client 2, host 3 / client 4).
    /// </summary>
    internal static (string csv, List<string> warnings) BossSlots(Args a, List<string> all) {
        var warnings = new List<string>();
        var instances = all.Count;
        var slots = new List<string>();
        for (var i = 0; i < instances; i++) slots.Add(SlotOf(a, all, i));
        foreach (var s in slots) {
            if (!int.TryParse(s, out var n) || !SaveSnapshotPolicy.IsSlotNumber(n)) throw new CliError($"boss-matrix: save slot '{s}' refused: only slots 1-8 of the multiplayer save folder may be used, never the default single-player saves");
        }

        for (var p = 0; p + 1 < instances; p += 2) {
            if (slots[p] == slots[p + 1]) throw new CliError($"boss-matrix: host and client of a pair must use different slots ({slots[p]})");
        }

        if (slots.Distinct().Count() < slots.Count) warnings.Add($"slots {string.Join(",", slots)}: {slots.Count} instances share only {slots.Distinct().Count()} distinct slot(s) (the multiplayer folder has 8 slots); the instances that share a slot load the same throw-away copy.");
        return (string.Join(",", slots), warnings);
    }

    private static bool AreaMatches(string? area, string filter) => area != null && filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(f => area.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>The boss-start, boss-hp-sync, boss-defeat-shared and boss-restore steps of one boss and killer, with their vars from data/bosses.json (also used by `harness fight-batch`).</summary>
    internal static (JsonObject start, JsonObject hp, JsonObject defeat, JsonObject restore) BossSteps(JsonObject b, string boss, string killer, string admin, string enc, List<string> warnings) {
        var id = (string) b["id"]!;
        var g = $"boss-{id}-{killer}";
        var scene = (string?) b["scene"];
        var additive = (string?) b["additiveScene"];
        var flag = (b["defeatedFlags"] as JsonArray)?.FirstOrDefault()?.ToString();
        var registered = (string?) b["registered"] == "registered";
        var dataScene = (string?) b["dataScene"] ?? additive ?? scene;
        var resetId = (b["battleSceneIds"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
        var world = (string?) b["worldVariant"] is "blackthread" ? "blackthread" : "normal";
        var waitMs = (int?) b["cutsceneWaitMs"] ?? 60000;
        var expectEvent = (bool?) b["sharedDefeatEvent"] == true;
        var start = new JsonObject {
            ["scene"] = scene, ["gate"] = (string?) b["gate"] ?? "left1", ["bossName"] = boss, ["bossId"] = id, ["world"] = world, ["god"] = "true", ["serverReset"] = (resetId.Length > 0 || !string.IsNullOrEmpty(flag) || enc.Length > 0) ? "true" : "false",
            ["resetId"] = resetId, ["dataScene"] = dataScene, ["defeatedFlag"] = flag ?? "", ["encounteredFlag"] = enc, ["otherInstance"] = "${clientInstance}", ["waitMs"] = "10000",
            ["controllableTimeoutMs"] = waitMs.ToString(),
            // One shared server: /worlddata needs the server host's admin rights; pair B's host is only a client of it.
            ["admin"] = admin
        };
        var questCsv = string.Join(",", (b["questEntries"] as JsonArray ?? []).Select(q => q?.ToString()).Where(q => !string.IsNullOrEmpty(q)));
        if (questCsv.Length > 0) start["quests"] = questCsv;
        if (b["enterX"] != null) start["enterX"] = b["enterX"]!.ToString();
        if (b["enterY"] != null) start["enterY"] = b["enterY"]!.ToString();
        if (b["enterWalk"] != null) start["enterWalk"] = b["enterWalk"]!.ToString();
        // Arena the heroes must be INSIDE before the fight is triggered (Groal: x 48..75.5; arenaX = where both are put, arenaY optional).
        foreach (var ak in new[] { "arenaX", "arenaY", "arenaMinX", "arenaMaxX", "arenaRef" }) if (b[ak] != null) start[ak] = b[ak]!.ToString();
        var s1 = FlowStep($"{g}-start", $"{id} start", "boss-start", start, "${hostInstance}", 240000 + waitMs, "pairs");
        var s2 = FlowStep($"{g}-hp", $"{id} hp sync", "boss-hp-sync", new JsonObject {
            ["hostInstance"] = "${hostInstance}", ["clientInstance"] = "${clientInstance}", ["bossName"] = boss, ["registered"] = registered ? "true" : "false"
        }, null, 90000, "pairs");
        var s3 = FlowStep($"{g}-defeat", $"{id} defeat by {killer}", "boss-defeat-shared", new JsonObject {
            ["hostInstance"] = "${hostInstance}", ["clientInstance"] = "${clientInstance}", ["scene"] = scene, ["bossName"] = DefeatBossNames(b, boss).First(), ["defeatedFlag"] = flag ?? "",
            ["killer"] = killer, ["expectEvent"] = expectEvent ? "true" : "false", ["deathOnOther"] = registered ? "true" : "false",
            // defeatCriteria.noDeathEvent (Voltvyrm: ends in 'Open Arena', isDead stays false): only the boss_death_follow event checks are skipped; the end-state checks stay.
            // defeatCriteria.deathEvents=false (forebrothers, phantom, grandmothersilk: no boss_death_follow is emitted for these bodies) skips them the same way.
            ["deathEvents"] = registered && (bool?) b["defeatCriteria"]?["noDeathEvent"] != true && (bool?) b["defeatCriteria"]?["deathEvents"] != false ? "true" : "false"
        }, null, 180000, "pairs");
        // The kill loop re-checks both heroes against the same arena (Flows/Arena.cs; heroes get knocked back / respawn elsewhere).
        foreach (var ak in new[] { "arenaX", "arenaY", "arenaMinX", "arenaMaxX", "arenaRef" }) if (b[ak] != null) s3["vars"]![ak] = b[ak]!.ToString();
        // Every further living body of the fight (up to 3: partnerName, partnerName2, partnerName3) is hit and awaited like the boss itself.
        var partnerNames = DefeatBossNames(b, boss).Skip(1).Take(3).ToList();
        // partnerDyingIsDead (belleater: the Butt never gets isDead, hp<=0 and dying=true is its final state): a partner at hp<=0 and dying counts as dead on the scene host.
        if ((bool?) b["defeatCriteria"]?["partnerDyingIsDead"] == true) s3["vars"]!["partnerDyingDead"] = "true";
        for (var pi = 0; pi < partnerNames.Count; pi++) s3["vars"]![pi == 0 ? "partnerName" : $"partnerName{pi + 1}"] = partnerNames[pi];
        // Per-boss defeat criteria (bosses.json defeatCriteria): sequences that end in a Control state with hp<=0 and never isDead (Blueblood).
        // controlStates (list, up to 3; bosses.json defeatCriteria) = FSM end states that count as defeated besides isDead / inactive / gone (Voltvyrm: 'Open Arena', Blueblood: 'Activate Final NPC').
        var endStates = new List<string>();
        if ((string?) b["defeatCriteria"]?["controlState"] is { Length: > 0 } defState) endStates.Add(defState);
        if (b["defeatCriteria"]?["controlStates"] is JsonArray csa) endStates.AddRange(csa.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0 && !endStates.Contains(x)));
        for (var k = 0; k < Math.Min(3, endStates.Count); k++) s3["vars"]![k == 0 ? "defeatState" : $"defeatState{k + 1}"] = endStates[k];
        if (endStates.Count > 3) warnings.Add($"{id}: only the first 3 defeatCriteria.controlStates are used");
        if ((bool?) b["defeatCriteria"]?["hpZeroOnOther"] == true) s3["vars"]!["hpZeroOnOther"] = "true";
        // parry (Phantom): {state, action?, nudgeHits?, timeoutMs?}: the end needs a real QuickCast within about 0.4 s of Control 'Parry Ready' (step "parry", Flows/Parry.cs).
        if (b["defeatCriteria"]?["parry"] is JsonObject pry && (string?) pry["state"] is { Length: > 0 } pst) {
            s3["vars"]!["parryState"] = pst;
            if ((string?) pry["action"] is { Length: > 0 } pac) s3["vars"]!["parryAction"] = pac;
            if (pry["nudgeHits"] != null) s3["vars"]!["parryNudgeHits"] = pry["nudgeHits"]!.ToString();
            if (pry["timeoutMs"] != null) s3["vars"]!["parryTimeoutMs"] = pry["timeoutMs"]!.ToString();
        }

        // finisher (belleater): one hit every dyingGapMs from hp<=0 until the end signal. defeatFsm "Fsm Name=State" = end signal in another FSM of the boss entity (counts as defeated like a control state).
        // endFsmMatch/endFsmState: the scene logic that must be in that state for the fight to END for the players (fsm/list on the scene host).
        if ((bool?) b["defeatCriteria"]?["finisher"] == true) s3["vars"]!["finisher"] = "true";
        if ((string?) b["defeatCriteria"]?["defeatFsm"] is { } dfsm && dfsm.IndexOf('=') is var di and > 0) {
            s3["vars"]!["defeatFsmKey"] = "fsmStates." + dfsm[..di];
            s3["vars"]!["defeatFsmKey2"] = dfsm[..di];
            s3["vars"]!["defeatFsmState"] = dfsm[(di + 1)..];
            // the end FSM is read from the boss by its EXACT object name (last path segment), never by substring (s29: 'Silk Boss' selected 'Silk Boss WebStrand (7)').
            s3["vars"]!["defeatFsmMatch"] = DefeatGuard.ExactNameMatch(DefeatBossNames(b, boss).First());
        }

        if ((string?) b["defeatCriteria"]?["endFsmMatch"] is { Length: > 0 } efm && (string?) b["defeatCriteria"]?["endFsmState"] is { Length: > 0 } efs) { s3["vars"]!["endFsmMatch"] = efm; s3["vars"]!["endFsmState"] = efs; }
        // No death event and no isDead (Voltvyrm): the shared defeat flag on both players is the cross-player end signal, so it is required, not just an INFO line.
        if ((bool?) b["defeatCriteria"]?["noDeathEvent"] == true && !string.IsNullOrEmpty(flag)) s3["vars"]!["flagRequired"] = "true";
        // Per-boss waits/damage (bosses.json defeatCriteria): multi-phase bosses need more hits and longer waits. Defaults for bosses: 60 s hit phase, 120 s death/event/flag waits (world flags of lace2/tormentedtrobbio arrive ~46 s after the kill, cogworkdancers die ~72 s after the fight start); all are polls, a fast boss passes fast; per boss via defeatCriteria.
        var dc = b["defeatCriteria"] as JsonObject;
        foreach (var (key, def) in new[] { ("damage", "200"), ("hits", "40"), ("timeoutMs", "60000"), ("deathWaitMs", "120000"), ("eventWaitMs", "120000"), ("flagWaitMs", "120000"), ("damagePct", "0"), ("dyingHits", "3"), ("dyingWaitMs", "20000"), ("dyingGapMs", "10000") })
            s3["vars"]![key] = dc?[key]?.ToString() ?? def;
        // damagePct (percent of the boss max hp per hit, multi-phase bosses: grandmothersilk, phantom): about one hit per second instead of 750 ms overkill-style hits.
        if (dc?["damagePct"] is { } dpct && double.TryParse(dpct.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var dpv) && dpv > 0) s3["vars"]!["hitIntervalMs"] = dc?["hitIntervalMs"]?.ToString() ?? "1000";
        s3["timeoutMs"] = 120000 + 2 * (int.TryParse(s3["vars"]!["timeoutMs"]!.ToString(), out var tm) ? tm : 60000) + (int.TryParse(s3["vars"]!["deathWaitMs"]!.ToString(), out var dw) ? dw : 120000) + 2 * (int.TryParse(s3["vars"]!["eventWaitMs"]!.ToString(), out var ew) ? ew : 120000) + 90000
            + (int.TryParse(s3["vars"]!["dyingWaitMs"]!.ToString(), out var dyw) ? dyw : 20000) + ((int.TryParse(s3["vars"]!["dyingHits"]!.ToString(), out var dyh) ? dyh : 3) + 1) * (int.TryParse(s3["vars"]!["dyingGapMs"]!.ToString(), out var dyg) ? dyg : 10000);
        if (s3["vars"]!["parryState"] != null) s3["timeoutMs"] = (int) s3["timeoutMs"]! + (int.TryParse(s3["vars"]!["parryTimeoutMs"]?.ToString(), out var pto) ? pto : 120000);
        // Restore puts every flag back to its ORIGINAL value, captured by boss-start's snapshot (restoreFromSnapshot=true): no hardcoded values.
        var restoreVars = new JsonObject { ["otherInstance"] = "${clientInstance}", ["defeatedFlag"] = flag ?? "", ["restoreFromSnapshot"] = "true", ["admin"] = admin, ["hostSlot"] = "${hostSlot}", ["clientSlot"] = "${clientSlot}", ["port"] = "${port}" };
        if (resetId.Length > 0) { restoreVars["serverScene"] = dataScene; restoreVars["serverId"] = resetId; }
        if ((b["questEntries"] as JsonArray)?.Count > 0) restoreVars["quests"] = string.Join(",", b["questEntries"]!.AsArray().Select(q => q?.ToString()).Where(q => !string.IsNullOrEmpty(q)));
        var s4 = FlowStep($"{g}-restore", $"{id} restore", "boss-restore", restoreVars, "${hostInstance}", 180000, "pairs");
        return (s1, s2, s3, s4);
    }

    /// <summary>
    /// `gen-plan boss-matrix`: per planned boss (and killer) host start -> hp sync -> shared defeat -> restore, ordered by area, on multiplayer-folder slots 1-8.
    /// Options: --pairs, --slots, --killers nonhost,scenehost, --bosses-only id,id, --area A,B (substring of the area), --dlc-only, --no-dlc, --no-minibosses,
    /// --start-only (boss-start steps only), --no-restore (omit the boss-restore cleanup step), --include-slow, --include-guesses, --reset-encountered, --start-at ID, --order area|file, --bosses FILE.
    /// </summary>
    private static JsonObject BossMatrix(Args a) {
        var file = BossFile(a) ?? throw new CliError("bosses.json not found (--bosses FILE; shipped as data/bosses.json)");
        var doc = JsonNode.Parse(File.ReadAllText(file))!;
        var (pairs, all) = PairsOf(a);
        var (slotsCsv, warnings) = BossSlots(a, all);
        var slotList = slotsCsv.Split(',').ToList();
        var tier = TierCtx.Make(a);
        var plan = Skeleton("boss-matrix", a, pairs, all, true, slotsCsv);
        var admin = AdminOf(a, all);
        plan["topology"] = Topology(a);
        plan["admin"] = admin;
        var steps = new JsonArray();
        Prelude(plan, steps, all, a, slotsCsv, tier, pairs);
        var pending = new List<(string unit, string id, Action add)>();
        plan["slots"] = slotsCsv;
        if (warnings.Count > 0) plan["warnings"] = new JsonArray(warnings.Select(w => (JsonNode) JsonValue.Create(w)!).ToArray());
        var only = (a.Option("bosses-only") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var areaFilter = a.Option("area");
        var killers = (a.Option("killers") ?? "nonhost").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        foreach (var k in killers) if (k is not ("nonhost" or "scenehost" or "host" or "client")) throw new UsageException($"--killers: unknown killer '{k}' (nonhost | scenehost | host | client)");
        var slow = a.Flag("include-slow") ? new Dictionary<string, string>() : SlowScenes.Load();
        var unloadable = UnloadableScenes();
        var startAt = a.Option("start-at");
        var unplanned = new JsonArray();
        var list = (doc["bosses"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if ((a.Option("order") ?? "area") == "area")
            list = list.OrderBy(b => (int?) b["areaOrder"] ?? 999).ThenBy(b => (string?) b["scene"] ?? "", StringComparer.Ordinal).ThenBy(b => (string) b["id"]!, StringComparer.Ordinal).ToList();
        var started = startAt == null;
        var planned = 0;
        foreach (var b in list) {
            var id = (string) b["id"]!;
            if (!started) { if (id.Equals(startAt, StringComparison.OrdinalIgnoreCase)) started = true; else continue; }
            if (only.Count > 0 && !only.Contains(id)) continue;
            if (areaFilter != null && !AreaMatches((string?) b["area"], areaFilter)) continue;
            var dlc = (bool?) b["dlc"] == true;
            if ((a.Flag("dlc-only") && !dlc) || (a.Flag("no-dlc") && dlc)) continue;
            var kind = (string?) b["kind"] ?? "boss";
            if (kind == "miniboss" && a.Flag("no-minibosses")) continue;
            var scene = (string?) b["scene"];
            var additive = (string?) b["additiveScene"];
            var flag = (b["defeatedFlags"] as JsonArray)?.FirstOrDefault()?.ToString();
            var boss = (string?) b["bossEntityName"] ?? "";
            var conf = (string?) b["confidence"] ?? "unknown";
            void Skip(string why) => unplanned.Add(new JsonObject { ["id"] = id, ["name"] = (string?) b["name"], ["scene"] = scene, ["confidence"] = conf, ["reason"] = why });
            if (scene == null) { Skip("scene unknown (fill it in tools/curate_bosses.py; find it with boss-candidates / a playerdata diff)"); continue; }
            if (conf == "guess" && !a.Flag("include-guesses")) { Skip("scene is only a guess (--include-guesses to plan it)"); continue; }
            if ((bool?) b["noArena"] == true && !a.Flag("include-no-arena")) { Skip($"no arena in {scene}: {(string?) b["noArenaNote"] ?? "the fight is not reachable by scene load"}" + ((string?) b["aliasOf"] is { Length: > 0 } al ? $" (the real fight is {al}); never counted as passed; --include-no-arena to plan it anyway" : "; --include-no-arena to plan it anyway")); continue; }
            if (unloadable.Contains(scene)) { Skip($"{scene} is an unloadable additive scene and no parent scene is recorded"); continue; }
            if (slow.TryGetValue(scene, out var why) && (bool?) b["slowVerified"] != true) { Skip($"slow scene {scene} ({why}); --include-slow to plan it"); continue; }
            if (boss.Length == 0) { Skip("no bossEntityName (hp sync / defeat need the entity name; run boss-candidates there)"); continue; }
            var registered = (string?) b["registered"] == "registered";
            var dataScene = (string?) b["dataScene"] ?? additive ?? scene;
            var resetId = (b["battleSceneIds"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
            var world = (string?) b["worldVariant"] is "blackthread" ? "blackthread" : "normal";
            var waitMs = (int?) b["cutsceneWaitMs"] ?? 60000;
            var expectEvent = (bool?) b["sharedDefeatEvent"] == true;
            var enc = a.Flag("reset-encountered") ? (b["encounteredFlags"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "" : "";
            foreach (var killer in killers) {
                var g = $"boss-{id}-{killer}";
                var unitId = $"boss:{id}/{killer}";
                pending.Add((unitId, id, () => {
                var (s1, s2, s3, s4) = BossSteps(b, boss, killer, admin, enc, warnings);
                // Scene host: arenas are gated by the SCENE HOST's local story flags (the pair host = scene host). preferSceneHost = instances or slots (slot:N) whose save satisfies
                // the arena: the group then only runs on a pair with such a host; else requiredFlags (personal bools) are set on the scene host before the entry and reverted by boss-restore
                // (before-values are printed); else default.
                var approach = "default";
                var prefer = (b["preferSceneHost"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
                if (prefer.Count > 0) {
                    var ok = pairs.Where(p => prefer.Any(w => w.Equals(p.host, StringComparison.OrdinalIgnoreCase)
                        || (w.StartsWith("slot:", StringComparison.OrdinalIgnoreCase) && all.IndexOf(p.host) is var hi and >= 0 && slotList.ElementAtOrDefault(hi) == w[5..]))).Select(p => p.host).ToList();
                    if (ok.Count > 0) {
                        foreach (var s in new[] { s1, s2, s3, s4 }) s["units"] = new JsonArray(ok.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
                        approach = "preferSceneHost:" + string.Join("|", ok);
                    } else if (!a.Flag("ignore-prefer-scene-host")) {
                        // s24: falling back to ANY pair ran these arenas on the 100% save of slot 1 and failed with 'fight not engaged' every time (the arena is gated by the scene host's
                        // local story flags): the boss is not planned on pairs without a matching scene host (never a fake failure). --ignore-prefer-scene-host plans it anyway.
                        var dropMsg = $"{id}: preferSceneHost {string.Join(",", prefer)} matches no pair host: NOT planned on these pairs (run it on a pair with host slot 3/4, or pass --ignore-prefer-scene-host)";
                        if (!warnings.Contains(dropMsg)) warnings.Add(dropMsg);
                        if (!unplanned.OfType<JsonObject>().Any(u => (string?) u["id"] == id && ((string?) u["reason"] ?? "").StartsWith("preferSceneHost", StringComparison.Ordinal)))
                            Skip($"preferSceneHost {string.Join(",", prefer)} matches no pair host (--ignore-prefer-scene-host plans it anyway)");
                        return;
                    } else warnings.Add($"{id}: preferSceneHost {string.Join(",", prefer)} matches no pair host; planned anyway (--ignore-prefer-scene-host)");
                }

                var reqT = (b["requiredFlags"] as JsonObject ?? []).Where(kv => (bool?) kv.Value == true).Select(kv => kv.Key).ToList();
                var reqF = (b["requiredFlags"] as JsonObject ?? []).Where(kv => (bool?) kv.Value == false).Select(kv => kv.Key).ToList();
                if (reqT.Count > 0 || reqF.Count > 0) {
                    for (var k = 0; k < Math.Min(4, reqT.Count); k++) s1["vars"]![$"reqTrue{k + 1}"] = reqT[k];
                    for (var k = 0; k < Math.Min(3, reqF.Count); k++) s1["vars"]![$"reqFalse{k + 1}"] = reqF[k];
                    approach = (approach == "default" ? "" : approach + " + ") + "requiredFlags:" + string.Join(",", reqT.Select(x => x + "=true").Concat(reqF.Select(x => x + "=false")));
                }

                s1["vars"]!["sceneHostApproach"] = approach;
                // Never two pairs in the same boss scene / the same boss at once (two scene hosts in one scene: scene-host conflicts).
                var excl = new List<string> { "scene:" + scene, "boss:" + id };
                if (additive != null) excl.Add("scene:" + additive);
                if (!string.IsNullOrEmpty(flag)) excl.Add("flag:" + flag);
                excl.AddRange((b["altScenes"] as JsonArray ?? []).Select(x => "scene:" + x));
                foreach (var s in new[] { s1, s2, s3, s4 }) s["exclusive"] = new JsonArray(excl.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
                foreach (var s in new[] { s1, s2, s3, s4 }) {
                    s["group"] = g;
                    s["area"] = (string?) b["area"];
                }

                s4["always"] = true;
                s1["notes"] = string.Join(" | ", new[] { (string?) b["notes"] }.Concat((b["prerequisites"] as JsonArray ?? []).Select(p => p?.ToString())).Where(x => !string.IsNullOrEmpty(x)));
                // --start-only: only the start step of each group (no hp sync / defeat / restore); --no-restore: no restore ("always" cleanup) step.
                var startOnly = a.Flag("start-only");
                var noRestore = startOnly || a.Flag("no-restore");
                foreach (var s in new[] { s1, s2, s3, s4 }) {
                    if ((startOnly && s != s1) || (noRestore && s == s4)) continue;
                    s["ledgerUnit"] = unitId; steps.Add(s);
                }
                s4["ledgerRole"] = "cleanup";
                }));
            }

            planned++;
        }

        // Tier: which boss/killer groups run at all (quick = a couple of bosses, first killer only).
        HashSet<string>? smoke = null;
        if (tier.Tier == Tier.Quick) {
            var ids = pending.Select(p => p.id).Distinct().ToList();
            var chosen = tier.Cfg.QuickList("bosses").Where(ids.Contains).ToList();
            foreach (var i in ids) if (chosen.Count < ((int?) tier.Cfg.Quick["bossCount"] ?? 2) && !chosen.Contains(i)) chosen.Add(i);
            smoke = pending.Where(p => chosen.Contains(p.id) && p.unit.EndsWith("/" + killers[0], StringComparison.Ordinal)).Select(p => p.unit).ToHashSet(StringComparer.Ordinal);
        }

        var run = tier.Choose(pending.Select(p => p.unit), smoke);
        foreach (var p in pending.Where(p => run.Contains(p.unit))) p.add();
        planned = pending.Where(p => run.Contains(p.unit)).Select(p => p.id).Distinct().Count();
        var bring = a.Flag("no-bringup") ? 0 : tier.Cfg.BringupSecondsPerInstance * all.Count;
        var estMin = (bring + pending.Where(p => run.Contains(p.unit)).Sum(p => tier.Seconds(p.unit)) / pairs.Count) / 60.0;
        var fullMin = (bring + pending.Sum(p => tier.Seconds(p.unit)) / pairs.Count) / 60.0;
        var skippedMin = tier.Choices.Where(c => !c.Run).Sum(c => tier.Seconds(c.Unit)) / pairs.Count / 60.0;
        plan["tier"] = tier.Meta(estMin, fullMin, skippedMin);
        plan["estimate"] = new JsonObject { ["bosses"] = planned, ["pairs"] = pairs.Count, ["minutes"] = Math.Round(estMin), ["fullMinutes"] = Math.Round(fullMin) };
        Console.WriteLine(tier.Describe("boss-matrix", estMin, fullMin));

        if (warnings.Count > 0) plan["warnings"] = new JsonArray(warnings.Select(w => (JsonNode) JsonValue.Create(w)!).ToArray());
        plan["steps"] = steps;
        plan["unplanned"] = unplanned;
        plan["bossFile"] = file;
        plan["summary"] = new JsonObject { ["entries"] = list.Count, ["planned"] = planned, ["unplanned"] = unplanned.Count, ["killers"] = string.Join(",", killers), ["stepsPerBoss"] = 4 };
        return plan;
    }

    /// <summary>
    /// Save slot the late joiner (the first client, all[1]) rejoins with: its own bring-up slot, which must not be the host's slot (one server, one
    /// save per slot); --rejoin-slot overrides. Slots follow --slots / the default 1..n of the bring-up.
    /// </summary>
    internal static string RejoinSlot(Args a, List<string> all, int pairIndex = 0, bool perPair = false) {
        var instances = all.Count;
        var explicitSlots = (a.Option("slots") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        // explicit --slots first, then the pair's slots by instance name; instances with other names follow the pair index when per-pair
        string Slot(int i) => i < explicitSlots || !perPair || System.Text.RegularExpressions.Regex.IsMatch(all[i], @"^pc-a(-\d+)?$") ? SlotOf(a, all, i) : PairSlot(pairIndex, i);
        var host = Slot(0);
        var pick = a.Option("rejoin-slot") ?? Slot(1);
        if (pick == host) pick = Enumerable.Range(1, 4).Select(n => n.ToString()).Concat(Enumerable.Range(0, instances).Select(Slot)).First(s => s != host && int.TryParse(s, out var n) && SaveSnapshotPolicy.IsSlotNumber(n));
        return pick;
    }

    // --- world flag matrix -----------------------------------------------------------------------------------------
    /// <summary>Plan options shared by gen-plan and coverage: batch sizes and the kinds in the plan.</summary>
    internal sealed record WorldOpts(int WorldBatch, int PersonalBatch, int ItemBatch, HashSet<string> Modes, bool IncludeSession, string SaveData, int? MaxItems, int? MaxPersonal) {
        public static WorldOpts From(Args a, string? repo) {
            var kinds = (a.Option("kinds") ?? "world,personal,items,pitems").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => k == "personal-items" ? "pitems" : k).ToHashSet();
            return new WorldOpts(int.Parse(a.Option("batch") ?? "50"), int.Parse(a.Option("personal-batch") ?? "200"), int.Parse(a.Option("item-batch") ?? "150"), kinds,
                a.Flag("include-session"), a.Option("save-data") ?? WorldModel.DefaultPath(repo), int.TryParse(a.Option("max-items"), out var mi) ? mi : null, int.TryParse(a.Option("max-personal"), out var mp) ? mp : null);
        }
    }

    internal static WorldModel LoadWorldModel(Args a, WorldOpts o) {
        if (!File.Exists(o.SaveData)) throw new CliError($"save-data.json not found ({o.SaveData}); pass --save-data FILE (SSMP/Resource/save-data.json)");
        var classes = SaveClasses.Load(a.Option("classes"), a.Option("registry"), m => Console.Error.WriteLine("warning: " + m));
        var m = WorldModel.Load(o.SaveData, classes.Loaded ? classes : null, o.IncludeSession);
        // Sampling is opt-in only (--max-items / --max-personal); the sampled-out keys are listed as exclusions, never dropped silently.
        void Sample(string[] modes, int? max) {
            if (max == null) return;
            var keys = m.Keys.Where(k => modes.Contains(k.Mode)).ToList();
            if (keys.Count <= max) return;
            var stride = (int) Math.Ceiling(keys.Count / (double) max);
            var drop = keys.Where((_, i) => i % stride != 0).ToList();
            foreach (var k in drop) m.Excluded.Add(new("sampled", k.Unit, $"sampled out by an explicit cap (every {stride}.)"));
            var set = drop.ToHashSet();
            m.Keys.RemoveAll(set.Contains);
        }

        Sample(["items", "pitems"], o.MaxItems);
        Sample(["personal"], o.MaxPersonal);
        return m;
    }

    /// <summary>`--shard I/N`: this run takes the batches whose index mod N == I-1 (indexes are stable over tiers, so N sessions split a full run without overlap).</summary>
    internal static (int i, int n) ParseShard(string? s) {
        if (string.IsNullOrEmpty(s)) return (1, 1);
        var p = s.Split('/');
        if (p.Length != 2 || !int.TryParse(p[0], out var i) || !int.TryParse(p[1], out var n) || n < 1 || i < 1 || i > n) throw new UsageException("--shard needs I/N with 1 <= I <= N (e.g. 2/4)");
        return (i, n);
    }

    private static JsonObject WorldMatrix(Args a) {
        var (pairs, all) = PairsOf(a);
        var host = all[0];
        var clients = all.Skip(1).ToList();
        var tier = TierCtx.Make(a);
        var o = WorldOpts.From(a, tier.Src?.Repo);
        var model = LoadWorldModel(a, o);
        var plan = Skeleton("world-matrix", a, pairs, all, false);
        plan["defaults"]!["checkpointEvery"] = int.Parse(a.Option("checkpoint-every") ?? "10");
        plan["notes"] = "Server-wide /worlddata sets reach every connected instance (all pairs): these batches run strictly one after the other, " +
                        "and every assertion is scoped to the batch's own keys and the listed clients. To split a full run over several sessions use --shard I/N " +
                        "(disjoint batches) and/or --resume (skip keys that passed on the current SSMP commit).";
        var steps = new JsonArray();
        var perPair = Topology(a) == "per-pair";
        Prelude(plan, steps, all, a, null, tier, perPair ? pairs : null);
        plan["topology"] = Topology(a);
        // per-pair: the pair's own server port and slots (pair B = pc-a-3/pc-a-4 = port 26961, slots 3/4), also for the late-join/rejoin inside the batches
        var pairIdx = PairIndex(a, host, 0);
        var rejoinSlot = RejoinSlot(a, all, pairIdx, perPair);
        var serverPort = ServerPort(a, all, host).ToString();
        // Late-join check (to-main-menu + join) per batch is the slow part: every batch in full, every 3rd in normal, none in quick unless --rejoin-every says otherwise.
        var rejoinEvery = int.Parse(a.Option("rejoin-every") ?? tier.Cfg.RejoinEvery(tier.Tier).ToString());
        var (shardI, shardN) = ParseShard(a.Option("part") ?? a.Option("shard"));
        var unplanned = new JsonArray();

        // --scope gaps: only what the ledger has no result for (see WorldGaps), split over pairs by room so that both plans agree whenever they are made
        var scope = a.Option("scope");
        if (scope != null) {
            if (scope != "gaps") throw new UsageException("--scope takes 'gaps' (all keys: leave it out, with --tier full --resume)");
            var slots = new[] { SlotOf(a, all, 0), rejoinSlot };
            if (slots.Any(s => int.Parse(s) < 5)) throw new CliError($"--scope gaps runs on hidden slots only (5/6 or 7/8), not {string.Join("/", slots)}: --pairs pc-a-5:pc-a-6 or pc-a-7:pc-a-8 --topology per-pair");
            var why = WorldGaps.Select(model.Keys, tier.Ledger, tier.Src, o.SaveData);
            unplanned.Add(new JsonObject { ["info"] = "--scope gaps: " + string.Join(", ", why.Values.GroupBy(x => x).Select(g => $"{g.Count()} {g.Key}")) });
            Console.WriteLine($"world-matrix: gaps: {string.Join(", ", why.Values.GroupBy(x => x).Select(g => $"{g.Count()} {g.Key}"))}");
            model.Keys.RemoveAll(k => !why.ContainsKey(k.Unit) || WorldGaps.Part(k, shardN) != shardI);
        }

        var chunks = model.Chunks(o.Modes, o.WorldBatch, o.PersonalBatch, o.ItemBatch);
        var allUnits = chunks.SelectMany(c => c.Keys.Select(k => k.Unit)).ToList();
        HashSet<string>? smoke = null;
        if (tier.Tier == Tier.Quick) smoke = chunks.Where(c => c.Mode == "world").SelectMany(c => c.Keys.Select(k => k.Unit)).Take((int?) tier.Cfg.Quick["worldFlags"] ?? 5).ToHashSet(StringComparer.Ordinal);
        var run = tier.Choose(allUnits, smoke);
        if (scope == "gaps") {
            run = allUnits.ToHashSet(StringComparer.Ordinal);
            tier.Choices.Clear();
            tier.Choices.AddRange(allUnits.Select(u => new Choice(u, true, "gap")));
        }
        // --resume: keys that already passed on the CURRENT SSMP commit are not repeated (any tier; with full this is what makes a full run restartable).
        if (a.Flag("resume") && tier.Src?.Head is { } head) {
            var done = 0;
            for (var i = 0; i < tier.Choices.Count; i++) {
                var c = tier.Choices[i];
                if (!c.Run) continue;
                var rec = tier.Ledger.Get(c.Unit);
                if ((bool?) rec?["pass"] == true && (string?) (rec?["lastPass"] as JsonObject)?["ssmp"] is { } sv && (head.StartsWith(sv, StringComparison.Ordinal) || sv.StartsWith(head, StringComparison.Ordinal))) {
                    tier.Choices[i] = new Choice(c.Unit, false, "passed on this SSMP commit (resume)");
                    run.Remove(c.Unit);
                    done++;
                }
            }

            unplanned.Add(new JsonObject { ["info"] = $"--resume: {done} key(s) already passed on SSMP {head} are skipped" });
        }

        double batchSeconds = 0;
        var planned = new List<WorldChunk>();
        foreach (var c in chunks) {
            if (scope == null && c.Index % shardN != shardI - 1) continue;
            var ks = c.Keys.Where(k => run.Contains(k.Unit)).ToList();
            if (ks.Count == 0) continue;
            planned.Add(new WorldChunk(c.Mode, c.Label, c.Index, ks));
        }

        // shard guard: snapshot of everything before the first batch, verification (+ restore) after the last one
        if (planned.Count > 0 && !a.Flag("no-shard-check")) {
            var snapName = $"world-shard-{shardI}of{shardN}-{host}";
            steps.Add(FlowStep("wf-shard-snapshot", "shard snapshot (all PlayerData + SceneData, before)", "world-snapshot", new JsonObject {
                ["action"] = "take", ["hostInstance"] = host, ["clients"] = string.Join(",", clients), ["name"] = snapName }, null, 300000));
        }

        foreach (var c in planned) {
            var rejoin = rejoinEvery > 0 && (c.Index % rejoinEvery == 0) ? "true" : "false";
            // every room of an item batch may have to be visited: load, leave
            var rooms = c.Keys.Select(k => k.Scene).Where(s => s != null).Distinct().Count();
            steps.Add(FlowStep($"wf-{c.Label}-{c.Index + 1:000}", $"{c.Label} {c.Index + 1} ({c.Keys.Count})", "world-flag-batch", new JsonObject {
                ["mode"] = c.Mode, ["hostInstance"] = host, ["clients"] = string.Join(",", clients), ["keys"] = string.Join(",", c.Keys.Select(k => k.Key)),
                ["types"] = string.Join(",", c.Keys.Select(k => k.VType)), ["rejoin"] = rejoin, ["rejoinSlot"] = rejoinSlot
            }.WithPort(serverPort).With("ownServer", perPair ? "true" : null), null, c.Mode is "items" or "pitems" ? 1800000 + 60000 * rooms : 900000));
        }

        if (planned.Count > 0 && !a.Flag("no-shard-check"))
            steps.Add(FlowStep("wf-shard-verify", "shard verification (differences from the pre-shard snapshot)", "world-snapshot", new JsonObject {
                ["action"] = "verify", ["hostInstance"] = host, ["clients"] = string.Join(",", clients), ["name"] = $"world-shard-{shardI}of{shardN}-{host}" }, null, 600000));

        batchSeconds = WorldModel.EstimateSeconds(planned, tier.Ledger, tier.Cfg, rejoinEvery, clients.Count);
        // a gap may have no entry yet: the host visits and leaves each of its rooms (two loads and a settle)
        if (scope == "gaps") batchSeconds += planned.SelectMany(c => c.Keys).Select(k => k.Scene).Where(s => s != null).Distinct().Count() * (Hx.Num(tier.Cfg.Doc["worldRoomVisitSeconds"]) ?? 15);
        var bring = a.Flag("no-bringup") ? 0 : tier.Cfg.BringupSecondsPerInstance * all.Count;
        var estMin = (bring + batchSeconds) / 60.0; // server-wide sets: batches are strictly sequential
        var fullMin = (bring + WorldModel.EstimateSeconds(chunks, tier.Ledger, tier.Cfg, tier.Cfg.RejoinEvery(Tier.Full), clients.Count)) / 60.0;
        var skippedMin = tier.Choices.Where(c => !c.Run).Sum(c => tier.Seconds(c.Unit)) / 60.0;
        plan["tier"] = tier.Meta(estMin, fullMin, skippedMin);
        var perMode = new JsonObject();
        foreach (var m in WorldModel.Modes) perMode[m] = new JsonObject { ["synced"] = model.Keys.Count(k => k.Mode == m), ["planned"] = planned.Where(c => c.Mode == m).Sum(c => c.Keys.Count), ["batches"] = planned.Count(c => c.Mode == m) };
        plan["estimate"] = new JsonObject { ["flags"] = planned.Sum(c => c.Keys.Count), ["batches"] = planned.Count, ["minutes"] = Math.Round(estMin), ["fullMinutes"] = Math.Round(fullMin), ["shard"] = $"{shardI}/{shardN}", ["perMode"] = perMode };
        Console.WriteLine(tier.Describe("world-matrix", estMin, fullMin) + $"; {planned.Sum(c => c.Keys.Count)} key(s) in {planned.Count} batch(es)" + (shardN > 1 ? $", shard {shardI}/{shardN}" : ""));
        unplanned.Add(new JsonObject { ["info"] = $"synced keys in the plan model: {model.Keys.Count} (source {model.Source}); excluded: {model.Excluded.Count}" });
        foreach (var g in model.Excluded.GroupBy(e => (e.Section, e.Reason)).OrderBy(g => g.Key.Section).ThenBy(g => g.Key.Reason, StringComparer.Ordinal))
            unplanned.Add(new JsonObject { ["excluded"] = g.Key.Section, ["reason"] = g.Key.Reason, ["count"] = g.Count(), ["sample"] = string.Join(", ", g.Take(5).Select(e => e.Key)) });
        plan["steps"] = steps;
        plan["unplanned"] = unplanned;
        return plan;
    }
}
