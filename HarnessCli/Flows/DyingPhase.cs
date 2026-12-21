using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// "dyingPhase" scenario step (boss-defeat-shared, after the killing hit): a hasSpecialDeath boss at hp&lt;=0 plays its death through its Control FSM. Every extra ZERO HP makes
/// it go 'Death Hit' -> 'Death Hit' again (restarting the death state), so hitting it every second can itself keep it from dying. This phase therefore
///  1. waits waitMs WITHOUT hitting for the boss to be dead / gone / in a defeat state,
///  2. then sends single hits, at least gapMs apart, never while the boss is invincible, and not in a poll where its Control state changed since the previous look
///     (it is progressing), at most maxHits (a boss that really ignores ZERO HP in a state, e.g. savagebeastfly in 'Charge', still gets a late hit),
///  3. logs the Control state sequence (state, seconds) and every hit, so the report shows progress or a loop.
/// It never fails by itself: the death wait that follows is the verdict. Observes the scene host's real object (on), hits through hitOn (the killer).
/// </summary>
public static class DyingPhase {
    public sealed record Look(bool Done, bool Dying, bool Invincible, string? State);

    /// <summary>wait | hit | skip-invincible | skip-changed | done | end.</summary>
    public static string Decide(Look now, string? previousState, bool firstLook, double sinceStartMs, double? sinceLastHitMs, int hits, int maxHits, int waitMs, int gapMs) {
        if (now.Done) return "done";
        if (sinceStartMs >= waitMs + (maxHits + 1.0) * gapMs) return "end";
        if (sinceStartMs < waitMs) return "wait";
        if (hits >= maxHits) return "wait";
        if (sinceLastHitMs != null && sinceLastHitMs < gapMs) return "wait";
        if (!now.Dying) return "wait";
        if (now.Invincible) return "skip-invincible";
        if (!firstLook && !string.Equals(previousState, now.State, StringComparison.Ordinal)) return "skip-changed";
        return "hit";
    }

    private static Look LookOf(JsonArray ents, ISet<string> endStates) {
        var live = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true).ToList();
        if (live.Count == 0) return new Look(true, false, false, null);
        var main = live.OrderByDescending(e => (bool?) e["active"] != false).ThenByDescending(e => Hx.Num(e["initHp"]) ?? 0).First();
        var st = (string?) main["controlState"];
        var done = live.Any(e => endStates.Contains((string?) e["controlState"] ?? "\0"));
        return new Look(done, (bool?) main["dying"] == true, live.Any(e => (bool?) e["invincible"] == true && (bool?) e["active"] != false), st);
    }

    public static async Task<JsonObject> Run(IHarnessBackend b, string observeOn, string hitOn, string bossName, JsonNode? amount, int waitMs, int gapMs, int maxHits, ISet<string> endStates, Action<string> log, CancellationToken ct) {
        var hits = new JsonArray();
        var states = new List<string>();
        async Task<JsonArray> Ents() => (await Hx.Call(b, observeOn, "entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = false }, 20000))["result"]?["entities"] as JsonArray ?? [];
        var started = DateTime.UtcNow;
        DateTime? lastHit = null;
        string? prev = null;
        var first = true;
        var skips = 0;
        string outcome;
        while (true) {
            var look = LookOf(await Ents(), endStates);
            var t = (DateTime.UtcNow - started).TotalMilliseconds;
            if (first || look.State != prev) {
                states.Add($"{look.State ?? "(dead/gone)"}@{t / 1000:0.0}s");
                log($"control state: {look.State ?? "(dead/gone)"} at {t / 1000:0.0} s (dying={look.Dying} invincible={look.Invincible})");
            }

            var d = Decide(look, prev, first, t, lastHit == null ? null : (DateTime.UtcNow - lastHit.Value).TotalMilliseconds, hits.Count, maxHits, waitMs, gapMs);
            if (d is "done" or "end" || ct.IsCancellationRequested) { outcome = d; break; }
            if (d == "hit") {
                var r = await Hx.Call(b, hitOn, "entities/damage", new JsonObject { ["name"] = bossName, ["amount"] = amount?.DeepClone(), ["ignoreInvulnerable"] = true, ["ignoreBlock"] = true, ["method"] = "hit" }, 20000);
                lastHit = DateTime.UtcNow;
                hits.Add(new JsonObject { ["atMs"] = (int) t, ["state"] = look.State, ["ok"] = (bool?) r["ok"] == true });
                log($"single hit #{hits.Count} on {hitOn} at {t / 1000:0.0} s in state '{look.State}'{((bool?) r["ok"] == true ? "" : " (failed: " + r["error"]?["message"] + ")")}");
            } else if (d.StartsWith("skip", StringComparison.Ordinal)) {
                skips++;
                if (skips <= 3) log($"hit held back at {t / 1000:0.0} s: {(d == "skip-invincible" ? "boss is invincible" : "Control state changed since the last look (it is progressing)")}");
            }

            prev = look.State;
            first = false;
            await Task.Delay(500, ct);
        }

        var summary = $"{outcome}: {hits.Count} hit(s), {skips} held back; control sequence: {string.Join(" > ", states)}";
        log(summary);
        return new JsonObject { ["outcome"] = outcome, ["hits"] = hits, ["states"] = new JsonArray(states.Select(s => (JsonNode?) JsonValue.Create(s)).ToArray()), ["summary"] = summary };
    }
}
