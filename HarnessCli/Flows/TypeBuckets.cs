using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>Where a census entity type goes in the validation plan. Exactly one per type; nothing is dropped.</summary>
internal static class Bucket {
    /// <summary>An active, alive census entity exists: the entity matrix checks it (entity-scene-check).</summary>
    public const string Planned = "planned";
    /// <summary>A boss (data/bosses.json): covered by the boss matrix (boss ledger ids).</summary>
    public const string BossMatrix = "boss-matrix";
    /// <summary>Only inactive/pooled/dead in the census, but it has an activation recipe: planned with an activation step.</summary>
    public const string ActivationNeeded = "activation-needed";
    /// <summary>data/not-synced-types.json: SSMP deliberately does not sync it.</summary>
    public const string NotSynced = "not-synced";
    /// <summary>Needs investigation (evidence in the reason): no activation info, unregistered real enemy, prop-like object, ...</summary>
    public const string Unknown = "unknown";

    public static readonly string[] All = [Planned, BossMatrix, ActivationNeeded, NotSynced, Unknown];
}

/// <summary>One census type's classification.</summary>
internal sealed class TypeClass {
    public string Type = "", BucketName = "", Reason = "";
    /// <summary>boss-matrix: the data/bosses.json ids this type maps to.</summary>
    public List<string> Bosses = new();
    /// <summary>activation-needed: scene, gate, entity path, method, recipe steps (go/set-active, reflect/call StartBattle ...).</summary>
    public JsonObject? Activation;
    /// <summary>Unregistered object that looks like a real enemy (hp, enemy effects components): SSMP decides to register it or add it to not-synced-types.json.</summary>
    public bool SsmpNotRegistered;
    public bool Registered;
    public int Count, ActiveCount;
    public List<string> Scenes = new();
    public string? ExamplePath;
    public double? Hp;

    public JsonObject ToJson() {
        var o = new JsonObject { ["type"] = Type, ["bucket"] = BucketName, ["reason"] = Reason };
        if (Bosses.Count > 0) o["boss"] = new JsonArray(Bosses.Select(b => (JsonNode) JsonValue.Create(b)!).ToArray());
        if (Activation != null) o["activation"] = Activation.DeepClone();
        if (SsmpNotRegistered) o["ssmpNotRegistered"] = true;
        return o;
    }
}

internal sealed record ClassifyOptions(bool OnlyRegistered = false, bool SkipBoss = false, ISet<string>? SlowScenes = null);

/// <summary>
/// Classifies every type of a census into one of <see cref="Bucket"/> (planned | boss-matrix | activation-needed | not-synced | unknown), each with a reason.
/// Used by `gen-plan entity-matrix` (what is planned / unplanned) and `harness coverage`.
/// </summary>
internal static class TypeBuckets {
    private static string Norm(string? s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private sealed class Seen {
        public string Type = "";
        public bool Registered, BossGuess;
        public readonly List<(string scene, string gate, JsonObject ent, int others, long ms, bool slow)> Ents = new();
        public bool HasActive(bool slow) => Ents.Any(x => x.slow == slow && IsActive(x.ent));
    }

    private static bool IsActive(JsonObject e) => (bool?) e["active"] != false && (bool?) e["isDead"] != true;
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Boss ids of data/bosses.json that cover a type: by entityType, bossEntityName (= object name) or the id/name of a boss without entityType.</summary>
    internal static List<string> BossesFor(string type, IEnumerable<string> names, JsonObject? bosses) {
        var found = new List<string>();
        var nt = Norm(type.TrimStart('?'));
        var nn = names.Select(Norm).Where(x => x.Length > 0).ToHashSet();
        foreach (var b in (bosses?["bosses"] as JsonArray ?? []).OfType<JsonObject>()) {
            var id = Str(b["id"]);
            if (id == null) continue;
            var et = Str(b["entityType"]);
            var ben = Str(b["bossEntityName"]);
            var bname = Norm(System.Text.RegularExpressions.Regex.Replace(Str(b["name"]) ?? "", @"\s*\(.*?\)", ""));
            var hit = (et != null && string.Equals(et, type, StringComparison.OrdinalIgnoreCase))
                      || (et == null && ((ben != null && nn.Contains(Norm(ben))) || (bname.Length > 3 && (nn.Contains(bname) || bname == nt)) || Norm(id) == nt));
            if (hit) found.Add(id);
        }

        return found;
    }

    private static bool LooksLikeEnemy(JsonObject e) {
        var hp = Math.Max(Hx.Num(e["hp"]) ?? 0, Hx.Num(e["initHp"]) ?? 0);
        var comps = (e["components"] as JsonArray ?? []).Select(c => Str(c) ?? "").ToList();
        return hp > 0 && comps.Any(c => c.StartsWith("EnemyHitEffects", StringComparison.Ordinal) || c.StartsWith("EnemyDeathEffects", StringComparison.Ordinal) || c == "HealthManager");
    }

    internal static List<TypeClass> Classify(JsonNode census, JsonObject? bosses, JsonObject? notSynced, ClassifyOptions? opt = null) {
        opt ??= new ClassifyOptions();
        var slow = opt.SlowScenes ?? new HashSet<string>();
        var seen = new SortedDictionary<string, Seen>(StringComparer.Ordinal);
        foreach (var (sname, node) in census["scenes"] as JsonObject ?? new JsonObject()) {
            if (node is not JsonObject r || (string?) r["status"] != "ok") continue;
            var ents = (r["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var active = ents.Count(IsActive);
            long ms = (long?) r["ms"] ?? long.MaxValue;
            foreach (var e in ents) {
                var type = Str(e["type"]) ?? "?";
                if (!seen.TryGetValue(type, out var s)) seen[type] = s = new Seen { Type = type };
                s.Registered |= (bool?) e["registered"] == true;
                s.Ents.Add((sname, Str(r["gate"]) ?? "left1", e, active - (IsActive(e) ? 1 : 0), ms, slow.Contains(sname)));
            }
        }

        foreach (var t in census["types"] as JsonArray ?? []) {
            if (Str(t?["type"]) is { } ty && !seen.ContainsKey(ty)) seen[ty] = new Seen { Type = ty, Registered = (bool?) t?["registered"] == true || (int?) t?["registeredCount"] > 0 };
            if (Str(t?["type"]) is { } ty2 && seen.TryGetValue(ty2, out var s2) && (bool?) t?["bossGuess"] == true) s2.BossGuess = true;
        }

        var result = new List<TypeClass>();
        foreach (var (type, s) in seen) {
            var c = new TypeClass { Type = type, Registered = s.Registered, Count = s.Ents.Count, ActiveCount = s.Ents.Count(x => IsActive(x.ent)) };
            c.Scenes = s.Ents.Select(x => x.scene).Distinct(StringComparer.Ordinal).Take(6).ToList();
            c.ExamplePath = Str(s.Ents.FirstOrDefault().ent?["path"]);
            c.Hp = s.Ents.Select(x => Hx.Num(x.ent["hp"])).FirstOrDefault(h => h != null);
            result.Add(c);
            var bossIds = BossesFor(type, s.Ents.Select(x => Str(x.ent["baseName"]) ?? Str(x.ent["name"]) ?? ""), bosses);
            var nsReason = !s.Registered ? NotSynced.Reason(type, notSynced) : null;
            if (nsReason != null) { Set(c, Bucket.NotSynced, nsReason); continue; }
            if (opt.OnlyRegistered && !s.Registered) { Set(c, Bucket.Unknown, "not registered (--only-registered excluded it); SSMP: not registered"); c.SsmpNotRegistered = s.Ents.Any(x => LooksLikeEnemy(x.ent)); continue; }
            var activeNormal = s.HasActive(false);
            if (activeNormal) {
                if (opt.SkipBoss && (s.BossGuess || bossIds.Count > 0)) { c.Bosses = bossIds; Set(c, Bucket.BossMatrix, bossIds.Count > 0 ? $"boss, covered by the boss matrix ({string.Join(", ", bossIds)}); excluded here by --skip-boss" : "boss guess (isBossGuess) with no data/bosses.json entry; excluded here by --skip-boss"); continue; }
                Set(c, Bucket.Planned, "active in the census: entity check");
                continue;
            }

            if (s.HasActive(true)) { Set(c, Bucket.Unknown, "only active in known-slow/hanging census scenes (" + string.Join(", ", s.Ents.Where(x => x.slow && IsActive(x.ent)).Select(x => x.scene).Distinct().Take(3)) + "); use --include-slow"); continue; }
            if (bossIds.Count > 0) { c.Bosses = bossIds; Set(c, Bucket.BossMatrix, $"boss, only inactive/pooled in the census; covered by the boss matrix ({string.Join(", ", bossIds)})"); continue; }
            if (s.Ents.Count == 0) { Set(c, Bucket.Unknown, "listed in the census types but no entity detail in any scene (failed/unloadable scenes?)"); continue; }
            if (!s.Registered) {
                var enemy = s.Ents.FirstOrDefault(x => LooksLikeEnemy(x.ent)).ent;
                if (enemy != null) {
                    c.SsmpNotRegistered = true;
                    Set(c, Bucket.Unknown, $"SSMP: not registered. Real enemy (hp {Hx.Num(enemy["hp"])}, enemy effects components) never active in the census; register it in SSMP or add it to not-synced-types.json");
                } else Set(c, Bucket.Unknown, $"not registered and prop-like (hp {c.Hp?.ToString() ?? "?"}, no enemy components): add it to not-synced-types.json if it is not an enemy");
                continue;
            }

            var act = ActivationFor(s);
            if (act.activation == null) Set(c, Bucket.Unknown, act.why);
            else { c.Activation = act.activation; Set(c, Bucket.ActivationNeeded, act.why); }
        }

        return result;
    }

    private static void Set(TypeClass c, string bucket, string reason) { c.BucketName = bucket; c.Reason = reason; }

    /// <summary>Activation recipe for a registered type that is never active in the census. Path evidence only (the census does not record WHICH ancestor is inactive): every ancestor is set active, top-down.</summary>
    private static (JsonObject? activation, string why) ActivationFor(Seen s) {
        // Best entity: a non-pooled one with a hierarchy path (an inactive parent / battle scene), cheapest scene first, slow scenes last.
        var cands = s.Ents.Where(x => !x.slow).DefaultIfEmpty().Concat(s.Ents.Where(x => x.slow)).Where(x => x.ent != null).ToList();
        bool Pooled(JsonObject e) => (Str(e["name"]) ?? "").Contains("(Clone)", StringComparison.Ordinal) && !(Str(e["path"]) ?? "").Contains('/');
        var real = cands.Where(x => !Pooled(x.ent) && (bool?) x.ent["isDead"] != true).ToList();
        if (real.Count == 0) {
            var spawns = s.Ents.Count(x => x.ent["spawns"] is JsonArray { Count: > 0 });
            var dead = s.Ents.Count(x => (bool?) x.ent["isDead"] == true);
            return (null, $"pooled (Clone) root object(s) only ({s.Ents.Count} in {s.Ents.Select(x => x.scene).Distinct().Count()} scene(s), e.g. {Str(s.Ents[0].ent["name"])} @ {s.Ents[0].scene}), registered by SSMP at the pool; spawner/trigger not identifiable from the census (entities with spawns: {spawns}, dead: {dead}). Needs investigation in a live session: which spawner/FSM puts it into the scene");
        }

        var best = real.OrderBy(x => x.slow).ThenBy(x => (Str(x.ent["path"]) ?? "").Count(ch => ch == '/') > 0 ? 0 : 1).ThenBy(x => x.others).ThenBy(x => x.ms).First();
        var path = Str(best.ent["path"]) ?? Str(best.ent["name"]) ?? "";
        var segs = path.Split('/');
        var steps = new JsonArray();
        var method = new List<string>();
        for (var i = 1; i <= segs.Length; i++) {
            var prefix = string.Join('/', segs.Take(i));
            steps.Add(new JsonObject { ["command"] = "go/set-active", ["name"] = "activate " + segs[i - 1], ["args"] = new JsonObject { ["go"] = prefix, ["scene"] = best.scene, ["active"] = true }, ["optional"] = true });
        }

        method.Add(segs.Length > 1 ? "inactive-ancestor (set every ancestor active)" : "inactive-self (set the object active)");
        // Battle scene / arena: start it (BattleScene.StartBattle is public), then the BATTLE START event of the enemy's own Control FSM if it has one.
        var bi = Array.FindIndex(segs, x => x.StartsWith("Battle Scene", StringComparison.OrdinalIgnoreCase));
        if (bi >= 0) {
            steps.Add(new JsonObject { ["command"] = "reflect/call", ["name"] = "BattleScene.StartBattle", ["args"] = new JsonObject { ["go"] = string.Join('/', segs.Take(bi + 1)), ["scene"] = best.scene, ["component"] = "BattleScene", ["member"] = "StartBattle", ["args"] = new JsonArray() }, ["optional"] = true });
            method.Add("battle-scene start");
        }

        var fsms = (best.ent["fsms"] as JsonArray ?? []).Select(f => Str(f) ?? (f as JsonObject)?["name"]?.ToString() ?? "").ToList();
        if (bi >= 0 && fsms.Contains("Control")) {
            steps.Add(new JsonObject { ["command"] = "fsm/send", ["name"] = "BATTLE START to " + segs[^1], ["args"] = new JsonObject { ["path"] = path, ["fsm"] = "Control", ["event"] = "BATTLE START" }, ["optional"] = true });
            method.Add("fsm BATTLE START");
        }

        steps.Add(new JsonObject { ["sleepMs"] = 1000 });
        var act = new JsonObject {
            ["scene"] = best.scene, ["gate"] = best.gate, ["entity"] = Str(best.ent["name"]), ["path"] = path, ["method"] = string.Join(" + ", method), ["confidence"] = "unverified (census path evidence only)",
            ["steps"] = steps
        };
        return (act, $"never active in the census ({s.Ents.Count} inactive/pooled/dead entities); activation recipe from census path evidence at {best.scene}: {string.Join(" + ", method)} (unverified: needs a live session)");
    }
}
