using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;
using static HarnessCli.Flows.FightRules;

namespace HarnessCli.Flows;

/// <summary>
/// The death step of fight-batch when the server lets dead players watch (BossDeathMode Spectate): the dead player watches the living one and does not respawn
/// while the fight runs; then the living one is killed too (everybody dead), watching ends and both are back at their benches. Nothing here changes the server's mode.
/// </summary>
internal sealed partial class DeathWatch(IHarnessBackend backend, string server, Func<string, Task<Side>> look, Func<string, Task<bool>> die, Func<double, Task> sleep, Action<string> note) {
    public const string Watching = "Spectate", Normal = "Normal", Outside = "RespawnOutside", Downed = "Downed";

    /// <summary>Looks at the dead player while the fight runs: long enough (at 1.5 s) to tell a boss that stands still.</summary>
    public const int Looks = 12;

    private static readonly Regex Reply = new(@"BossDeathMode' currently has value: (\w+)", RegexOptions.IgnoreCase);

    /// <summary>The server's mode as "/set bossdeath" answers it (changes nothing); Normal for a mod without the setting; null when no answer came.</summary>
    public async Task<string?> ReadMode() {
        var since = await backend.LatestEventSeq();
        if (!Hx.Ok(await Hx.Call(backend, server, "ssmp/command", new JsonObject { ["text"] = "/set bossdeath" }, 10000))) return null;
        for (var i = 0; i < 10; i++) {
            foreach (var e in await Events(server, since, "chat")) {
                var text = (string?) e["data"]?["text"] ?? "";
                if (text.Contains("Could not find setting", StringComparison.Ordinal) && text.Contains("bossdeath", StringComparison.Ordinal)) return Normal;
                if (Reply.Match(text) is { Success: true } m) return ModeName(m.Groups[1].Value);
            }

            await sleep(0.5);
        }

        return null;
    }

    internal static string? ModeName(string value) => value.ToLowerInvariant() switch {
        "0" or "normal" => Normal, "1" or "downed" => Downed, "2" or "respawnoutside" => Outside, "3" or "spectate" => Watching, _ => null
    };

    private async Task<List<JsonObject>> Events(string instance, long since, string kind = "ssmp-test") {
        var all = new List<JsonObject>();
        while (true) {
            var page = ((await backend.Events(instance, since, 1000, kind))["events"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            all.AddRange(page);
            if (page.Count < 1000 || (long?) page[^1]["seq"] is not { } last || last <= since) return all;
            since = last;
        }
    }

    private static string? Text(JsonObject e, string field) => (string?) e["data"]?[field];

    /// <summary>Whether the server has a boss fight running in this scene (boss_fight_started, and no boss_fight_over after it).</summary>
    public async Task<bool> FightRunning(string scene, long since, int tries = 10) {
        for (var i = 0; i < tries; i++) {
            var last = (await Events(server, since)).LastOrDefault(e => (string?) e["name"] is "boss_fight_started" or "boss_fight_over" && Text(e, "scene") == scene);
            if (last != null && (string?) last["name"] == "boss_fight_started") return true;
            await sleep(1);
        }

        return false;
    }

    /// <summary>After a death: "watching" (spectate_started), "skipped" with the game's reason (spectate_skipped), or "none".</summary>
    public async Task<(string state, string why)> Starts(string victim, long since) {
        var aliveLooks = 0;
        for (var i = 0; i < 20 && aliveLooks < 3; i++) {
            foreach (var e in await Events(victim, since)) {
                if ((string?) e["name"] == "spectate_started") return ("watching", "");
                if ((string?) e["name"] == "spectate_skipped") return ("skipped", Text(e, "reason") ?? "?");
            }

            await sleep(1);
            // already back: the events may lag a little
            var now = await look(victim);
            if (!now.Dead && now.Playing) aliveLooks++;
        }

        return ("none", "");
    }

    /// <summary>The victim watches now. Whatever happens, both are alive again afterwards if the harness can manage it.</summary>
    public async Task<Step> Judge(string victim, string living, string scene, long since) {
        var released = false;
        try {
            var status = await Hx.Call(backend, living, "ssmp/status", null, 10000);
            var livingName = (string?) Hx.R(status)?["username"] ?? "";
            var samples = new List<Boss>();
            string? early = null;
            var gone = false;
            for (var i = 0; i < Looks && early == null; i++) {
                await sleep(1.5);
                var other = await look(living);
                var dead = await look(victim);
                samples.Add(other.Boss);
                gone |= !other.Boss.Alive;
                var ended = (await Events(victim, since)).FirstOrDefault(e => (string?) e["name"] == "spectate_ended");
                if (ended != null) early = Text(ended, "reason") ?? "?";
                else if (!dead.Dead) early = "back in the game";
            }

            var targets = (await Events(victim, since)).Where(e => (string?) e["name"] == "spectate_target").Select(e => Text(e, "target") ?? "?").Distinct().ToList();
            var livingDied = early == null && await die(living);
            string? reason = null;
            (bool ok, bool atBench) victimBack = (false, false), livingBack = (false, false);
            if (livingDied) {
                var waits = await Task.WhenAll(Respawn(victim), Respawn(living));
                (victimBack, livingBack) = (waits[0], waits[1]);
                await sleep(4);
                for (var i = 0; i < 10 && reason == null; i++) {
                    var ended = (await Events(victim, since)).FirstOrDefault(e => (string?) e["name"] == "spectate_ended");
                    if (ended != null) reason = Text(ended, "reason") ?? "?";
                    else await sleep(1);
                }

                released = victimBack.ok && livingBack.ok;
            }

            var a = await look(victim);
            var b = await look(living);
            note($"watching: {victim} watched {(targets.Count == 0 ? "nobody" : string.Join(", ", targets))}; {(early != null ? "ended early: " + early : "then ended: " + (reason ?? "not"))}");
            return Watched(new Seen(victim, living, livingName, targets, early, StillState(samples), gone, livingDied, reason, victimBack.ok, livingBack.ok,
                a, b, victimBack.atBench || a.Scene != scene, livingBack.atBench || b.Scene != scene));
        } finally {
            // a player left watching would spoil every later step: end the fight by everybody being dead
            if (!released) await Release(victim, living);
        }
    }

    private async Task<(bool ok, bool atBench)> Respawn(string instance) {
        var r = await Hx.Call(backend, instance, "hero/respawn-wait", new JsonObject(), 60000);
        return (Hx.Ok(r), (bool?) Hx.R(r)?["atBench"] == true);
    }

    public async Task Release(string victim, string living) {
        try {
            if (!(await look(victim)).Dead) return;
            note($"{victim} still watches: killing {living} too, so that the fight is over");
            await die(living);
            await Task.WhenAll(Respawn(victim), Respawn(living));
        } catch (Exception e) when (e is not (OperationCanceledException or SaveAlertException)) {
            note($"could not end the watching: {e.Message}");
        }
    }

    internal sealed record Seen(string Victim, string Living, string LivingName, IReadOnlyList<string> Targets, string? Early, string? StillAway, bool BossGone, bool LivingDied,
        string? Ended, bool VictimBack, bool LivingBack, Side VictimAfter, Side LivingAfter, bool VictimAtBench, bool LivingAtBench);

    /// <summary>The rules of a watched death. Pure.</summary>
    internal static Step Watched(Seen s) {
        if (s.Early != null) return Bad($"{s.Victim} stops watching while the fight runs ({s.Early})");
        if (s.Targets.Count == 0) return Bad($"{s.Victim} watches nobody after dying");
        if (s.LivingName.Length > 0 && s.Targets.Any(t => t != s.LivingName)) return Bad($"{s.Victim} watches {string.Join(", ", s.Targets)} instead of the living player");
        if (s.BossGone) return Bad($"the boss is gone for {s.Living} while {s.Victim} watches");
        if (s.StillAway != null) return Bad(StoodStill($"while {s.Victim} watched", s.StillAway));
        if (!s.LivingDied) return Skip($"{s.Victim} watches, but {s.Living} could not be killed too to end the fight");
        if (s.Ended == null) return Bad($"{s.Victim} keeps watching although everybody is dead");
        foreach (var (who, back, side, bench) in new[] { (s.Victim, s.VictimBack, s.VictimAfter, s.VictimAtBench), (s.Living, s.LivingBack, s.LivingAfter, s.LivingAtBench) }) {
            if (!back || side.Dead) return Bad($"{who} does not come back after everybody died");
            if (!side.Playing) return Bad($"after everybody died {who} has no control");
            if (!side.HudVisible) return Bad($"after everybody died {who} has no health display");
            if (!bench) return Bad($"after everybody died {who} is not back at the bench");
        }

        return Ok($"{s.Victim} dies and watches {s.Living}, no respawn while the fight runs; everybody dead: watching ends ({s.Ended}), both back at the bench with control and HUD");
    }
}
