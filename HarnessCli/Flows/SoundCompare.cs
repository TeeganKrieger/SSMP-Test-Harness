using System.Text.RegularExpressions;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

internal sealed class SoundConfig {
    /// <summary>Two games may play the same sound this far apart: 0.3 s plus the trip over the net.</summary>
    public double TolSec = 0.5;
    /// <summary>Loudness after distance below this counts as not heard; a sound is called missing only where it would be twice this.</summary>
    public double Audible = 0.03;
    public double LoopSec = 2, CueSec = 3, AtPlayer = 2, LoudRatio = 2, LoudDiff = 0.15;
}

internal sealed class SoundResult {
    /// <summary>What differs, in plain words; and what was seen but is no verdict.</summary>
    public readonly List<string> Differs = new(), Notes = new();
    public double SecondsBoth;
    public int Judged, Personal, AtPlayer, OutOfEarshot;
    public string? Cannot;
    public string Verdict => Cannot != null ? "cannot judge: " + Cannot : Differs.Count == 0 ? "ok" : "differs: " + string.Join("; ", Differs);
    public int ExitCode => Cannot != null ? 2 : Differs.Count == 0 ? 0 : 1;
}

/// <summary>Two sound logs of the same stretch of time (host's clock): what one game played audibly and the other did not. See README "Sound check".</summary>
internal static class SoundCompare {
    private const long Step = 250;
    private static readonly string[] Names = ["host", "client"];
    private static readonly Regex Variant = new(@"(\s*\(\d+\)|[ _\-]*\d+[a-hA-H]?|[ _\-][a-hA-H])+$", RegexOptions.Compiled);

    /// <summary>Numbered variants of one sound are one family.</summary>
    internal static string Base(string clip) => Variant.Replace(clip, "") is { Length: > 0 } b ? b : clip;

    private sealed class Side {
        public required List<SoundEvent> All;
        public required List<SoundEvent> At;
        public long End;

        /// <summary>This game's ears then: null when it was not playing, muted, or not being recorded.</summary>
        public SoundEvent? Ears(long t) {
            int lo = 0, hi = At.Count - 1;
            if (hi < 0) return null;
            while (lo < hi) {
                var mid = (lo + hi) / 2;
                if (At[mid].t < t) lo = mid + 1;
                else hi = mid;
            }

            var best = lo > 0 && t - At[lo - 1].t <= At[lo].t - t ? At[lo - 1] : At[lo];
            return Math.Abs(best.t - t) <= 600 && best.state == "PLAYING" && best.vol > 0 ? best : null;
        }
    }

    private static double Hears(SoundEvent e, SoundEvent ears) {
        var d = Math.Sqrt((e.x - ears.lx) * (e.x - ears.lx) + (e.y - ears.ly) * (e.y - ears.ly) + (e.z - ears.lz) * (e.z - ears.lz));
        return SoundEvent.Gain(e.vol, e.blend, e.rolloff, e.min, e.max, d) * ears.vol;
    }

    private static string S(double seconds) => Hx.F(Math.Round(seconds, 1)) + " s";

    public static SoundResult Run(IReadOnlyList<SoundEvent> host, IReadOnlyList<SoundEvent> client, SoundConfig cfg) {
        var res = new SoundResult();
        Side Make(IReadOnlyList<SoundEvent> list) {
            var at = list.Where(e => e.kind == "at").OrderBy(e => e.t).ToList();
            return new Side { All = list.OrderBy(e => e.t).ToList(), At = at, End = at.Count > 0 ? at[^1].t : 0 };
        }
        var sides = new[] { Make(host), Make(client) };
        if (sides.Any(s => s.At.Count == 0)) {
            res.Cannot = "a game logged nothing";
            return res;
        }

        long start = sides.Max(s => s.At[0].t), end = sides.Min(s => s.End);
        bool Both(long t) => sides[0].Ears(t) is { } a && sides[1].Ears(t) is { } b && a.scene == b.scene;
        for (var t = start; t <= end; t += Step)
            if (Both(t)) res.SecondsBoth += Step / 1000.0;
        if (res.SecondsBoth < 3) {
            res.Cannot = $"both games were playing in the same room for only {S(res.SecondsBoth)}";
            return res;
        }

        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in host.Concat(client))
            if (e.table.Length > 0) tables[e.clip] = e.table;
        // a table holds for the whole name stem: not every pick of a variant was seen
        var stems = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (clip, table) in tables.OrderBy(p => p.Key, StringComparer.Ordinal)) stems.TryAdd(Base(clip), table);
        string Family(SoundEvent e) => tables.TryGetValue(e.clip, out var table) || stems.TryGetValue(Base(e.clip), out table) ? table : Base(e.clip);

        var sounds = sides.Select(s => s.All.Where(e => e.kind is "shot" or "play" or "loop").ToList()).ToArray();
        res.Personal = sounds.Sum(l => l.Count(e => e.who.Length > 0));
        foreach (var list in sounds) list.RemoveAll(e => e.who.Length > 0);
        var families = sounds.SelectMany(l => l).Select(Family).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();
        // shots heard on both: first within a family, then what one source played at the same instant (each game picks its own random line)
        var used = new HashSet<SoundEvent>(ReferenceEqualityComparer.Instance);
        var shots = sounds.Select(l => l.Where(e => e.kind != "loop").ToList()).ToArray();
        var pairs = Pair(shots, used, (a, b) => Family(a) == Family(b), cfg);
        foreach (var (a, b) in Pair(shots, used, SameSource, cfg)) {
            var note = $"one source, one instant: host '{a.clip}', client '{b.clip}': taken as each game's own random pick";
            if ((a.gain >= cfg.Audible || b.gain >= cfg.Audible) && !res.Notes.Contains(note)) {
                res.Judged++;
                res.Notes.Add(note);
            }
        }

        foreach (var family in families) {
            var mine = sounds.Select(l => l.Where(e => Family(e) == family).ToList()).ToArray();
            var loud = new List<(double host, double client)>();
            foreach (var (a, b) in pairs.Where(p => Family(p.Item1) == family)) {
                if (a.gain < cfg.Audible && b.gain < cfg.Audible) continue;
                res.Judged++;
                loud.Add((a.vol, b.vol));
            }

            Shots(res, sides, mine.Select(l => l.Where(e => e.kind != "loop").ToList()).ToArray(), mine, family, used, Both, cfg);
            Loops(res, sides, mine.Select(l => l.Where(e => e.kind == "loop").ToList()).ToArray(), mine, family, loud, start, end, Both, cfg);
            if (loud.Count >= 2) {
                var ratios = loud.Select(p => (p.client + 0.001) / (p.host + 0.001)).OrderBy(r => r).ToList();
                var ratio = ratios[ratios.Count / 2];
                var diff = loud.Select(p => p.client - p.host).OrderBy(d => d).ElementAt(loud.Count / 2);
                if ((ratio >= cfg.LoudRatio || ratio <= 1 / cfg.LoudRatio) && Math.Abs(diff) >= cfg.LoudDiff)
                    res.Differs.Add($"much {(ratio > 1 ? "louder" : "quieter")} on the client: {family} (volume {Hx.F(Math.Round(loud.Average(p => p.client), 2))} against {Hx.F(Math.Round(loud.Average(p => p.host), 2))})");
            }
        }

        Cues(res, sides, start, end, Both, cfg);
        if (res.Judged == 0 && res.Differs.Count == 0) res.Cannot = "nothing audible from others was played in either game";
        return res;
    }

    private static List<(SoundEvent, SoundEvent)> Pair(List<SoundEvent>[] shots, HashSet<SoundEvent> used, Func<SoundEvent, SoundEvent, bool> same, SoundConfig cfg) {
        var tol = (long) (cfg.TolSec * 1000);
        var res = new List<(SoundEvent, SoundEvent)>();
        foreach (var (a, b) in shots[0].SelectMany(a => shots[1].Where(b => Math.Abs(a.t - b.t) <= tol && same(a, b)).Select(b => (a, b))).OrderBy(p => Math.Abs(p.a.t - p.b.t))) {
            if (used.Contains(a) || used.Contains(b)) continue;
            used.Add(a);
            used.Add(b);
            res.Add((a, b));
        }

        return res;
    }

    private static string Source(SoundEvent e) => e.path[(e.path.LastIndexOf('/') + 1)..];

    /// <summary>A pooled player that any sound of the game goes through.</summary>
    private static bool Pooled(SoundEvent e) => Source(e).StartsWith("Audio Player", StringComparison.Ordinal);

    /// <summary>The same object of the game, not a pooled player, and clips of one owner ("Lace_giggle", "Lace_short_laugh").</summary>
    private static bool SameSource(SoundEvent a, SoundEvent b) =>
        Source(a).Length > 0 && Source(a) == Source(b) && !Pooled(a) && a.clip.Split(' ', '_', '-')[0] == b.clip.Split(' ', '_', '-')[0];

    /// <summary>Played by a pooled player of the game in which the harness had just hit something (entities/damage).</summary>
    private static bool HarnessHit(SoundEvent e, Side side) => Pooled(e) && side.All.Any(h => h.kind == "hit" && e.t >= h.t - 100 && e.t <= h.t + 500);

    private static void Shots(SoundResult res, Side[] sides, List<SoundEvent>[] shots, List<SoundEvent>[] all, string family, HashSet<SoundEvent> used,
        Func<long, bool> both, SoundConfig cfg) {
        var tol = (long) (cfg.TolSec * 1000);
        var alone = new int[2];
        var judged = new int[2];
        var byHit = new int[2];
        for (var side = 0; side < 2; side++) {
            var other = sides[1 - side];
            foreach (var e in shots[side]) {
                if (e.gain < cfg.Audible || !both(e.t) || !both(e.t - tol) || !both(e.t + tol)) continue;
                if (used.Contains(e)) {
                    judged[side]++;
                    continue;
                }

                if (Hears(e, other.Ears(e.t)!) < 2 * cfg.Audible) {
                    res.OutOfEarshot++;
                    continue;
                }

                var me = sides[side].Ears(e.t)!;
                if (Math.Abs(e.x - me.hx) <= cfg.AtPlayer && Math.Abs(e.y - me.hy) <= cfg.AtPlayer) {
                    res.AtPlayer++;
                    continue;
                }

                // a loop of the same family on the other side covers it
                if (all[1 - side].Any(o => o.kind == "loop" && o.t - tol <= e.t && (o.t1 == 0 || o.t1 + tol >= e.t))) continue;
                if (HarnessHit(e, sides[side])) {
                    byHit[side]++;
                    continue;
                }

                judged[side]++;
                alone[side]++;
                res.Judged++;
            }
        }

        for (var side = 0; side < 2; side++)
            if (byHit[side] > 0) res.Notes.Add($"{family}: {byHit[side]} on the {Names[side]} only, right after a harness hit there (entities/damage): made by the test, no verdict");
        if (alone[0] + alone[1] == 0) return;
        for (var side = 0; side < 2; side++) {
            var (n, o) = (alone[side], alone[1 - side]);
            if (n == 0) continue;
            var what = side == 0 ? "missing on the client" : "extra on the client";
            if (all[1 - side].Count == 0) res.Differs.Add($"{what}: {family} ({n} of {judged[side]} times; the {Names[1 - side]} never played it)");
            else if (n >= 2 && o == 0 && n * 4 >= judged[side]) res.Differs.Add($"{what}: {family}, {n} of {judged[side]} times");
            else res.Notes.Add($"{family}: {n} of {judged[side]} on the {Names[side]} without a partner within {S(cfg.TolSec)} (random or out of step?)");
        }
    }

    private static void Loops(SoundResult res, Side[] sides, List<SoundEvent>[] loops, List<SoundEvent>[] all, string family, List<(double, double)> loud,
        long start, long end, Func<long, bool> both, SoundConfig cfg) {
        if (loops[0].Count + loops[1].Count == 0) return;
        var tol = (long) (cfg.TolSec * 1000);
        SoundEvent? On(int side, long t, long slack) =>
            loops[side].FirstOrDefault(e => e.t - slack <= t && (e.t1 == 0 ? sides[side].End : e.t1) + slack >= t && e.gain >= cfg.Audible);
        var overlapped = 0.0;
        var pair = (0.0, 0.0);
        for (var side = 0; side < 2; side++) {
            var other = 1 - side;
            long from = 0, longest = 0, longFrom = 0, longTo = 0, total = 0, sum = 0;
            var toEnd = false;
            for (var t = start; t <= end + Step; t += Step) {
                var lacks = false;
                if (t <= end && both(t) && On(side, t, 0) is { } e) {
                    if (On(other, t, tol) is { } o) {
                        if (side == 0) {
                            overlapped += Step / 1000.0;
                            pair = (e.vol, o.vol);
                        }
                    } else if (Hears(e, sides[other].Ears(t)!) >= 2 * cfg.Audible) lacks = true;

                    total += Step;
                }

                if (lacks) {
                    if (from == 0) from = t;
                    sum += Step;
                } else if (from != 0) {
                    if (t - from > longest) (longest, longFrom, longTo) = (t - from, from, t);
                    toEnd |= t > end && t - from >= cfg.LoopSec * 1000;
                    from = 0;
                }
            }

            if (total > 0) res.Judged++;
            if (longest < cfg.LoopSec * 1000) continue;
            var had = all[other].Any(e => e.t <= longFrom + tol);
            if (all[other].Count == 0)
                res.Differs.Add($"loop {(side == 0 ? "missing on" : "extra on")} the client: {family} ({S(sum / 1000.0)}; the {Names[other]} never played it)");
            else if (toEnd && had)
                res.Differs.Add($"loop never stops on the {Names[side]}: {family} (still playing at the end, {S(sum / 1000.0)} after the {Names[other]}'s had stopped)");
            else res.Differs.Add($"loop {family}: only the {Names[side]} has it for {S(longest / 1000.0)} at a stretch");
        }

        if (overlapped >= cfg.LoopSec) {
            // twice, so that one long loop says as much as two one-shots
            loud.Add(pair);
            loud.Add(pair);
        }
    }

    private static void Cues(SoundResult res, Side[] sides, long start, long end, Func<long, bool> both, SoundConfig cfg) {
        var names = sides.SelectMany(s => s.All).Where(e => e.kind is "cue" or "snap").Select(e => (e.kind, e.who)).Distinct().OrderBy(k => k.who, StringComparer.Ordinal);
        foreach (var (kind, who) in names) {
            var values = sides.Select(s => s.All.Where(e => e.kind == kind && e.who == who).ToList()).ToArray();
            string? Now(int side, long t) => values[side].LastOrDefault(e => e.t <= t)?.clip;
            long run = 0, longest = 0;
            (string, string) worst = default;
            for (var t = start; t <= end; t += Step) {
                if (both(t) && Now(0, t) is { } a && Now(1, t) is { } b && a != b) {
                    run += Step;
                    if (run > longest) (longest, worst) = (run, (a, b));
                } else run = 0;
            }

            if (longest < cfg.CueSec * 1000) continue;
            var text = kind == "cue" ? $"{who} different" : $"mixer {who} set differently";
            var line = $"{text}: host '{worst.Item1}', client '{worst.Item2}' for {S(longest / 1000.0)}";
            // other mixers carry each player's own state (low health, a menu)
            if (kind == "cue" || who.Contains("Music", StringComparison.OrdinalIgnoreCase) || who.Contains("Atmos", StringComparison.OrdinalIgnoreCase)) res.Differs.Add(line);
            else res.Notes.Add(line);
        }
    }
}
