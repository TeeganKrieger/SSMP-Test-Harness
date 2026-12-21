using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// "parry" scenario step (boss-defeat-shared, bosses.json defeatCriteria.parry; Phantom). After hp&lt;=0 the fight does not end by itself: the boss is invincible in a scripted
/// sequence that needs (s27 live, p2 item 10a)
///  - a few BLOCKED hits (default flags, not ignoreInvulnerable; Death Control 'Ready' reacts to them and moves the Control FSM through the clash phases), and
///  - a REAL parry: Control sits in 'Parry Ready' for only 1.5 s, listens for the QuickCast input and leaves with PARRY; an fsm/send PARRY from outside (s26) arrives after the window and
///    does nothing. The QuickCast press must come within about 0.4 s of 'Parry Ready'.
/// So this step polls the boss's Control FSM every ~120 ms on the scene host (the real object), injects the QuickCast input there as soon as Control is in readyState (once per
/// window, repeated only when the state is still the same after retryAfterMs), and sends a 1-damage normal hit (nudge) while the boss is dying, invincible and its Death Control is in
/// nudgeState, at most nudgeHits, nudgeGapMs apart. It ends when the boss is dead/gone/in an end state or after timeoutMs; it never fails by itself (the death wait that follows is
/// the verdict) and logs every injected press and nudge as evidence.
/// </summary>
public static class Parry {
    public sealed record Spec(string ReadyState, string Fsm = "Control", string Action = "QuickCast", int PressMs = 250, int RetryAfterMs = 1000, int MaxPresses = 6,
        string NudgeFsm = "Death Control", string NudgeState = "Ready", int NudgeHits = 6, int NudgeGapMs = 600, int NudgeAmount = 1);

    public sealed record Look(bool Done, bool Dying, bool Invincible, string? Control, string? NudgeControl);

    /// <summary>press | nudge | wait | done. sinceLastPressMs / sinceLastNudgeMs null = never.</summary>
    public static string Decide(Look now, Spec s, int presses, int nudges, double? sinceLastPressMs, double? sinceLastNudgeMs) {
        if (now.Done) return "done";
        if (now.Control == s.ReadyState) {
            if (presses < s.MaxPresses && (sinceLastPressMs == null || sinceLastPressMs >= s.RetryAfterMs)) return "press";
            return "wait";
        }

        if (now.Dying && now.Invincible && now.NudgeControl == s.NudgeState && nudges < s.NudgeHits && (sinceLastNudgeMs == null || sinceLastNudgeMs >= s.NudgeGapMs)) return "nudge";
        return "wait";
    }

    private static Look LookOf(JsonArray ents, IReadOnlyDictionary<string, string> fsmStates, Spec s, ISet<string> endStates) {
        var live = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true && (bool?) e["active"] != false).ToList();
        if (live.Count == 0) return new Look(true, false, false, null, null);
        var main = live.OrderBy(e => EntityPick.Key(e)).First();
        var ctl = fsmStates.TryGetValue(s.Fsm, out var c) ? c : (string?) main["controlState"];
        var done = endStates.Contains(ctl ?? "\0") || live.Any(e => endStates.Contains((string?) e["controlState"] ?? "\0"));
        fsmStates.TryGetValue(s.NudgeFsm, out var nc);
        return new Look(done, (bool?) main["dying"] == true, (bool?) main["invincible"] == true, ctl, nc);
    }

    public static async Task<JsonObject> Run(IHarnessBackend b, string observeOn, string hitOn, string bossName, Spec s, ISet<string> endStates, int timeoutMs, Action<string> log, CancellationToken ct, int pollMs = 120, Func<Task<bool>>? externalDone = null) {
        var events = new JsonArray();
        var started = DateTime.UtcNow;
        DateTime? lastPress = null, lastNudge = null;
        int presses = 0, nudges = 0;
        string? prevCtl = null;
        var outcome = "timeout";
        while (!ct.IsCancellationRequested) {
            var t = (DateTime.UtcNow - started).TotalMilliseconds;
            if (t >= timeoutMs) break;
            var ents = (await Hx.Call(b, observeOn, "entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = false }, 20000))["result"]?["entities"] as JsonArray ?? [];
            var states = new Dictionary<string, string>(StringComparer.Ordinal);
            var main = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true && (bool?) e["active"] != false).OrderBy(e => EntityPick.Key(e)).FirstOrDefault();
            if (main != null && (string?) main["path"] is { Length: > 0 } path) {
                var fl = await Hx.Call(b, observeOn, "fsm/list", new JsonObject { ["path"] = path, ["includeInactive"] = true }, 20000);
                foreach (var f in (fl["result"]?["fsms"] as JsonArray ?? []).OfType<JsonObject>())
                    if ((string?) f["path"] == path && (string?) f["fsmName"] is { } fn && !states.ContainsKey(fn)) states[fn] = (string?) f["activeState"] ?? "";
            }

            var look = LookOf(ents, states, s, endStates);
            // The defeat state or defeat flag ends the parry step (s29 phantom): nothing may hit a boss that is already defeated.
            if (!look.Done && externalDone != null && await externalDone()) look = look with { Done = true };
            if (look.Control != prevCtl) { log($"{s.Fsm} state: {look.Control ?? "(dead/gone)"} at {t / 1000:0.0} s (dying={look.Dying} invincible={look.Invincible} {s.NudgeFsm}={look.NudgeControl ?? "?"})"); prevCtl = look.Control; }
            var d = Decide(look, s, presses, nudges, lastPress == null ? null : (DateTime.UtcNow - lastPress.Value).TotalMilliseconds, lastNudge == null ? null : (DateTime.UtcNow - lastNudge.Value).TotalMilliseconds);
            if (d == "done") { outcome = "done"; break; }
            if (d == "press") {
                var r = await Hx.Call(b, observeOn, "input", new JsonObject { ["timeline"] = new JsonArray(new JsonObject { ["action"] = s.Action, ["atMs"] = 0, ["pressMs"] = s.PressMs }), ["wait"] = false }, 20000);
                lastPress = DateTime.UtcNow; presses++;
                events.Add(new JsonObject { ["kind"] = "press", ["atMs"] = (int) t, ["state"] = look.Control, ["ok"] = (bool?) r["ok"] == true });
                log($"{s.Action} injected on {observeOn} at {t / 1000:0.0} s in '{look.Control}' (#{presses}){((bool?) r["ok"] == true ? "" : " FAILED: " + r["error"]?["message"])}");
            } else if (d == "nudge") {
                var r = await Hx.Call(b, hitOn, "entities/damage", new JsonObject { ["name"] = bossName, ["amount"] = s.NudgeAmount, ["ignoreInvulnerable"] = false, ["ignoreBlock"] = false, ["method"] = "hit" }, 20000);
                lastNudge = DateTime.UtcNow; nudges++;
                events.Add(new JsonObject { ["kind"] = "nudge", ["atMs"] = (int) t, ["state"] = look.Control, ["ok"] = (bool?) r["ok"] == true });
                log($"blocked hit #{nudges} ({s.NudgeAmount}) on {hitOn} at {t / 1000:0.0} s ({s.Fsm} '{look.Control}', {s.NudgeFsm} '{look.NudgeControl}')");
            }

            await Task.Delay(pollMs, ct);
        }

        var summary = $"{outcome}: {presses} {s.Action} press(es), {nudges} blocked hit(s) in {(DateTime.UtcNow - started).TotalSeconds:0.0} s";
        log(summary);
        return new JsonObject { ["outcome"] = outcome, ["presses"] = presses, ["nudges"] = nudges, ["events"] = events, ["summary"] = summary };
    }
}
