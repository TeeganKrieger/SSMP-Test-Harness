using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Generic "engage the boss fight" step (scenario step {"do":"engage"}, used by flows/boss-start.json). Loading an arena does not always start
/// the fight (the boss stays invincible, Control FSM idle): an arrival trigger or an FSM event the game normally sends never came. This step
/// tries, in order, until the boss is ENGAGED (some live boss entity has fightActive=true, or it was invincible and no longer is):
///  0. already engaged (the game / a recipe did it): nothing to do;
///  A. walk: teleport the hero into the trigger colliders of the battle scene / boss objects (go/find: Battle Scene, Boss Scene, *Trigger*,
///     *Encounter*, nearest to the boss first), then next to the boss, waiting after each;
///  B. FSM events: read the boss's and battle scene's FSMs (fsm/list: active state + its transitions + global events, never guessed), send the
///     transitions that look like a fight start (BATTLE START, START, WAKE, ENCOUNTER, ...; never END/DIE/QUIT/RESET...) one at a time, best
///     first, re-reading the FSMs after each (a changed state exposes new events), up to a few rounds;
///  C. verify with the entities command and print the evidence of every attempt.
/// When A or B succeeds a recipe recipes/&lt;bossId&gt;.json (override dir, "auto": true) is written with the effective steps, so the next start is
/// deterministic (recipes run after scene/load and via the boss-start `recipe` step). Hand-written recipes are never overwritten.
/// </summary>
public static class Engage {
    private static readonly Regex Preferred = new(
        @"^(BATTLE START|BOSS START|FIGHT START|START FIGHT|START BATTLE|BATTLE BEGIN|BOSS ENCOUNTER|BATTLE ENCOUNTER|ENCOUNTER|BEGIN|START|WAKE|WAKE UP|AWAKEN|ACTIVATE|APPEAR|ROAR|TRIGGER|HERO ENTER|PLAYER ENTER|TRIGGER ENTER|ENTER|FIGHT|BATTLE|BOSS)$",
        RegexOptions.IgnoreCase);

    private static readonly Regex Loose = new(@"START|WAKE|AWAKE|ENCOUNTER|ACTIVATE|APPEAR|BEGIN|FIGHT|BATTLE|ROAR|INTRO", RegexOptions.IgnoreCase);

    private static readonly Regex Denied = new(
        @"\b(END|ENDED|DEAD|DIE|DIED|DEATH|QUIT|DEFEAT\w*|RESET|CANCEL|STOP|FINISH\w*|LEAVE|EXIT|CLOSE|HIDE|SLEEP|DESPAWN|SKIP|RETURN|RESPAWN|DISABLE|DEACTIVATE|OFF|FALL|STUN\w*|STAGGER\w*|BREAK|LAND|CLEARED|COMPLETE\w*|DESTROY\w*|KILL\w*|RESTART|REFIGHT)\b",
        RegexOptions.IgnoreCase);

    public sealed record Candidate(string Path, string Fsm, string State, string Event, int Score);

    /// <summary>Events worth sending, from fsm/list result.fsms (active FSMs only; transitions of the active state plus global events). Best first.</summary>
    public static List<Candidate> Candidates(JsonArray fsms, string? bossName, ISet<string>? tried = null) {
        var list = new List<Candidate>();
        foreach (var f in fsms.OfType<JsonObject>()) {
            if ((bool?) f["active"] == false || (bool?) f["enabled"] == false) continue;
            var path = (string?) f["path"] ?? "";
            var fsm = (string?) f["fsmName"] ?? "";
            var state = (string?) f["activeState"] ?? "";
            var events = new List<string>();
            foreach (var key in new[] { "transitions", "globalEvents" })
                foreach (var t in f[key] as JsonArray ?? []) if ((string?) t is { } line) events.Add(line.Split(" -> ")[0].Trim());
            foreach (var ev in events.Distinct(StringComparer.OrdinalIgnoreCase)) {
                if (ev.Length == 0 || ev == "FINISHED" || Denied.IsMatch(ev)) continue;
                var score = Preferred.IsMatch(ev) ? 100 - Array.FindIndex(PreferredOrder, x => x.Equals(ev, StringComparison.OrdinalIgnoreCase)) : Loose.IsMatch(ev) ? 20 : 0;
                if (score <= 0) continue;
                if (bossName != null && path.Contains(bossName, StringComparison.OrdinalIgnoreCase)) score += 15;
                if (path.Contains("Boss Scene", StringComparison.OrdinalIgnoreCase) || path.Contains("Battle Scene", StringComparison.OrdinalIgnoreCase)) score += 8;
                if (string.Equals(fsm, "Control", StringComparison.OrdinalIgnoreCase)) score += 5;
                if (tried != null && tried.Contains($"{path}|{fsm}|{state}|{ev}")) continue;
                list.Add(new Candidate(path, fsm, state, ev, score));
            }
        }

        return list.OrderByDescending(c => c.Score).ThenBy(c => c.Path, StringComparer.Ordinal).ToList();
    }

    private static readonly string[] PreferredOrder = [
        "BATTLE START", "BOSS START", "FIGHT START", "START FIGHT", "START BATTLE", "BATTLE BEGIN", "BOSS ENCOUNTER", "BATTLE ENCOUNTER", "ENCOUNTER", "BEGIN", "START",
        "WAKE", "WAKE UP", "AWAKEN", "ACTIVATE", "APPEAR", "ROAR", "TRIGGER", "HERO ENTER", "PLAYER ENTER", "TRIGGER ENTER", "ENTER", "FIGHT", "BATTLE", "BOSS"
    ];

    /// <summary>Boss id for the recipe file name: bosses.json entry whose bossEntityName equals the name, else a sanitised lower-case name.</summary>
    public static string RecipeId(string? bossId, string bossName) {
        if (!string.IsNullOrWhiteSpace(bossId)) return bossId!;
        foreach (var id in Recipes.BossIdsByEntityName(bossName)) return id;
        return Regex.Replace(bossName.ToLowerInvariant(), @"[^a-z0-9]+", "");
    }

    public static JsonObject BuildRecipe(string id, string bossName, string method, IEnumerable<JsonObject> steps) => new() {
        ["description"] = $"AUTO-GENERATED by the engage step ({DateTime.UtcNow:yyyy-MM-dd}): {bossName} stayed invincible after loading the arena; this makes the fight start ({method}). Edit freely; remove \"auto\" to keep it from being regenerated.",
        ["boss"] = id, ["auto"] = true, ["settleMs"] = 500,
        ["steps"] = new JsonArray(new[] { new JsonObject { ["command"] = "wait/until", ["name"] = "hero controllable", ["args"] = new JsonObject { ["hero"] = "controllable", ["timeoutMs"] = 30000 }, ["optional"] = true } }
            .Concat(steps.Select(s => (JsonObject) s.DeepClone())).Cast<JsonNode?>().ToArray())
    };

    /// <summary>
    /// Writes the recipe unless a hand-written or "verified" one exists in the override OR the shipped dir (an override copy of a shipped hand-written recipe would
    /// shadow it with a worse generated one: s24 forebrothers/sistersplinter). An older AUTO recipe that is replaced is kept next to the new one as NAME.json.prev-TIMESTAMP,
    /// so a regenerated recipe that works worse can be put back (`"verified": true` in a recipe protects it for good).
    /// </summary>
    public static string WriteRecipe(string id, JsonObject recipe) {
        var all = Recipes.LoadAll();
        var dir = Overrides.Dir("recipes");
        foreach (var r in all.Where(r => string.Equals(r.Name, id, StringComparison.OrdinalIgnoreCase)))
            if ((bool?) r.Doc["auto"] != true || (bool?) r.Doc["verified"] == true) return $"recipe {id} exists ({r.Origin}, {((bool?) r.Doc["verified"] == true ? "verified" : "hand-written")}): not overwritten";
        // LoadAll lets an override shadow the shipped file: look at the shipped copies too.
        foreach (var sd in Recipes.ShippedDirs().Where(d => !string.IsNullOrEmpty(d))) {
            var sp = Path.Combine(sd!, id + ".json");
            if (!File.Exists(sp) || Path.GetFullPath(sp).StartsWith(Path.GetFullPath(dir), StringComparison.Ordinal)) continue;
            try {
                if (JsonNode.Parse(File.ReadAllText(sp), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject sdoc
                    && ((bool?) sdoc["auto"] != true || (bool?) sdoc["verified"] == true)) return $"recipe {id} exists (shipped {sp}, {((bool?) sdoc["verified"] == true ? "verified" : "hand-written")}): not overwritten";
            } catch (Exception e) when (e is System.Text.Json.JsonException or IOException) { }
        }

        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, id + ".json");
        var kept = "";
        if (File.Exists(path)) {
            var prev = $"{path}.prev-{DateTime.UtcNow:yyyyMMddTHHmmss}";
            File.Copy(path, prev, true);
            kept = $"; the replaced auto recipe is kept as {prev}";
        }

        Hx.WriteAtomic(path, recipe.ToJsonString(Json.Pretty));
        return $"recipe written: {path} (boss {id}); `harness recipes export` copies it into the repo{kept}";
    }

    /// <summary>
    /// Engaged = an ACTIVE (not SSMP's inactive twin) live boss entity that is no longer invincible and either reports fightActive or was invincible
    /// before. fightActive=true alone is NOT enough: Moss Mother 'Return Ready', Gurr and Savage Beastfly report fightActive while still invincible/waiting.
    /// An entity that does not report invincible at all falls back to fightActive.
    /// </summary>
    public static bool IsEngaged(JsonObject e, bool? wasInvincible, JsonObject? baseline = null) {
        if ((bool?) e["active"] == false || (bool?) e["isDead"] == true) return false;
        var inv = (bool?) e["invincible"];
        if (inv == true) {
            // Temporary invincibility (Skull Tyrant while the hero is above it) does not mean the fight has not started: accept it when some brain FSM
            // (any name: Control, Behaviour, ...) LEFT the state it had before our attempts and now sits in a non-idle state.
            return baseline != null && (bool?) e["fightActive"] == true && FsmStateChanged(e, baseline);
        }

        if ((bool?) e["fightActive"] == true || (wasInvincible == true && inv == false)) return true;
        // Not invincible, not obviously active: the boss's hp or an FSM state changed against the baseline (fight running under another FSM name).
        return baseline != null && ((FsmStateChanged(e, baseline) && (bool?) e["fightActive"] != false) || HpChanged(e, baseline));
    }

    /// <summary>
    /// The instance the fight must be judged on: the scene host (its game runs the real boss; the other game only holds the inactive Clone). The first game stays the choice
    /// when it is the scene host, when the other one is not known to be, or when neither is known (s27: with the other game as scene host the engage check on the first
    /// game reported a false "not engaged", e.g. savagebeastfly-marrow, skulltyrant with a client killer).
    /// </summary>
    public static string PickSceneHost(string on, string? other, bool? onIsSceneHost, bool? otherIsSceneHost) =>
        string.IsNullOrEmpty(other) || onIsSceneHost == true ? on : otherIsSceneHost == true ? other : on;

    private static bool HpChanged(JsonObject e, JsonObject baseline) {
        var a = Hx.Num(e["hp"]); var b = Hx.Num(baseline["hp"]);
        return a != null && b != null && Math.Abs(a.Value - b.Value) > 0.01;
    }

    /// <summary>Some brain FSM now has a different active state than in the baseline snapshot of the entity.</summary>
    private static bool FsmStateChanged(JsonObject e, JsonObject baseline) {
        // fsmStatesByPath ("path [fsm]") tells two FSMs of the same name apart; older plugins only have fsmStates (by FSM name).
        var key = e["fsmStatesByPath"] is JsonObject && baseline["fsmStatesByPath"] is JsonObject ? "fsmStatesByPath" : "fsmStates";
        if (e[key] is not JsonObject now || baseline[key] is not JsonObject before) return false;
        foreach (var (name, v) in now) if (before[name] is { } was && (string?) was != (string?) v) return true;
        return false;
    }

    private static readonly Regex Waiting = new("^(|dormant|init|idle|inactive|sleep|asleep|set hp|pause)$", RegexOptions.IgnoreCase);

    /// <summary>"path [fsm] state" of an active "...Control" FSM on the object called like the boss that has left its waiting state; null when there is none.</summary>
    internal static string? RunningControl(JsonArray? fsms, string bossName) {
        foreach (var f in (fsms ?? []).OfType<JsonObject>()) {
            var path = (string?) f["path"] ?? "";
            var fsm = (string?) f["fsmName"] ?? "";
            var state = (string?) f["activeState"] ?? "";
            if (!SSMPTestHarness.Shared.EntityLive.SameName(path[(path.LastIndexOf('/') + 1)..], bossName)) continue;
            if ((bool?) f["active"] == false || (bool?) f["enabled"] == false || !fsm.EndsWith("Control", StringComparison.OrdinalIgnoreCase) || Waiting.IsMatch(state)) continue;
            return $"{path} [{fsm}] {state}";
        }

        return null;
    }

    private sealed class Ctx(IHarnessBackend b, string inst, string bossName, List<string> log) {
        public JsonObject? BaselineEnt;
        public async Task<JsonObject> Call(string cmd, JsonObject? args, int timeoutMs = 20000) => await Hx.Call(b, inst, cmd, args, timeoutMs);

        /// <summary>(engaged, summary) from the entities command.</summary>
        public async Task<(bool engaged, string summary)> Probe(bool? wasInvincible) {
            var r = await Call("entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = true });
            var ents = (r["result"]?["entities"] as JsonArray ?? []).OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true).ToList();
            if (ents.Count == 0) return (false, "no live entity named '" + bossName + "'");
            var engaged = ents.Any(e => IsEngaged(e, wasInvincible, BaselineEnt));
            return (engaged, string.Join("; ", ents.Select(e => $"{e["name"]} hp={e["hp"]} invincible={e["invincible"]} fightActive={e["fightActive"] ?? "?"} control={e["controlState"] ?? "?"} fsms={e["fsmStates"]?.ToJsonString() ?? "?"} active={e["active"]}")));
        }

        public async Task<(bool? invincible, JsonObject? first)> Baseline() {
            var r = await Call("entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = true });
            var live = (r["result"]?["entities"] as JsonArray ?? []).OfType<JsonObject>().Where(x => (bool?) x["isDead"] != true).ToList();
            var e = live.FirstOrDefault(x => (bool?) x["active"] != false) ?? live.FirstOrDefault(); // active entity first, the inactive twin only as discovery fallback
            BaselineEnt = e?.DeepClone() as JsonObject;
            return ((bool?) e?["invincible"], e);
        }

        public async Task<JsonArray> Fsms(string match) {
            var r = await Call("fsm/list", new JsonObject { ["match"] = match, ["includeInactive"] = false });
            return r["result"]?["fsms"] as JsonArray ?? [];
        }

        public void Say(string line) => log.Add(line);
    }

    /// <summary>Runs the engage procedure. Result: engaged, method, lines (evidence), recipe (message), attempts.</summary>
    public static async Task<JsonObject> Run(IHarnessBackend backend, string instance, string bossName, string? bossId, string? battleScene, int budgetMs, bool writeRecipe, bool walk, bool events, CancellationToken ct, int? graceMs = null) {
        var log = new List<string>();
        var c = new Ctx(backend, instance, bossName, log);
        var started = DateTime.UtcNow;
        bool Over() => (DateTime.UtcNow - started).TotalMilliseconds > budgetMs;
        var (wasInv, baseEnt) = await c.Baseline();
        if (baseEnt == null) {
            // a boss without a health object of its name: judged by its own Control FSMs instead
            var until = DateTime.UtcNow.AddMilliseconds(graceMs ?? 5000);
            while (!ct.IsCancellationRequested) {
                var r = await c.Call("fsm/list", new JsonObject { ["name"] = bossName });
                if (RunningControl(r["result"]?["fsms"] as JsonArray, bossName) is { } running) {
                    c.Say($"no boss entity named '{bossName}', but its FSM shows the fight running: {running}");
                    return Result(true, "fsm", log, null, 0);
                }

                if (DateTime.UtcNow >= until) break;
                await Task.Delay(500, ct);
            }

            c.Say($"no boss entity named '{bossName}' (loaded? scene host? check `entities`); nothing to engage");
            return Result(false, "none", log, null, 0);
        }

        c.Say($"before: {baseEnt["name"]} hp={baseEnt["hp"]} invincible={baseEnt["invincible"]} fightActive={baseEnt["fightActive"] ?? "?"} control={baseEnt["controlState"] ?? "?"} active={baseEnt["active"]} at ({baseEnt["position"]?["x"]},{baseEnt["position"]?["y"]})");
        var (ok, sum) = await c.Probe(wasInv);
        if (ok) {
            c.Say("already engaged (the game or a recipe started it): " + sum);
            return Result(true, "natural", log, null, 0);
        }

        // GRACE: a recipe / the game's own trigger acts a moment AFTER the step before (the walk-in), and a boss that is only TEMPORARILY invincible (Lace 1 'Counter Stance'
        // with fightActive=true) is not "engaged" by the first snapshot alone (IsEngaged needs a state change against the baseline). s25: lace1 was fighting (Counter Stance, hp 438)
        // when this step started, the first probe said "not engaged", the walk repeated and the working recipe was REPLACED by a regenerated one. Poll first; only a boss that is
        // still idle after the grace period means the recipe (if any) really failed, and only then is anything walked/sent/regenerated.
        var recipeExists = Recipes.LoadAll().Any(r => string.Equals(r.Name, RecipeId(bossId, bossName), StringComparison.OrdinalIgnoreCase));
        var grace = graceMs ?? (recipeExists ? 5000 : 1500);
        var graceStart = DateTime.UtcNow;
        while ((DateTime.UtcNow - graceStart).TotalMilliseconds < grace && !ct.IsCancellationRequested) {
            await Task.Delay(Math.Min(500, grace), ct);
            (ok, sum) = await c.Probe(wasInv);
            if (ok) {
                c.Say($"engaged {(DateTime.UtcNow - graceStart).TotalSeconds:0.0} s after the step started (recipe/game trigger took effect; nothing walked or regenerated, existing recipe kept): " + sum);
                return Result(true, "natural", log, null, 0);
            }
        }

        if (grace > 0) c.Say($"still not engaged after {grace / 1000.0:0.#} s grace{(recipeExists ? " (a recipe for this boss exists and did NOT lead to an engaged fight)" : "")}: {sum}");
        var attempts = 0;
        var effective = new List<JsonObject>();
        var bx = (double?) baseEnt["position"]?["x"] ?? 0;
        var by = (double?) baseEnt["position"]?["y"] ?? 0;
        var bossRx = Regex.Escape(bossName);
        var scenePattern = string.IsNullOrWhiteSpace(battleScene) ? "Battle Scene|Boss Scene" : battleScene!;

        // A. walk into the triggers ------------------------------------------------------------------------------------------
        if (walk) {
            var targets = new List<(string what, double x, double y)>();
            foreach (var q in new[] { "*Battle Scene*", "*Boss Scene*", "*Trigger*", "*Encounter*", "*Boss*" }) {
                var r = await c.Call("go/find", new JsonObject { ["path"] = q, ["includeInactive"] = false, ["limit"] = 80 });
                foreach (var m in (r["result"]?["matches"] as JsonArray ?? []).OfType<JsonObject>()) {
                    foreach (var t in (m["triggers"] as JsonArray ?? []).OfType<JsonObject>()) {
                        if ((bool?) t["enabled"] == false) continue;
                        var x = (double?) t["center"]?["x"] ?? 0;
                        var y = (double?) t["center"]?["y"] ?? 0;
                        if (Math.Abs(x - bx) > 120 || Math.Abs(y - by) > 80) continue; // another room's trigger
                        if (!targets.Any(g => Math.Abs(g.x - x) < 1 && Math.Abs(g.y - y) < 1)) targets.Add(((string?) m["path"] + " (" + (string?) t["type"] + ")", x, y));
                    }
                }
            }

            targets = targets.OrderBy(t => Math.Abs(t.x - bx) + Math.Abs(t.y - by)).Take(5).ToList();
            targets.Add(("next to the boss", bx - 6, by));
            c.Say($"walk: {targets.Count} target(s): " + string.Join(" | ", targets.Select(t => $"{t.what} @({t.x:0.#},{t.y:0.#})")));
            foreach (var (what, x, y) in targets) {
                if (Over() || ct.IsCancellationRequested) break;
                attempts++;
                var set = new JsonObject { ["x"] = Math.Round(x, 2), ["y"] = Math.Round(y + 1, 2), ["snapToFloor"] = true };
                var sr = await c.Call("hero/set", set);
                var go = new JsonObject { ["dx"] = x < bx ? 2 : -2, ["failIfNotReached"] = false };
                await c.Call("hero/goto", go, 15000);
                await Task.Delay(1500, ct);
                (ok, sum) = await c.Probe(wasInv);
                c.Say($"walk to {what} ({(((bool?) sr["ok"]) == true ? "hero placed" : "hero/set failed: " + sr["error"]?["message"])}): engaged={ok} [{sum}]");
                if (ok) {
                    effective.Add(new JsonObject { ["command"] = "hero/set", ["name"] = "walk into " + what, ["args"] = set, ["optional"] = true });
                    effective.Add(new JsonObject { ["command"] = "hero/goto", ["args"] = go, ["timeoutMs"] = 15000, ["optional"] = true });
                    return await Finish(true, "walk: " + what);
                }
            }
        }

        // B. FSM events ------------------------------------------------------------------------------------------------------
        if (events) {
            var tried = new HashSet<string>();
            var match = $"{scenePattern}|{bossRx}";
            var before = await c.Fsms(match);
            c.Say($"fsms: {before.Count} active FSM(s) matching /{match}/");
            foreach (var f in before.OfType<JsonObject>().Take(40)) c.Say($"  {f["path"]} [{f["fsmName"]}] {f["activeState"]}: {string.Join(", ", (f["transitions"] as JsonArray ?? []).Select(t => (string?) t))}{((f["globalEvents"] as JsonArray) is { Count: > 0 } g ? " | global: " + string.Join(", ", g.Select(t => (string?) t)) : "")}");
            for (var round = 1; round <= 4 && !Over() && !ct.IsCancellationRequested; round++) {
                var fsms = round == 1 ? before : await c.Fsms(match);
                var cands = Candidates(fsms, bossName, tried).Take(6).ToList();
                if (cands.Count == 0) { c.Say($"round {round}: no further start-like events in the FSMs' current states"); break; }
                var changedAny = false;
                foreach (var cand in cands) {
                    if (Over() || ct.IsCancellationRequested) break;
                    tried.Add($"{cand.Path}|{cand.Fsm}|{cand.State}|{cand.Event}");
                    attempts++;
                    var args = new JsonObject { ["path"] = cand.Path, ["fsm"] = cand.Fsm, ["event"] = cand.Event };
                    var sr = await c.Call("fsm/send", args);
                    await Task.Delay(1200, ct);
                    var now = await c.Fsms(match);
                    var after = now.OfType<JsonObject>().FirstOrDefault(f => (string?) f["path"] == cand.Path && (string?) f["fsmName"] == cand.Fsm);
                    var newState = (string?) after?["activeState"] ?? "?";
                    var changed = newState != cand.State;
                    changedAny |= changed;
                    (ok, sum) = await c.Probe(wasInv);
                    c.Say($"round {round}: send '{cand.Event}' to {cand.Path} [{cand.Fsm}] ({cand.State} -> {newState}{(changed ? "" : ", no state change")}{(((bool?) sr["ok"]) == true ? "" : ", send failed: " + sr["error"]?["message"])}): engaged={ok} [{sum}]");
                    if (changed || ok) effective.Add(new JsonObject { ["command"] = "fsm/send", ["name"] = $"{cand.Event} ({cand.State} -> {newState})", ["args"] = args, ["optional"] = true });
                    if (ok) return await Finish(true, $"fsm event '{cand.Event}' on {cand.Path} [{cand.Fsm}]");
                }

                if (!changedAny && round > 1) break;
            }
        }

        c.Say($"NOT engaged after {attempts} attempt(s) in {(DateTime.UtcNow - started).TotalSeconds:0} s: boss still invincible/idle. Inspect `harness call {instance} fsm/list '{{\"match\":\"{scenePattern}|{bossRx}\",\"states\":true}}'` and `go/find`, then write a recipe by hand (README: Recipes).");
        return Result(false, "none", log, null, attempts);

        async Task<JsonObject> Finish(bool engaged, string method) {
            c.Say("ENGAGED via " + method);
            string? rec = null;
            if (writeRecipe) {
                try {
                    var id = RecipeId(bossId, bossName);
                    rec = WriteRecipe(id, BuildRecipe(id, bossName, method, effective));
                    c.Say(rec);
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    c.Say("recipe NOT written: " + e.Message);
                }
            }

            return Result(engaged, method, log, rec, attempts);
        }
    }

    private static JsonObject Result(bool engaged, string method, List<string> lines, string? recipe, int attempts) => new() {
        ["engaged"] = engaged, ["method"] = method, ["attempts"] = attempts, ["recipe"] = recipe,
        ["lines"] = new JsonArray(lines.Select(l => (JsonNode) JsonValue.Create(l)!).ToArray())
    };
}
