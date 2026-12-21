using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// "unstick" scenario step (boss-defeat-shared): a special-death boss gets only ONE 'ZERO HP' event from HealthManager.Die; if its Control FSM was in a
/// state that ignores it the event is lost and the boss sits at hp&lt;=0 (or in a state that never ends) forever. A real player would keep hitting and
/// the fight would resolve itself; this step does the equivalent after a grace period, bounded and with evidence:
///  1. wait up to graceMs for the boss to be dead / gone / in a defeat state (nothing sent if it dies by itself);
///  2. read the boss's OWN Control FSM (entities controlPath/controlFsm) with fsm/list: active state, its transitions and the global events;
///  3. send each event that is not on the deny list (resets, retreats, hero-death ...) ONCE, best first (ZERO HP/death-like first, at most maxEvents),
///     checking after each whether the boss is now dead/gone/in a defeat state, and log every send (event, state before -> after).
/// It never fails the step: the following death wait is the verdict; the log is the evidence of what was needed to make the boss die.
/// </summary>
public static class Unstick {
    // Events that would undo the fight or are not about the boss: never sent. END/WALL/DIE/DEATH-like events are allowed here (unlike Engage.Denied).
    private static readonly Regex Denied = new(
        @"\b(RESET|RESTART|REFIGHT|RESPAWN|CANCEL|QUIT|LEAVE|EXIT|DISABLE|DEACTIVATE|DESPAWN|HIDE|SKIP|HERO (DIED|DEAD|DEATH)|PLAYER (DIED|DEAD|DEATH)|FINISHED|TAKE DAMAGE|HIT|HEAL\w*|REVIVE|SPAWN\w*)\b",
        RegexOptions.IgnoreCase);

    private static readonly Regex Preferred = new(@"ZERO HP|DEAD|DEATH|DIE|DEFEAT|KILL|STUN|END|WALL|FINISH|BREAK", RegexOptions.IgnoreCase);

    public static List<string> Events(JsonObject fsm, ISet<string>? skip = null) {
        var events = new List<string>();
        foreach (var key in new[] { "transitions", "globalEvents" })
            foreach (var t in fsm[key] as JsonArray ?? []) if ((string?) t is { } line) events.Add(line.Split(" -> ")[0].Trim());
        return events.Where(e => e.Length > 0 && !Denied.IsMatch(e) && (skip == null || !skip.Contains(e))).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(e => e.Equals("ZERO HP", StringComparison.OrdinalIgnoreCase) ? 0 : Preferred.IsMatch(e) ? 1 : 2).ToList();
    }

    public static bool Done(JsonArray ents, ISet<string> endStates, out string why, IReadOnlyCollection<string>? endFsm = null) {
        var live = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true).ToList();
        if (live.Count == 0) { why = "boss dead or gone"; return true; }
        var st = live.FirstOrDefault(e => endStates.Contains((string?) e["controlState"] ?? "\0"));
        if (st != null) { why = $"boss in defeat state '{st["controlState"]}'"; return true; }
        var fs = endFsm == null ? null : live.FirstOrDefault(e => DyingPhase.FsmEnd(e, endFsm));
        if (fs != null) { why = "boss in its end FSM state (" + string.Join(", ", endFsm!) + ")"; return true; }
        why = "";
        return false;
    }

    /// <summary>Result: sent (list of {event, before, after}), needed (false when the boss died by itself), lines.</summary>
    public static async Task<JsonObject> Run(IHarnessBackend b, string instance, string bossName, int graceMs, int maxEvents, ISet<string> endStates, CancellationToken ct, IReadOnlyCollection<string>? endFsm = null, Func<Task<bool>>? externalDone = null) {
        var lines = new List<string>();
        var sent = new JsonArray();
        async Task<JsonObject> Call(string cmd, JsonObject args) => await Hx.Call(b, instance, cmd, args, 20000);
        async Task<JsonArray> Ents() => await DyingPhase.WithEndFsms(b, instance, (await Call("entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = false }))["result"]?["entities"] as JsonArray ?? [], endFsm);
        JsonObject Out(bool needed) => new() { ["needed"] = needed, ["sent"] = sent, ["lines"] = new JsonArray(lines.Select(l => (JsonNode?) JsonValue.Create(l)).ToArray()) };

        var started = DateTime.UtcNow;
        JsonArray ents;
        string why;
        while (true) {
            ents = await Ents();
            if (Done(ents, endStates, out why, endFsm)) { lines.Add($"unstick not needed: {why}"); return Out(false); }
            if (externalDone != null && await externalDone()) { lines.Add("unstick not needed: the fight is already over (scene end state / defeat flag)"); return Out(false); }
            if ((DateTime.UtcNow - started).TotalMilliseconds >= graceMs || ct.IsCancellationRequested) break;
            await Task.Delay(500, ct);
        }

        var boss = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true).OrderBy(e => EntityPick.Key(e)).ThenByDescending(e => Hx.Num(e["initHp"]) ?? 0).First();
        var path = (string?) boss["controlPath"] ?? (string?) boss["path"] ?? "";
        var fsmName = (string?) boss["controlFsm"] ?? "Control";
        lines.Add($"unstick: {boss["name"]} still alive after {graceMs} ms: hp={boss["hp"]} dying={boss["dying"]} invincible={boss["invincible"]} control={boss["controlState"]} ({path} [{fsmName}])");
        var list = await Call("fsm/list", new JsonObject { ["path"] = path, ["fsm"] = fsmName, ["includeInactive"] = true });
        var fsm = (list["result"]?["fsms"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(f => (string?) f["fsmName"] == fsmName);
        if (fsm == null) { lines.Add($"unstick: no FSM '{fsmName}' at {path} ({list["error"]?["message"]}); nothing to send"); return Out(true); }
        lines.Add($"unstick: FSM state '{fsm["activeState"]}' transitions [{string.Join(", ", (fsm["transitions"] as JsonArray ?? []).Select(t => (string?) t))}] global [{string.Join(", ", (fsm["globalEvents"] as JsonArray ?? []).Select(t => (string?) t))}]");
        var events = Events(fsm).Take(maxEvents).ToList();
        if (events.Count == 0) lines.Add("unstick: no sendable (non-denied) events in this state");
        foreach (var ev in events) {
            if (ct.IsCancellationRequested) break;
            if (externalDone != null && await externalDone()) { lines.Add("unstick: the fight is over (scene end state / defeat flag), no more events"); break; }
            var sr = await Call("fsm/send", new JsonObject { ["path"] = path, ["fsm"] = fsmName, ["event"] = ev });
            await Task.Delay(1500, ct);
            ents = await Ents();
            var now = ents.OfType<JsonObject>().Where(e => (bool?) e["isDead"] != true).Select(e => (string?) e["controlState"]).FirstOrDefault() ?? "(dead/gone)";
            var before = (string?) sr["result"]?["fsms"]?[0]?["before"] ?? (string?) fsm["activeState"];
            sent.Add(new JsonObject { ["event"] = ev, ["before"] = before, ["after"] = now, ["ok"] = (bool?) sr["ok"] == true });
            lines.Add($"unstick: sent '{ev}' ({before} -> {now}{((bool?) sr["ok"] == true ? "" : ", send failed: " + sr["error"]?["message"])})");
            if (Done(ents, endStates, out why, endFsm)) { lines.Add($"unstick: {why} after '{ev}'"); break; }
        }

        return Out(true);
    }
}
