using System.Globalization;
using System.Text.RegularExpressions;
namespace HarnessCli.Flows;

/// <summary>
/// What fight-batch makes of what it saw. Pure. PASS = observed and right, FAIL = observed and wrong (the mod's), NOT TESTED = the harness could not get there
/// (never a fault of the mod). <see cref="Step.Partial"/>: only part of what the ledger check covers was looked at.
/// </summary>
internal static class FightRules {
    public const string Pass = "PASS", Fail = "FAIL", NotTested = "NOT TESTED";
    public const double PositionLimit = 4;

    internal sealed class Step {
        public string Status { get; set; } = NotTested;
        public string Note { get; set; } = "";
        public bool Partial { get; set; }
        public List<string> Evidence { get; set; } = new();
    }

    internal sealed record Boss(bool Present, bool Alive, int Hp, int InitHp, double X, double Y, string State, string? SsmpId, int Copies, bool Invincible = false) {
        public static readonly Boss None = new(false, false, 0, 0, 0, 0, "", null, 0);
    }

    internal sealed record Side(string Name, string Scene, bool Playing, bool Controllable, bool Dead, double X, double Y, bool SceneHost, bool HudVisible, bool? InView, Boss Boss,
        bool Displaced = false);

    /// <summary>Fights that end with a talk or a Bind prompt: the game holds the players until somebody answers it, which the batch does not.</summary>
    public static readonly HashSet<string> EndsInPrompt = new(StringComparer.Ordinal) { "tormentedtrobbio", "grandmothersilk" };

    public const string WaitsForPrompt = "waits for a prompt (talk or Bind)";

    /// <summary>The players a flow's arena step set down at another height than they stood at, from its log.</summary>
    public static IEnumerable<string> MovedInHeight(string log) =>
        Regex.Matches(log, @"arena (\S+): MOVED from \([-\d.]+,(-?[\d.]+)\).*? on floor y (-?[\d.]+)").Where(m =>
            Math.Abs(double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) + Arena.FootToCentre - double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) > HeightFit)
            .Select(m => m.Groups[1].Value);

    /// <summary>Says of body findings that the kill happened where a player's camera did not look.</summary>
    public static IReadOnlyList<string> MarkOffScreen(IReadOnlyList<string> lines, IReadOnlyList<string> unseen) =>
        unseen.Count == 0 ? lines : lines.Select(l => l.StartsWith("corpse/body", StringComparison.Ordinal) ? $"{l} (kill off screen on {string.Join(" and ", unseen)})" : l).ToList();

    /// <summary>A placement that leaves a hero more than this off in height is not where they stood.</summary>
    public const double HeightFit = 1.5;

    public const string NotPutBack = "could not be put back into the arena";

    /// <summary>The camera can trail a hero the tool itself has just set down at another height: that says nothing about the mod.</summary>
    private static string Unframed(Side s) => $"{s.Name}: camera not on the player after the tool set them down at another height";

    public static Step Ok(string note, bool partial = false) => new() { Status = Pass, Note = note, Partial = partial };
    public static Step Bad(string note) => new() { Status = Fail, Note = note };
    public static Step Skip(string note) => new() { Status = NotTested, Note = note };

    /// <summary>Two halves of one check (client and host): a fault in either counts; one half untested makes the other partial.</summary>
    public static Step Both(Step a, Step b) {
        var evidence = a.Evidence.Concat(b.Evidence).ToList();
        var r = a.Status == Fail ? Bad(a.Note) : b.Status == Fail ? Bad(b.Note)
            : a.Status == Pass && b.Status == Pass ? Ok($"{a.Note}; {b.Note}", a.Partial || b.Partial)
            : a.Status == Pass ? Ok($"{a.Note}; not tested: {b.Note}", true)
            : b.Status == Pass ? Ok($"{b.Note}; not tested: {a.Note}", true)
            : Skip(a.Note == b.Note ? a.Note : $"{a.Note}; {b.Note}");
        r.Evidence = evidence;
        return r;
    }

    public static Step Start(Side host, Side client, string scene, bool fighting, bool forced, bool titleHost, bool titleClient) {
        foreach (var s in new[] { host, client })
            if (s.Scene != scene) return Skip($"{s.Name} did not reach the arena (in {s.Scene})");
        if (!fighting)
            return Skip("the fight did not start (harness or this save)" + (host.Boss.Alive != client.Boss.Alive ? $"; boss seen on {(host.Boss.Alive ? host : client).Name} only" : ""));
        if (!host.Boss.Alive && !client.Boss.Alive) return Skip("no living boss with health found after the start");
        if (host.Boss.Alive != client.Boss.Alive) return Bad($"boss on {(host.Boss.Alive ? host : client).Name} only");
        if (titleHost != titleClient) return Bad($"boss title shown on {(titleHost ? host : client).Name} only");
        var how = forced ? "forced start" : "starts by itself";
        return titleHost ? Ok($"{how}, boss and title on both", forced) : Ok($"{how}, boss on both; title not observed", true);
    }

    public static Step Fight(IReadOnlyList<(Side host, Side client)> samples) {
        var both = samples.Where(s => s.host.Boss.Alive && s.client.Boss.Alive).ToList();
        var one = samples.Count(s => s.host.Boss.Alive != s.client.Boss.Alive);
        if (one >= 2) return Bad($"boss on only one game in {one} of {samples.Count} looks");
        if (both.Count < 3) return Skip("the boss was not there long enough to compare");
        var gaps = both.Select(s => Math.Sqrt(Math.Pow(s.host.Boss.X - s.client.Boss.X, 2) + Math.Pow(s.host.Boss.Y - s.client.Boss.Y, 2))).ToList();
        if (gaps.Count(g => g > PositionLimit) * 2 > gaps.Count) return Bad($"boss apart on the two games (up to {Hx.F(gaps.Max())} units)");
        for (var i = 1; i < both.Count; i++)
            if (both[i - 1].host.Boss.Hp != both[i - 1].client.Boss.Hp && both[i].host.Boss.Hp != both[i].client.Boss.Hp)
                return Bad($"boss health differs: {both[i].host.Boss.Hp} and {both[i].client.Boss.Hp}");
        // the copy's state machines are off: what it does shows on the scene host
        var real = both.Select(s => s.host.SceneHost ? s.host.Boss : s.client.Boss).ToList();
        if (StillState(real) is { } state) return NeverWoke(state);
        return Ok($"position within {Hx.F(gaps.Max())} units, same health; attack animations not checked", true);
    }

    /// <summary>A boss may rest, hide or summon in one state for a while: only this long without a change counts as standing still.</summary>
    public const int StillSeconds = 15;

    /// <summary>Same place and same state in every look. A copy shows no state, so a look without one says nothing about it.</summary>
    public static bool Frozen(IReadOnlyList<Boss> samples) =>
        samples.Select(b => (Math.Round(b.X, 1), Math.Round(b.Y, 1))).Distinct().Count() <= 1 && samples.Select(b => b.State).Where(s => s.Length > 0).Distinct().Count() <= 1;

    /// <summary>The state a living boss stands still in; null when it moves, or there is not enough to say so.</summary>
    public static string? StillState(IReadOnlyList<Boss> samples) =>
        samples.Count < 3 || samples.Any(b => !b.Alive) || !Frozen(samples) ? null : samples.Select(b => b.State).LastOrDefault(s => s.Length > 0) ?? "unknown";

    /// <summary>The boss as it is run: that of the scene host.</summary>
    public static Boss Real(Side host, Side client) => host.SceneHost || !client.SceneHost ? host.Boss : client.Boss;

    public static Step NeverWoke(string state) => Skip($"boss never woke (stood in state '{state}')");

    public static string StoodStill(string when, string state) => $"{when} the boss stands still (state '{state}')";

    /// <summary>One player's hits: health before and after on both games.</summary>
    public static Step Damage(string hitter, Side hostBefore, Side clientBefore, Side hostAfter, Side clientAfter, bool everVulnerable) {
        if (!hostBefore.Boss.Alive || !clientBefore.Boss.Alive) return Skip($"no boss to hit for {hitter}");
        var h = hostAfter.Boss.Hp < hostBefore.Boss.Hp;
        var c = clientAfter.Boss.Hp < clientBefore.Boss.Hp;
        if (h && c) return Ok($"{hitter}'s hits count on both");
        if (h || c) return Bad($"{hitter}'s hit lowers health on {(h ? hostAfter : clientAfter).Name} only");
        return everVulnerable ? Bad($"{hitter}'s hits lower the boss health on neither game") : Skip($"the boss could not be hurt while {hitter} tried");
    }

    private static string? Unwell(Side s) =>
        !s.Playing || !s.Controllable ? $"{s.Name} has no control" : !s.HudVisible ? $"{s.Name} has no health display" : s.InView == false && !s.Displaced ? $"{s.Name}: camera not on the player" : null;

    private static bool WasReset(int before, Boss now) => now.InitHp > 0 && before < now.InitHp * 0.9 && now.Hp >= now.InitHp;

    /// <param name="stillAway">State the boss stood in for the whole time the victim was away, else null.</param>
    /// <param name="stillAfter">State the boss stands still in since the victim is back, else null. It was moving before the death.</param>
    public static Step Death(string victim, int hpBefore, bool died, bool respawned, Side after, Side other, IReadOnlyList<string> doors, string? stillAway = null, string? stillAfter = null,
        bool placed = true) {
        if (!died) return Skip($"could not get {victim} killed");
        // the other death modes of the mod keep the player in the room, hidden
        if (!respawned && !after.Dead && after.Scene == other.Scene) return Skip($"{victim} stayed in the room after dying (spectating? this check expects normal mode)");
        if (!respawned) return Bad($"{victim} does not come back after dying");
        if (after.Scene != other.Scene) return Skip($"{victim} could not be brought back to the arena");
        if (!after.Boss.Alive || !other.Boss.Alive) return Bad($"after {victim} died and returned, the boss is gone on {(after.Boss.Alive ? other : after).Name}");
        if (after.Boss.Hp != other.Boss.Hp) return Bad($"after {victim}'s death boss health differs: {after.Boss.Hp} and {other.Boss.Hp}");
        if (WasReset(hpBefore, other.Boss)) return Bad($"boss health reset after {victim} died ({hpBefore} to {other.Boss.Hp})");
        if (stillAway != null) return Bad(StoodStill($"while {victim} was dead", stillAway));
        // what follows is about a hero who stands in the arena again
        if (!placed) return Skip($"{victim} {NotPutBack}");
        if (stillAfter != null) return Bad(StoodStill($"after {victim} died and returned", stillAfter));
        if (Unwell(after) is { } w) return Bad("after returning " + w);
        if (doors.Count > 0) return Bad($"doors differ after {victim} returned");
        if (after is { InView: false, Displaced: true }) return Skip(Unframed(after));
        return Ok($"{victim} dies and returns, boss health {hpBefore} to {after.Boss.Hp} on both");
    }

    public static Step Takeover(int hpBefore, bool becameHost, IReadOnlyList<Side> alone, Side back, Side stayed, double? trafficBefore, double? trafficAfter,
        bool placed = true) {
        if (!becameHost) return Bad("nobody takes the boss over when the host leaves");
        if (alone.Count < 5) return Skip("too few looks at the player who stayed");
        if (alone.Any(s => !s.Boss.Alive)) return Bad("the boss is gone for the player who stayed");
        if (WasReset(hpBefore, alone[0].Boss)) return Bad($"boss health reset on host change ({hpBefore} to {alone[0].Boss.Hp})");
        if (StillState(alone.Select(s => s.Boss).ToList()) is { } state) return Bad($"the boss stands still after the host left (state '{state}')");
        if (trafficBefore is { } b && trafficAfter is { } a && a > 100 && a > 3 * Math.Max(b, 1)) return Bad($"network traffic jumps after the host change ({Hx.F(b)} to {Hx.F(a)})");
        if (back.Scene != stayed.Scene) return Skip("the host could not be brought back");
        if (!placed) return Skip($"the host {NotPutBack}");
        if (!back.Boss.Alive || !stayed.Boss.Alive) return Bad("after the host came back the boss is not on both");
        if (back.Boss.Copies > 1 || stayed.Boss.Copies > 1) return Bad("two bosses after the host came back");
        if (back.Boss.SsmpId != stayed.Boss.SsmpId) return Bad("the two players see different bosses after the host came back");
        if (back.Boss.Hp != stayed.Boss.Hp) return Bad($"boss health differs after the host came back: {back.Boss.Hp} and {stayed.Boss.Hp}");
        if (back.SceneHost == stayed.SceneHost) return Bad(back.SceneHost ? "both games run the boss" : "neither game runs the boss");
        return Ok($"fights on after host change, health {hpBefore} to {alone[0].Boss.Hp}; same boss on return");
    }

    /// <summary>After the harness's kill. Judged by what both games show, not by the kill flow's verdict.</summary>
    public static Step Kill(string killer, Side host, Side client, IReadOnlyList<string> stillClosed, IReadOnlyList<string> arenaDiffs, bool? flagHost, bool? flagClient, string flowNote,
        bool endsInPrompt = false) {
        var real = host.SceneHost ? host : client;
        var other = host.SceneHost ? client : host;
        if (real.Boss.Alive) return Skip($"could not finish the kill by {killer} (health left {real.Boss.Hp}){flowNote}");
        if (other.Boss.Alive) return Bad($"killed by {killer}: boss still alive on {other.Name}");
        if (endsInPrompt && new[] { host, client }.FirstOrDefault(s => !s.Controllable) is { } held) return Skip($"{held.Name} {WaitsForPrompt}");
        foreach (var s in new[] { host, client })
            if (Unwell(s) is { } w) return Bad("after the kill " + w);
        if (stillClosed.Count > 0) return Bad($"doors stay shut after the kill ({stillClosed.Count}): {string.Join(", ", stillClosed.Select(DoorName))}");
        if (arenaDiffs.Count > 0) return Bad("after the kill: " + arenaDiffs[0]);
        if (flagHost != flagClient) return Bad($"defeat saved for {(flagHost == true ? host : client).Name} only");
        foreach (var s in new[] { host, client })
            if (s is { InView: false, Displaced: true }) return Skip("after the kill " + Unframed(s));
        return Ok($"killed by {killer}: dead on both, doors open, control back" + (flagHost == false ? "; defeat not yet saved" : ""));
    }

    /// <summary>The last two parts of a door's path say which it is.</summary>
    private static string DoorName(string path) => string.Join("/", path.Split('/').TakeLast(2));

    /// <summary>Doors open with an animation, and a kill far off screen is seen late: how long shut ones get before they count.</summary>
    public const int DoorSeconds = 15;

    /// <summary>The doors of <paramref name="shut"/> that are still closed, looked at again after <see cref="DoorSeconds"/>.</summary>
    public static async Task<List<string>> StillShut(Func<Task<List<string>>> closed, IReadOnlySet<string> shut, Func<int, Task> wait) {
        var still = (await closed()).Where(shut.Contains).Distinct().ToList();
        if (still.Count == 0) return still;
        await wait(DoorSeconds);
        return (await closed()).Where(shut.Contains).Distinct().ToList();
    }

    /// <summary>One player after the kill, trying to get out of the room the normal way.</summary>
    /// <param name="Out">No longer in the boss's scene.</param>
    /// <param name="How">For a player who got out: how.</param>
    /// <param name="Placed">The walker could not walk there; put next to the exit first (never past a closed gate).</param>
    /// <param name="OnlyUp">The room's only exits are above: the walker cannot be expected to use them.</param>
    internal sealed record Leaver(string Name, bool Out, string How, bool Placed, double X, double Y, bool Controllable, IReadOnlyList<string> ClosedGates, bool OnlyUp,
        string? Misplaced = null);

    public const int LeaveSeconds = 60;

    /// <summary>A hero set down beside a gate stands there: near in x, and near the gate's height (a gate's point is its middle, the floor a bit lower).</summary>
    public static bool NextTo(double x, double y, double wantedX, double gateY) => Math.Abs(x - wantedX) <= 4 && Math.Abs(y - gateY) <= 4;

    public static Step Exit(Leaver host, Leaver client, bool endsInPrompt = false) {
        Step One(Leaver l) {
            if (l.Out) return Ok($"{l.Name} {l.How}", l.Placed);
            var where = $"{l.Name} at ({Hx.F(l.X)},{Hx.F(l.Y)}), {(l.Controllable ? "in control" : "no control")}, closed gates: {(l.ClosedGates.Count == 0 ? "none" : string.Join(", ", l.ClosedGates))}";
            if (endsInPrompt && !l.Controllable) return Skip($"{l.Name} {WaitsForPrompt}: {where}");
            if (l.Misplaced is { } gate && l.ClosedGates.Count == 0) return Skip($"{l.Name} could not be set down next to {gate}: {where}");
            if (l.OnlyUp && l.Controllable && l.ClosedGates.Count == 0) return Skip($"the only way out is up, which the walker cannot do: {where}");
            return Bad($"stuck: {l.Name} could not leave within {LeaveSeconds} s; {where}");
        }

        var (a, b) = (One(host), One(client));
        if (a.Status == Fail && b.Status == Fail) return Bad($"{a.Note}; {client.Name} too, at ({Hx.F(client.X)},{Hx.F(client.Y)})");
        return Both(a, b);
    }

    public const string NoFlag = "this boss has no defeat flag: a beaten room cannot be told from a fresh one";
    public const string SetByTool = "defeat flag set by the tool, the game saves it only after a later step";

    /// <param name="byTool">The tool saved the defeat: a room that then looks wrong may be the game's own later step missing, so it is not judged as a fault.</param>
    public static Step Room(bool? flagHost, Side host, Side client, string scene, IReadOnlyList<string> closed, bool byTool = false) {
        var step = Beaten(flagHost, host, client, scene, closed);
        if (!byTool || step.Status == NotTested) return step;
        return step.Status == Pass ? Ok($"{step.Note} ({SetByTool})", true) : Skip($"{SetByTool}; {step.Note}");
    }

    private static Step Beaten(bool? flagHost, Side host, Side client, string scene, IReadOnlyList<string> closed) {
        if (flagHost != true) return Skip("the defeat was not saved (some bosses do that later)");
        if (host.Scene != scene || client.Scene != scene) return Skip("could not enter the room again");
        if (host.Boss.Alive || client.Boss.Alive) return Bad($"boss is back on {(host.Boss.Alive ? host : client).Name} after re-entering");
        if (closed.Count > 0) return Bad("doors shut on re-entering");
        return Ok("re-entry: no boss, doors open for both; music not checked", true);
    }

    public static Step Reward(bool? flagHost, bool? flagClient, IReadOnlyDictionary<string, (bool? host, bool? client)> rewards, bool byTool = false) {
        var step = Given(flagHost, flagClient, rewards);
        if (!byTool) return step;
        // a flag the tool set says nothing about the saving, and a missing reward may belong to the game's later step
        return step.Status == Pass && rewards.Count > 0 ? Ok($"{step.Note} ({SetByTool})", true) : Skip($"{SetByTool}: nothing to say about the reward");
    }

    private static Step Given(bool? flagHost, bool? flagClient, IReadOnlyDictionary<string, (bool? host, bool? client)> rewards) {
        if (flagHost == null || flagClient == null) return Skip("no defeat flag read (none for this boss, or the game did not get that far)");
        if (flagHost != flagClient) return Bad("defeat saved for one player only");
        if (flagHost != true) return Skip("the defeat was not saved during the test");
        if (rewards.Count == 0) return Ok("defeat saved for both; rewards not checked (no data)", true);
        var missing = rewards.Where(r => r.Value.host != true || r.Value.client != true).Select(r => r.Key).ToList();
        return missing.Count > 0 ? Bad($"reward not given to both ({missing.Count})") : Ok("defeat saved and reward given to both");
    }
}
