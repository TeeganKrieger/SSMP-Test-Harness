using System.Text.Json.Nodes;
using static HarnessCli.Flows.FightRules;

namespace HarnessCli.Flows;

/// <summary>
/// The death step in the mod's default mode Downed: a lethal hit puts the victim down instead of killing them; they watch the living one while the boss
/// fights on, and get up with one mask where they lie once the living one has beaten it. When both are down the fight is lost and both die the game's way.
/// </summary>
internal sealed partial class DeathWatch {
    /// <summary>Everything seen of one "go down, the other wins" sequence.</summary>
    internal sealed record Downs(
        string Victim, string Living, bool Died, string? Skipped, bool Down, bool Accepted, string? Lost, bool Left, string LivingName, IReadOnlyList<string> Targets,
        string? Still, bool BossGone, bool Killed, bool GotUp, bool InRoom, int Health, bool Control, bool Hud, IReadOnlyList<string> Closed, double? DoorSeconds = null);

    /// <summary>How long after the kill the doors may take to open (Moss Mother: 11 to 13 s).</summary>
    private const int DoorLimit = 40;

    internal static Step DownedUp(Downs d) {
        if (!d.Died) return Skip($"could not get {d.Victim} killed");
        if (d.Skipped != null) return Skip($"{d.Victim} does not go down: the game says '{d.Skipped}'");
        if (!d.Down) return Bad($"{d.Victim} does not go down after the lethal hit{(d.Lost != null ? $" ({d.Lost})" : "")}");
        if (d.Lost != null) return Bad($"{d.Victim} does not stay down while {d.Living} fights: {d.Lost}");
        if (d.Left) return Bad($"{d.Victim} left the room while down");
        if (!d.Accepted) return Bad($"the server did not accept that {d.Victim} is down (no downed_accepted)");
        if (d.Targets.Count == 0) return Bad($"{d.Victim} is down and watches nobody (no spectate_target)");
        if (d.Targets.Any(t => t != d.LivingName)) return Bad($"{d.Victim} watches {string.Join(", ", d.Targets.Distinct())} instead of the living {d.LivingName}");
        if (d.Still != null) return Bad(StoodStill($"while {d.Victim} was down", d.Still));
        if (d.BossGone) return Bad($"the boss is gone for {d.Living} after {d.Victim} went down, without a kill");
        if (!d.Killed) return Skip($"{d.Living} could not finish the boss, so the getting up was not seen");
        if (!d.GotUp) return Bad($"{d.Victim} does not get up after the boss is beaten");
        var wrong = new List<string>();
        if (!d.InRoom) wrong.Add("is not in the boss room");
        if (d.Health != 1) wrong.Add($"has {d.Health} masks instead of 1");
        if (!d.Control) wrong.Add("has no control");
        if (!d.Hud) wrong.Add("has a dark screen or no health display");
        if (wrong.Count > 0) return Bad($"{d.Victim} got up but {string.Join(", ", wrong)}");
        if (d.Closed.Count > 0) return Bad($"doors stay shut {DoorLimit} s after the kill: {string.Join(", ", d.Closed)}");
        return Ok($"{d.Victim} goes down, watches {d.Living}, the boss fights on; after the win {d.Victim} gets up with 1 mask and control, doors open" +
                  (d.DoorSeconds is { } s ? $" {s:0} s after the kill" : ""));
    }

    /// <summary>A player of the wipe: whether their respawn ended, whether they are at a bench or in control, and see the game.</summary>
    internal sealed record Woken(string Name, bool Down, bool Back, bool AtBench, bool Control, bool Playing, bool Hud);

    internal static Step Wiped(IReadOnlyList<Woken> both) {
        if (both.Any(w => !w.Down)) return Skip($"could not get both down: {string.Join(", ", both.Where(w => !w.Down).Select(w => w.Name))} stayed up");
        var wrong = both.Where(w => !w.Back || !(w.AtBench || w.Control) || !w.Playing || !w.Hud).Select(w =>
            $"{w.Name}: {(!w.Back ? "the respawn does not end" : !w.Hud ? "dark screen or no health display" : !w.Playing ? "not playing" : "neither at a bench nor in control")}").ToList();
        return wrong.Count > 0 ? Bad("after both went down: " + string.Join("; ", wrong)) : Ok("both down: both are back at their benches with control, no black screen");
    }

    private async Task<JsonNode?> Status(string instance, string command = "status") => Hx.R(await Hx.Call(backend, instance, command, null, 15000));

    /// <summary>
    /// After the victim's lethal hit (<paramref name="died"/>). <paramref name="finish"/> has the living one beat the boss (true: it is dead),
    /// <paramref name="closed"/> the shut gates a game sees, <paramref name="talk"/> presses through a story box.
    /// </summary>
    public async Task<Step> Down(string victim, string living, string scene, long since, bool died, Func<Task<bool>> finish, Func<string, Task<List<string>>> closed,
        Func<string, Task> talk) {
        var seen = new Downs(victim, living, died, null, false, false, null, false, "", [], null, false, false, false, false, 0, false, false, []);
        if (!died) return DownedUp(seen);

        var name = (string?) (await Status(living, "ssmp/status"))?["username"] ?? living;
        List<JsonObject> mine = [];
        for (var i = 0; i < 20; i++) {
            mine = await Events(victim, since);
            if (mine.Any(e => (string?) e["name"] is "downed_skipped" or "downed_lost" or "local_death" or "spectate_target")) break;
            await sleep(1);
        }

        var down = mine.Any(e => (string?) e["name"] == "downed");
        var skipped = down ? null : mine.Where(e => (string?) e["name"] == "downed_skipped").Select(e => Text(e, "reason") ?? "?").FirstOrDefault();
        if (skipped != null) {
            await Hx.Call(backend, victim, "hero/respawn-wait", new JsonObject(), 60000);
            return DownedUp(seen with { Skipped = skipped });
        }

        // the boss with the living one, while the victim lies
        var away = new List<Boss>();
        var left = false;
        var gone = false;
        if (down) {
            for (var i = 0; i < Looks && !gone; i++) {
                left |= (await look(victim)).Scene != scene;
                var other = await look(living);
                away.Add(other.Boss);
                gone = !other.Boss.Alive;
                await sleep(1.5);
            }
        }

        mine = await Events(victim, since);
        var server_ = await Events(server, since);
        var lost = Loss(mine) ?? server_.Where(e => (string?) e["name"] == "downed_refused").Select(e => "refused: " + Text(e, "reason")).FirstOrDefault();
        seen = seen with {
            Down = down, Lost = lost, Left = left, LivingName = name, BossGone = gone, Still = away.Count >= 3 ? StillState(away) : null,
            Accepted = server_.Any(e => (string?) e["name"] == "downed_accepted"),
            Targets = mine.Where(e => (string?) e["name"] == "spectate_target").Select(e => Text(e, "target") ?? "?").ToList()
        };
        note($"{victim} down: {down}, accepted: {seen.Accepted}, watches {string.Join(", ", seen.Targets)}{(lost != null ? ", " + lost : "")}");
        if (DownedUp(seen with { Killed = false }) is { Status: Fail } early) return early;

        var shut = (await closed(victim)).Concat(await closed(living)).ToHashSet();
        var killed = await finish();
        seen = seen with { Killed = killed };
        if (!killed) return DownedUp(seen);

        var sinceKill = System.Diagnostics.Stopwatch.StartNew();
        double? opened = null;
        List<string> still = [];
        async Task Doors() {
            if (opened != null) return;
            still = (await closed(victim)).Concat(await closed(living)).Where(shut.Contains).Distinct().ToList();
            if (still.Count == 0) opened = sinceKill.Elapsed.TotalSeconds;
        }

        var up = false;
        for (var i = 0; i < 30 && !up; i++) {
            await sleep(2);
            await Doors();
            mine = await Events(victim, since);
            up = mine.Any(e => (string?) e["name"] == "got_up");
            if (Loss(mine) is { } now) {
                lost = now;
                break;
            }

            if (!up) {
                await talk(victim);
                await talk(living);
            }
        }

        // the rise ends a few seconds after the event
        await sleep(6);
        var after = await look(victim);
        var health = (int) (Hx.Num((await Status(victim))?["hero"]?["health"]) ?? 0);
        // the gates may open later than the victim is up; the count bounds it where sleeping takes no time
        for (var i = 0; i <= DoorLimit; i++) {
            await Doors();
            if (opened != null || sinceKill.Elapsed.TotalSeconds >= DoorLimit) break;
            await sleep(1);
        }

        note(opened != null ? $"doors open {opened:0} s after the kill" : $"doors still shut after the kill: {string.Join(", ", still)}");
        return DownedUp(seen with {
            Lost = lost, GotUp = up, InRoom = after.Scene == scene, Health = health, Control = after.Controllable, Hud = after.HudVisible, Closed = still, DoorSeconds = opened
        });
    }

    private static string? Loss(List<JsonObject> events) =>
        events.Where(e => (string?) e["name"] is "downed_lost" or "local_death" or "downed_left")
            .Select(e => (string?) e["name"] == "local_death" ? "dies for real" : $"{(string?) e["name"]}: {Text(e, "reason")}").FirstOrDefault();

    /// <summary>The wipe: the victim down, then the other too. Both must be back with control afterwards. Writes nothing while they die.</summary>
    public async Task<Step> Wipe(string victim, string other) {
        var downs = new List<bool> { await die(victim) };
        await sleep(4);
        downs.Add(downs[0] && await die(other));
        var names = new[] { victim, other };
        if (!downs.All(d => d)) return Wiped(names.Select((n, i) => new Woken(n, i < downs.Count && downs[i], false, false, false, false, false)).ToList());

        var waits = await Task.WhenAll(names.Select(n => Hx.Call(backend, n, "hero/respawn-wait", new JsonObject(), 90000)));
        await sleep(4);
        var woken = new List<Woken>();
        for (var i = 0; i < names.Length; i++) {
            var side = await look(names[i]);
            woken.Add(new Woken(names[i], true, Hx.Ok(waits[i]) && !side.Dead, (bool?) Hx.R(waits[i])?["atBench"] == true, side.Controllable, side.Playing, side.HudVisible));
        }

        return Wiped(woken);
    }
}
