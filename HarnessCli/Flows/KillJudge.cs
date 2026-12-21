using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>
/// Shared kill / no-repeat-death classification of entity-type-check and entity-scene-check. A kill is not just "dead or not":
/// special-death enemies sit at hp&lt;=0 (isDead false) while their FSM plays the death sequence, some enemies revive by design
/// (Death -> Emerge, Wisp) and some ignore even a 100000 hit. Those are classified (skipped with a reason) when host and client AGREE;
/// a disagreement between host and client is always a failure.
/// </summary>
internal static class KillJudge {
    internal enum Fate { Dead, Dying, Alive }

    internal static Fate FateOf(JsonObject? e) {
        if (EntityTypeCheck.IsDead(e)) return Fate.Dead;
        var hp = Hx.Num(e?["hp"]);
        return hp != null && hp.Value <= 0 ? Fate.Dying : Fate.Alive;
    }

    internal sealed class Outcome {
        public double Hp0;
        public double? HpAfter;
        public Fate Host, Client;
        public bool EverDeadBoth;
        public string HostDesc = "", ClientDesc = "";
    }

    internal static string Describe(JsonObject? e) =>
        e == null ? "gone" : $"hp {Hx.Num(e["hp"])}{((bool?) e["active"] == false ? " inactive" : "")}{((bool?) e["isDead"] == true ? " isDead" : "")}{((bool?) e["destroyed"] == true ? " destroyed" : "")}";

    /// <summary>
    /// Polls host and client until both are dead. Waits long (killWaitMs) only when the hit really took the hp to &lt;= 0 (a special-death
    /// sequence needs seconds); a hit that did not lower hp (invulnerable) or left hp &gt; 0 is judged after a short wait.
    /// </summary>
    internal static async Task<Outcome> Await(Func<Task<(JsonObject? host, JsonObject? client)>> fetch, double hp0, double? hpAfter, int killWaitMs, int pollMs, CancellationToken ct) {
        var o = new Outcome { Hp0 = hp0, HpAfter = hpAfter };
        var tookHit = hpAfter == null || hpAfter.Value <= 0;
        var maxMs = tookHit ? killWaitMs : Math.Min(killWaitMs, 2500);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true) {
            var (h, c) = await fetch();
            o.Host = FateOf(h); o.Client = FateOf(c);
            o.HostDesc = Describe(h); o.ClientDesc = Describe(c);
            if (o.Host == Fate.Dead && o.Client == Fate.Dead) { o.EverDeadBoth = true; return o; }
            if (sw.ElapsedMilliseconds >= maxMs) return o;
            await Task.Delay(pollMs, ct);
        }
    }

    /// <summary>The "kill" check, from the state right after the wait. Skips (with a reason) only when host and client agree.</summary>
    internal static EntityTypeCheck.Check KillCheck(Outcome o, string killer) {
        var line = $"host: {o.HostDesc}, client: {o.ClientDesc} (killed by {killer})";
        if (o.Host == Fate.Dead && o.Client == Fate.Dead) return new("kill", true, $"dead on host and client ({line})");
        if (o.Host == Fate.Dying && o.Client == Fate.Dying)
            return new("kill", true, $"special death sequence still running on both after the wait (hp<=0, isDead not set; agree): {line}", true);
        if (o.Host == Fate.Alive && o.Client == Fate.Alive && o.HpAfter != null && o.HpAfter.Value >= o.Hp0 - 0.01)
            return new("kill", true, $"invulnerable: a 100000 hit with ignoreInvulnerable did not lower hp ({o.Hp0}->{o.HpAfter}); host and client agree: {line}", true);
        if (o.Host == Fate.Alive && o.Client == Fate.Alive)
            return new("kill", true, $"revives by design: the hit took hp {o.Hp0}->{o.HpAfter} but it is alive again on host and client (agree): {line}", true);
        return new("kill", false, $"dead on host {o.Host == Fate.Dead}, on client {o.Client == Fate.Dead}; {line}");
    }

    /// <summary>The "no-repeat-death" check after the repeat wait. An entity that came back alive on both sides after dying/being hit is a by-design revival (skip), not a repeat.</summary>
    internal static EntityTypeCheck.Check RepeatCheck(Outcome o, EntityTypeCheck.Check kill, int repeats, JsonObject? host, JsonObject? client) {
        var hf = FateOf(host); var cf = FateOf(client);
        if (repeats > 0) return new("no-repeat-death", false, $"{repeats} entity_repeated_death event(s)");
        if (kill.Skipped) return new("no-repeat-death", true, "n/a: " + kill.Detail.Split(':')[0], true);
        var aliveH = hf != Fate.Dead; var aliveC = cf != Fate.Dead;
        if (aliveH && aliveC) return new("no-repeat-death", true, $"revives by design: dead on both after the kill, alive again on both (agree; host {Describe(host)}, client {Describe(client)}), no entity_repeated_death", true);
        if (aliveH || aliveC) return new("no-repeat-death", false, $"0 entity_repeated_death event(s), but the entity is alive again only on the {(aliveH ? "host" : "client")} (host {Describe(host)}, client {Describe(client)})");
        return new("no-repeat-death", true, "0 entity_repeated_death event(s)");
    }
}

/// <summary>
/// Target selection for entity checks: the entity ROOT of the requested type, not a sub-part. Several HealthManagers can match one type
/// (Garpid -> "Centipede Trap" with 1.5M hp, BellEater -> a "Coil" segment with 17500 hp); parts, huge-hp and invincible objects are
/// scored down so they are used only when nothing better exists.
/// </summary>
internal static class TargetPicker {
    private static readonly System.Text.RegularExpressions.Regex PartName = new(
        @"\b(trap|coil|segment|spike|spikes|tentacle|part|piece|egg|summon|spawn|tiny|shield|pod|turret|tail|hand|arm|claw|limb)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal const double HugeHp = 100000;

    private static string Norm(string? s) => new string((s ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    internal static double Score(JsonObject e, string type, string? preferPath) {
        var name = (string?) e["name"] ?? "";
        var t = Norm(type);
        double s = 0;
        var hp = Math.Max(Hx.Num(e["hp"]) ?? 0, Hx.Num(e["initHp"]) ?? 0);
        if (hp >= HugeHp) s += 1000;
        if ((bool?) e["invincible"] == true) s += 20;
        var parts = PartName.Matches(name.Replace('_', ' ')).Select(m => m.Value.ToLowerInvariant()).Distinct().ToList();
        if (parts.Any(p => !t.Contains(p))) s += 200;
        if ((bool?) e["ssmpRoot"] == true) s -= 50;
        if ((string?) e["ssmpRole"] == "host") s -= 10;
        if (e["ssmpId"] != null) s -= 5;
        if (e["live"] is JsonValue lv && lv.TryGetValue<bool>(out var isLive)) s += isLive ? -8 : 8; // the stale twin of a synced entity is never the target
        var n = Norm(EntityCommandsName(name));
        if (n == t) s -= 30; else if (n.Length > 0 && t.Length > 0 && n.StartsWith(t)) s -= 10;
        if (preferPath != null && (string?) e["path"] == preferPath) s -= 5;
        s += ((string?) e["path"] ?? "").Count(c => c == '/') * 0.5;
        return s;
    }

    private static string EntityCommandsName(string n) {
        return SSMPTestHarness.Shared.EntityLive.StripClone(n);
    }

    /// <summary>Best live, active entity matching the type (or <paramref name="alsoName"/>); null when none.</summary>
    internal static JsonObject? Pick(IEnumerable<JsonObject> ents, string type, string? preferPath = null, string? alsoName = null, string? role = null) =>
        ents.Where(e => (role == null || (string?) e["ssmpRole"] == null || (string?) e["ssmpRole"] == role) && (bool?) e["isDead"] != true && (bool?) e["active"] != false && (bool?) e["destroyed"] != true &&
                        (EntityTypeCheck.Matches(e, type) || (preferPath != null && (string?) e["path"] == preferPath) || (!string.IsNullOrEmpty(alsoName) && ((string?) e["name"])?.Contains(alsoName, StringComparison.OrdinalIgnoreCase) == true)))
            .OrderBy(e => Score(e, type, preferPath)).FirstOrDefault();
}
