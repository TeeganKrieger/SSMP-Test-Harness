using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// "dyingPhase" scenario step (boss-defeat-shared, after the killing hit): a hasSpecialDeath boss at hp&lt;=0 plays its death through its Control FSM. Every extra ZERO HP makes
/// it go 'Death Hit' -> 'Death Hit' again (restarting the death state), so hitting it every second can itself keep it from dying. This phase therefore
///  1. waits waitMs WITHOUT hitting for the boss to be dead / gone / in a defeat state,
///  2. then sends single hits, at least gapMs apart, never while the boss is invincible, and not in a poll where its Control state changed since the previous look
///     (it is progressing), at most maxHits (a boss that really ignores ZERO HP in a state, e.g. savagebeastfly in 'Charge', still gets a late hit),
///  3. logs the Control state sequence (state, seconds, hp, invincible) and every hit, so the report shows progress or a loop, plus how long the boss was invincible;
///  3b. finisher=true: no wait window, one hit every gapMs from hp&lt;=0 until the end signal (endStates / endFsm 'Fsm=State'): bosses whose kill hit must land in a state window (belleater);
///  4. MULTI-STAGE bosses (s25 Trobbio: hp&lt;=0 -> 'Death Fling ... Faked Death' (invincible) -> 'Phase Roar' -> fights on, vulnerable, hp still &lt;=0): once the boss has been through
///     invincible dying states and then sits VULNERABLE in a state it never showed during that sequence, it has left the death sequence and fights again: it gets hit
///     again ("hit-resumed", gap respected, at most 2 x maxHits), independent of the no-hit window. The hit is a normal damage hit, never an hp write.
/// It never fails by itself: the death wait that follows is the verdict. Observes the scene host's real object (on), hits through hitOn (the killer).
/// </summary>
public static class DyingPhase {
    public sealed record Look(bool Done, bool Dying, bool Invincible, string? State, double? Hp = null);

    /// <summary>wait | hit | skip-invincible | skip-changed | done | end.</summary>
    public static string Decide(Look now, string? previousState, bool firstLook, double sinceStartMs, double? sinceLastHitMs, int hits, int maxHits, int waitMs, int gapMs, ISet<string>? deathStates = null, int resumedHits = 0, bool finisher = false) {
        if (now.Done) return "done";
        // FINISHER (s26 belleater): at hp<=0 the boss needs ONE more hit that arrives inside a state window (Head Control 'Appear 3' .. 'Disappear 2': Death Control Can Die -> Killable -> 'Death Hit V2'),
        // extra hits outside it do nothing (Death Control falls back to 'Can Die'). So no wait window and no "state changed" hold-back: a single hit every gapMs until the end signal, never while invincible.
        if (finisher) {
            if (sinceStartMs >= waitMs + (maxHits + 1.0) * gapMs) return "end";
            if (!now.Dying || hits >= maxHits || (sinceLastHitMs != null && sinceLastHitMs < gapMs)) return "wait";
            return now.Invincible ? "skip-invincible" : "hit";
        }
        if (IsResumed(now, deathStates) && resumedHits < maxHits * 2 && (sinceLastHitMs == null || sinceLastHitMs >= gapMs)) return "hit-resumed";
        if (sinceStartMs >= waitMs + (maxHits + 1.0) * gapMs) return "end";
        if (sinceStartMs < waitMs) return "wait";
        if (hits >= maxHits) return "wait";
        if (sinceLastHitMs != null && sinceLastHitMs < gapMs) return "wait";
        if (!now.Dying) return "wait";
        if (now.Invincible) return "skip-invincible";
        if (!firstLook && !string.Equals(previousState, now.State, StringComparison.Ordinal)) return "skip-changed";
        return "hit";
    }

    /// <summary>Dying (hp&lt;=0, not dead), vulnerable, and in a state that never appeared in the invincible death sequence seen so far (which must not be empty).</summary>
    public static bool IsResumed(Look now, ISet<string>? deathStates) =>
        deathStates is { Count: > 0 } && now.Dying && !now.Invincible && !string.IsNullOrEmpty(now.State) && !deathStates.Contains(now.State);

    /// <summary>"Fsm Name=State" end signals: some live entity's FSM (fsmStates by FSM name) is in that state (belleater: 'Death Control=Death Hit V2').</summary>
    public static bool FsmEnd(JsonObject e, IEnumerable<string> endFsm) {
        foreach (var spec in endFsm) {
            var i = spec.IndexOf('=');
            if (i <= 0) continue;
            if ((string?) (e["fsmStates"] as JsonObject)?[spec[..i]] == spec[(i + 1)..]) return true;
        }

        return false;
    }

    /// <summary>
    /// The entities command only reports the entity's BRAIN FSMs (Control, Behaviour ...); helper FSMs such as belleater's 'Death Control' are left out (s27: the end signal
    /// 'Death Control=Death Hit V2' could never be seen, the finisher ran on, and the unstick sent DEATH). The FSMs named in endFsm ('Fsm=State') are therefore read with fsm/list
    /// on each live entity's own object and added to its fsmStates (when the entity does not report that FSM name itself). Errors leave the entities as they are.
    /// </summary>
    public static async Task<JsonArray> WithEndFsms(IHarnessBackend b, string instance, JsonArray ents, IReadOnlyCollection<string>? endFsm) {
        var wanted = (endFsm ?? []).Select(sp => sp.IndexOf('=') is var i and > 0 ? sp[..i] : "").Where(n => n.Length > 0 && n != "__none__").ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return ents;
        foreach (var e in ents.OfType<JsonObject>()) {
            if ((bool?) e["isDead"] == true || (string?) e["path"] is not { Length: > 0 } path) continue;
            var states = e["fsmStates"] as JsonObject ?? new JsonObject();
            var need = wanted.Where(n => !states.ContainsKey(n)).ToList();
            if (need.Count == 0) continue;
            try {
                var r = await Hx.Call(b, instance, "fsm/list", new JsonObject { ["path"] = path, ["includeInactive"] = true }, 20000);
                foreach (var f in (r["result"]?["fsms"] as JsonArray ?? []).OfType<JsonObject>()) {
                    var n = (string?) f["fsmName"] ?? "";
                    if (need.Contains(n) && (string?) f["path"] == path && !states.ContainsKey(n)) states[n] = (string?) f["activeState"] ?? "";
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) { }
            e["fsmStates"] = states;
        }

        return ents;
    }

    private static Look LookOf(JsonArray ents, ISet<string> endStates, IReadOnlyCollection<string>? endFsm = null) {
        var live = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true).ToList();
        if (live.Count == 0) return new Look(true, false, false, null);
        var main = live.OrderBy(e => EntityPick.Key(e)).ThenByDescending(e => Hx.Num(e["initHp"]) ?? 0).First();
        var st = (string?) main["controlState"];
        var done = live.Any(e => endStates.Contains((string?) e["controlState"] ?? "\0") || (endFsm != null && FsmEnd(e, endFsm)));
        return new Look(done, (bool?) main["dying"] == true, live.Any(e => (bool?) e["invincible"] == true && (bool?) e["active"] != false), st, Hx.Num(main["hp"]));
    }

    public static async Task<JsonObject> Run(IHarnessBackend b, string observeOn, string hitOn, string bossName, JsonNode? amount, int waitMs, int gapMs, int maxHits, ISet<string> endStates, Action<string> log, CancellationToken ct, bool finisher = false, IReadOnlyCollection<string>? endFsm = null, Func<Task<bool>>? externalDone = null) {
        var hits = new JsonArray();
        var states = new List<string>();
        async Task<JsonArray> Ents() => await WithEndFsms(b, observeOn, (await Hx.Call(b, observeOn, "entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = false }, 20000))["result"]?["entities"] as JsonArray ?? [], endFsm);
        var started = DateTime.UtcNow;
        DateTime? lastHit = null;
        string? prev = null;
        var first = true;
        var prevInvincible = false;
        var skips = 0;
        string outcome;
        var deathStates = new HashSet<string>(StringComparer.Ordinal);
        var resumedHits = 0;
        double invincibleMs = 0, observedMs = 0, lastT = 0;
        while (true) {
            var look = LookOf(await Ents(), endStates, endFsm);
            // External defeat signal (scene end FSM, defeat flag; DefeatGuard): the boss is defeated, nothing may hit it any more.
            if (!look.Done && externalDone != null && await externalDone()) look = look with { Done = true };
            var t = (DateTime.UtcNow - started).TotalMilliseconds;
            if (!first) { observedMs += t - lastT; if (prevInvincible) invincibleMs += t - lastT; }
            lastT = t;
            prevInvincible = look.Invincible;
            if (first || look.State != prev) {
                states.Add($"{look.State ?? "(dead/gone)"}@{t / 1000:0.0}s");
                log($"control state: {look.State ?? "(dead/gone)"} at {t / 1000:0.0} s (hp={look.Hp?.ToString("0.#") ?? "?"} dying={look.Dying} invincible={look.Invincible})");
            }

            var d = Decide(look, prev, first, t, lastHit == null ? null : (DateTime.UtcNow - lastHit.Value).TotalMilliseconds, hits.Count - resumedHits, maxHits, waitMs, gapMs, deathStates, resumedHits, finisher);
            if (look.Dying && look.Invincible && !string.IsNullOrEmpty(look.State)) deathStates.Add(look.State!);
            if (d is "done" or "end" || ct.IsCancellationRequested) { outcome = d; break; }
            if (d is "hit" or "hit-resumed") {
                if (d == "hit-resumed") { resumedHits++; log($"boss left its death sequence (state '{look.State}' was not part of it) and is vulnerable at hp {look.Hp?.ToString("0.#")}: it fights on (multi-stage), hit again"); }
                var r = await Hx.Call(b, hitOn, "entities/damage", new JsonObject { ["name"] = bossName, ["amount"] = amount?.DeepClone(), ["ignoreInvulnerable"] = true, ["ignoreBlock"] = true, ["method"] = "hit" }, 20000);
                lastHit = DateTime.UtcNow;
                hits.Add(new JsonObject { ["atMs"] = (int) t, ["state"] = look.State, ["hp"] = look.Hp, ["resumed"] = d == "hit-resumed", ["ok"] = (bool?) r["ok"] == true });
                log($"single hit #{hits.Count} on {hitOn} at {t / 1000:0.0} s in state '{look.State}'{((bool?) r["ok"] == true ? "" : " (failed: " + r["error"]?["message"] + ")")}");
            } else if (d.StartsWith("skip", StringComparison.Ordinal)) {
                skips++;
                if (skips <= 3) log($"hit held back at {t / 1000:0.0} s: {(d == "skip-invincible" ? "boss is invincible" : "Control state changed since the last look (it is progressing)")}");
            }

            prev = look.State;
            first = false;
            await Task.Delay(500, ct);
        }

        var summary = $"{outcome}: {hits.Count} hit(s) ({resumedHits} after the boss resumed fighting), {skips} held back, invincible {invincibleMs / 1000:0.0} of {observedMs / 1000:0.0} s observed; control sequence: {string.Join(" > ", states)}";
        log(summary);
        return new JsonObject { ["outcome"] = outcome, ["hits"] = hits, ["states"] = new JsonArray(states.Select(s => (JsonNode?) JsonValue.Create(s)).ToArray()), ["summary"] = summary };
    }
}
