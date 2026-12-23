using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

// Pure comparing logic of `harness visual-check` (no I/O, no clock): two lists of samples in, findings out. Selftested in VisualSelfTest.cs.

/// <summary>Thresholds. Seconds and world units unless stated otherwise.</summary>
internal sealed class VisualConfig {
    public double DurationSec = 1.5, ParticleSec = 3;
    /// <summary>Samples of the two games at most this far apart can be a pair.</summary>
    public double PairSec = 0.3;
    /// <summary>How late a game may show what another does: a difference that a sample this much earlier (or later on the other side) removes is latency.</summary>
    public double LagSec = 0.4;
    /// <summary>A thing lasts differently when it is this much and this many times longer in one game, this often; or once, still on after this long.</summary>
    public double LastsSec = 1.5, LastsFactor = 2, NeverSec = 10;
    public int LastsTimes = 2;
    /// <summary>A name under a parent in one game only is the parentless name of the other when this share of the sightings meet (this near, this close in time).</summary>
    public double SameThingDist = 5, SameThingSec = 1.2, SameThingShare = 0.8;
    /// <summary>A difference not seen for longer than this starts again.</summary>
    public double GapSec = 1.2;
    public double SettleSec = 2;
    public double PosTol = 1.0, SpeedFactor = 0.35, SpeedCap = 30, ZTol = 1.0, AlphaTol = 0.25, ScaleRatio = 1.3, Inset = 0.5;
    /// <summary>Same object (history of one side, or one lasting difference) if it moved at most this far between two samples.</summary>
    public double TrackDist = 6;
    public double AnimSec = 1.0, FadeMax = 0.05;
    /// <summary>Cameras closer than this count as the same view (images are compared).</summary>
    public double ViewDist = 0.2;
    /// <summary>A tile differs when the mean difference of its cells (luminance 0..255) is above this.</summary>
    public double TileTol = 18;
    public double HeroRadius = 2.5;
    /// <summary>One-sided effects: an episode ends after this long unseen; this many are needed; the same name within this far on the other side is the same thing.</summary>
    public double EpisodeGap = 1.5, TwinDist = 2;
    public int Episodes = 3;
    public bool OneSidedSprites = true;
    /// <summary>Out-of-step appearances (<see cref="VisualTiming"/>): off by more than this in seconds or units; partners at most MatchSec apart; only things
    /// visible up to ShortSec, further than OwnDist from any hero; at least OffShare of a kind's appearances off.</summary>
    public bool Timing = true;
    /// <summary>Use the activation logs when both recordings have one. "Aims at own player": ends within AimDist of that game's own hero, the two ends
    /// more than AimApart from each other.</summary>
    public bool Log = true;
    public double AimDist = 3, AimApart = 3;
    public double TimeTol = 0.6, PlaceTol = 1.5, FallStep = 12, MatchSec = 3, ShortSec = 4, OwnDist = 3, OffShare = 0.34, HeroesFar = 10, RoomSec = 3, MoveMin = 0.5, ChurnSec = 3, SameTol = 0.6;
    public int ChurnTimes = 4, Swarm = 6;
    /// <summary>OffShare with activation logs: chance differences are rare there.</summary>
    public double LogOffShare = 0.2;
    /// <summary>Largest difference of the camera zoom for which a hero without input still sees a normal view; below this share of compared pairs the result is incomplete.</summary>
    public double ZoomTol = 0.05, MinCompared = 0.5, InputOffShare = 0.9, NoControlShare = 0.5;
    /// <summary>Below this typical share of the picture the cameras count as apart. A sprite of scenery that has not changed for LeftoverSec is a finished effect.</summary>
    public double MinShared = 0.5, LeftoverSec = 1;
    /// <summary>Two sightings this close are samples in a row (samples come every 0.35-0.65 s).</summary>
    public double NextSample = 0.8;
    /// <summary>Own-movement rule (see <see cref="VisualCompare.Items"/>): a position is within this of the other side's range.</summary>
    public double RangeTol = 0.1;
    /// <summary>Room settings are compared when the local heroes and the cameras are at most this far apart; a lasting screen fade needs longer.</summary>
    public double SettingNear = 4, SettingTol = 0.05, FadeSec = 5;
    /// <summary>Importance map (see <see cref="VisualCompare.Weight"/>): picture differences count times the weight of their tile.</summary>
    public bool Importance;
    public double WeightFloor = 0.3, WeightNear = 3, WeightFar = 12;
    /// <summary>With the map only the hero itself is masked; out to <see cref="HeroRadius"/> tiles are compared with a tolerance for small shifts.</summary>
    public double HeroCore = 1;
    /// <summary>This share of differing tiles is reported whatever the weights.</summary>
    public double LargeShare = 0.25;
    /// <summary>Vertical limit for slow things, all levels: water height is synced and moves only about one unit.</summary>
    public double HeightTol = 0.5;
    /// <summary>Scenery: only clearly elsewhere, and only standing for at least this long counts as frozen.</summary>
    public double SceneryPosTol = 2, SceneryStillSec = 5;
    /// <summary>Frozen: one picture held longer than this times the longest hold of the side that runs (at least <see cref="AnimSec"/>).</summary>
    public double HoldFactor = 2;
    /// <summary>Moving water and the like: a tile must differ more than it changes by itself, or in its average, within this many seconds around the pair.</summary>
    public double TileWindowSec = 5, TileAvgTol = 14;
    /// <summary>Cameras at least this far apart: objects offset by the camera offset (within <see cref="FollowTol"/>) follow the camera.</summary>
    public double FollowMin = 0.5, FollowTol = 0.3;
    /// <summary>Differences under one parent, starting and ending together and this close, are one finding.</summary>
    public double GroupDist = 6, GroupSec = 0.6;
}

/// <summary>One lasting difference.</summary>
internal sealed class VisualFinding {
    public string Kind = "", Key = "", Scene = "", Detail = "";
    public double X, Y;
    public long FirstMs, LastMs;
    public int Samples;
    /// <summary>Indexes (host, client) of the pair in the middle of the difference, for the picture.</summary>
    public int PairA = -1, PairB = -1;
    public List<int> Tiles = new();
    public string? Ignored;
    /// <summary>Every object of this difference is marked as scenery.</summary>
    public bool Scenery;
    public string? Picture;
    /// <summary>Objects in a grouped finding (0 = not grouped).</summary>
    public int Count;
    /// <summary>Seen from the first to the last compared pair: likely there before the recording (personal state).</summary>
    public bool Whole;
    /// <summary>Importance of the place (1 = at a hero or enemy), for sorting.</summary>
    public double Weight;
    /// <summary>A grouped finding's single objects.</summary>
    public List<(string key, double x, double y)> Members = new();
    /// <summary>A picture difference: the finding that accounts for it.</summary>
    public VisualFinding? Explainer;
    /// <summary>When it was seen; several after <see cref="VisualCompare.Join"/>. Empty = first to last.</summary>
    public List<(long from, long to)> Spans = new();
    /// <summary>For "lasts": which of the pair it stays longer on.</summary>
    public bool SecondLonger;
    /// <summary>Detail of one object, before grouping rewrote <see cref="Detail"/>.</summary>
    public string? Raw;
    /// <summary>Is there only one object of this key?</summary>
    public bool Unique;
    public int Times => Math.Max(1, Spans.Count);
    public double Seconds => (Spans.Count == 0 ? LastMs - FirstMs : Spans.Sum(s => s.to - s.from)) / 1000.0;
}

/// <summary>One entry of data/visual-accepted.json: a difference somebody decided to live with. Only these kinds on this object.</summary>
internal sealed class VisualAccepted {
    public string scene = "*", @object = "", reason = "", by = "", date = "";
    public string[] kinds = [];
}

internal sealed class VisualResult {
    public List<VisualFinding> Findings = new(), Ignored = new();
    public long FirstComparedMs, LastComparedMs;
    public int SamplesA, SamplesB, Pairs, Compared, ImageCompared, CappedPairs, ShortDifferences;
    /// <summary>Why pairs were not compared.</summary>
    public SortedDictionary<string, int> Skipped = new(StringComparer.Ordinal);
    /// <summary>Compared pairs where a hero had no input, from recordings that cannot say whether the game had taken control.</summary>
    public int Unsure;
    /// <summary>Why the pictures of compared pairs were not compared.</summary>
    public SortedDictionary<string, int> NoImage = new(StringComparer.Ordinal);
    /// <summary>Per compared pair: the share of the picture (at the hero's depth) both cameras showed.</summary>
    public List<double> Shared = new();
    /// <summary>Short appearances and one-sided episodes that could be judged, and those left out because not both cameras had the spot in view.</summary>
    public int Judged, OutOfView;
    /// <summary>The rules for short things read the activation logs.</summary>
    public bool Logged;
    /// <summary>Appearances the logs' looks were too far apart to judge (too late a start, or short enough to be missed).</summary>
    public int Unjudged;
    /// <summary>Client camera minus host camera where the pictures were not compared for it.</summary>
    public List<(double x, double y)> CameraGaps = new();
}

internal static class VisualCompare {
    internal const int ImgW = 320, ImgH = 180, TilesX = 16, TilesY = 9, Cell = 4;

    private sealed record State(double Speed, double Rise, long FirstSeen, long? LastChange, int Track);

    /// <summary>One object of one side over time, and its unchanged stretches.</summary>
    private sealed class Anim {
        public readonly List<(long t, int sample, VisualItem item)> Seen = new();
        public readonly List<(int from, int to)> Runs = new();
        public double LongestSec => Runs.Count == 0 ? 0 : Runs.Max(r => (Seen[r.to].t - Seen[r.from].t) / 1000.0);
    }

    /// <summary>What one object did over the whole recording: the range of its values and its usual largest step around a moment.</summary>
    private sealed class Own {
        public readonly List<(long t, VisualItem item)> Seen = new();
        public long RecordingStart;
        private readonly Dictionary<Func<VisualItem, double>, (double lo, double hi)> _ranges = new();

        public (double lo, double hi) Range(Func<VisualItem, double> p) =>
            _ranges.TryGetValue(p, out var r) ? r : _ranges[p] = (Seen.Min(s => p(s.item)), Seen.Max(s => p(s.item)));

        /// <summary>The third largest step between samples within the window (so that one jump there and back is not "its own movement").</summary>
        public double Step(Func<VisualItem, double> p, long t, double windowSec) {
            var steps = new List<double>();
            for (var k = 1; k < Seen.Count; k++)
                if (Math.Abs(Seen[k].t - t) <= windowSec * 1000 && Seen[k].t - Seen[k - 1].t <= 1500) steps.Add(Math.Abs(p(Seen[k].item) - p(Seen[k - 1].item)));
            steps.Sort();
            return steps.Count < 3 ? 0 : steps[^3];
        }
    }

    private static readonly Func<VisualItem, double> PX = i => i.x, PY = i => i.y, PA = i => i.a, PSx = i => i.sx, PSy = i => i.sy;

    private static Dictionary<int, Own> Owns(IReadOnlyList<VisualSample> list, List<Dictionary<VisualItem, State>> history) {
        var res = new Dictionary<int, Own>();
        for (var i = 0; i < list.Count; i++)
            foreach (var it in list[i].items) {
                var id = history[i][it].Track;
                if (!res.TryGetValue(id, out var o)) res[id] = o = new Own { RecordingStart = list[0].t };
                o.Seen.Add((list[i].t, it));
            }

        return res;
    }

    /// <summary>Do both objects wander over such a range that each one's value of the moment is one the other takes too?</summary>
    private static bool Within(Own a, Own b, VisualItem h, VisualItem c, Func<VisualItem, double> p, double tol, double wander) {
        var x = a.Range(p);
        var y = b.Range(p);
        return x.hi - x.lo > wander && y.hi - y.lo > wander && p(h) >= y.lo - tol && p(h) <= y.hi + tol && p(c) >= x.lo - tol && p(c) <= x.hi + tol;
    }

    private sealed record Matched(int A, int B, VisualItem ItemA, VisualItem ItemB, int TrackA, int TrackB);

    private sealed record Diff(string Kind, string Key, double X, double Y, string Detail, bool Scenery = false);

    private static bool Synced(VisualItem i) => i.role == "gameplay" || i.key.StartsWith("entity:", StringComparison.Ordinal);

    internal static bool IsScenery(VisualItem i) => i.role == "scenery" && !i.key.StartsWith("entity:", StringComparison.Ordinal);

    private sealed class Track {
        public required Diff Last;
        public long FirstMs, LastMs;
        public readonly List<(int a, int b)> Pairs = new();
    }

    private static string F(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);

    public static VisualResult Run(IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, VisualConfig cfg,
        IReadOnlyList<VisualEvent>? eventsA = null, IReadOnlyList<VisualEvent>? eventsB = null) {
        VisualNames.Unify(a, b, eventsA, eventsB, cfg);
        VisualLog? logA = null, logB = null;
        if (cfg.Log && eventsA != null && eventsB != null && a.Count > 0 && b.Count > 0) (logA, logB) = (new VisualLog(eventsA, a), new VisualLog(eventsB, b));
        var res = new VisualResult { SamplesA = a.Count, SamplesB = b.Count };
        var sa = History(a, cfg);
        var sb = History(b, cfg);
        var settledA = Settled(a, cfg);
        var settledB = Settled(b, cfg);
        bool offA = InputOff(a, cfg), offB = InputOff(b, cfg);
        var open = new List<Track>();
        var done = new List<Track>();
        var tiles = new Track?[TilesX * TilesY];
        var tileDone = new List<(int tile, Track t)>();
        var ownA = Owns(a, sa);
        var ownB = Owns(b, sb);
        var bi = 0;
        var matched = new List<Matched>();
        var cells = new Cells(a, b);
        for (var i = 0; i < a.Count; i++) {
            var s = a[i];
            var window = (long) (cfg.PairSec * 1000);
            while (bi < b.Count && b[bi].t < s.t - window) bi++;
            var best = -1;
            List<Diff>? bestDiffs = null;
            List<Matched>? bestMatched = null;
            string? why = null;
            for (var j = bi; j < b.Count && b[j].t <= s.t + window; j++) {
                var reason = Gate(s, b[j], settledA[i], settledB[j], offA, offB, cfg);
                if (reason != null) { why ??= reason; continue; }
                var m = new List<Matched>();
                var d = Items(s, b[j], sa[i], sb[j], ownA, ownB, cfg, i, j, m);
                if (bestDiffs == null || d.Count < bestDiffs.Count || (d.Count == bestDiffs.Count && Math.Abs(b[j].t - s.t) < Math.Abs(b[best].t - s.t))) { best = j; bestDiffs = d; bestMatched = m; }
            }

            if (bestDiffs == null) {
                Count(res.Skipped, why ?? "no sample of the other game within " + F(cfg.PairSec) + " s");
                continue;
            }

            matched.AddRange(bestMatched!);
            if (res.Pairs == 0) res.FirstComparedMs = s.t;
            res.LastComparedMs = s.t;
            res.Pairs++;
            res.Compared++;
            if (s.capped || b[best].capped) res.CappedPairs++;
            var taken = new HashSet<Track>();
            foreach (var d in bestDiffs) {
                Track? tr = null;
                var near = double.MaxValue;
                foreach (var t in open) {
                    if (taken.Contains(t) || t.Last.Kind != d.Kind || t.Last.Key != d.Key || s.t - t.LastMs > cfg.GapSec * 1000) continue;
                    var dist = Math.Sqrt(Sq(t.Last.X - d.X) + Sq(t.Last.Y - d.Y));
                    if (dist <= cfg.TrackDist && dist < near) { near = dist; tr = t; }
                }

                if (tr == null) open.Add(tr = new Track { Last = d, FirstMs = s.t });
                tr.Last = d;
                tr.LastMs = s.t;
                tr.Pairs.Add((i, best));
                taken.Add(tr);
            }

            for (var k = open.Count - 1; k >= 0; k--) {
                if (s.t - open[k].LastMs <= cfg.GapSec * 1000) continue;
                done.Add(open[k]);
                open.RemoveAt(k);
            }

            res.Shared.Add(SharedView(s, b[best]));
            if ((!s.heroControl && s.held == null) || (!b[best].heroControl && b[best].held == null)) res.Unsure++;
            var bad = BadTiles(cells, i, best, cfg);
            if (bad == null) {
                Count(res.NoImage, s.img == null || b[best].img == null ? "no picture recorded"
                    : !SameView(s, b[best], cfg) ? "the cameras are not at the same place"
                    : "a picture could not be read");
                if (!SameView(s, b[best], cfg)) res.CameraGaps.Add((b[best].camX - s.camX, b[best].camY - s.camY));
                continue;
            }
            res.ImageCompared++;
            for (var n = 0; n < tiles.Length; n++) {
                var t = tiles[n];
                if (t != null && s.t - t.LastMs > cfg.GapSec * 1000) { tileDone.Add((n, t)); tiles[n] = t = null; }
                if (bad[n] is not { } v) continue;
                if (v <= cfg.TileTol) {
                    if (t != null) { tileDone.Add((n, t)); tiles[n] = null; }
                    continue;
                }

                if (t == null) tiles[n] = t = new Track { Last = new Diff("tiles", "tile", 0, 0, ""), FirstMs = s.t };
                t.LastMs = s.t;
                t.Pairs.Add((i, best));
            }
        }

        done.AddRange(open);
        for (var n = 0; n < tiles.Length; n++) if (tiles[n] is { } t) tileDone.Add((n, t));
        foreach (var t in done) {
            var need = t.Last.Kind.StartsWith("particles", StringComparison.Ordinal) ? cfg.ParticleSec : cfg.DurationSec;
            if ((t.LastMs - t.FirstMs) / 1000.0 < need - 0.05) { res.ShortDifferences++; continue; }
            var mid = t.Pairs[t.Pairs.Count / 2];
            res.Findings.Add(new VisualFinding {
                Kind = t.Last.Kind, Key = t.Last.Key, Scene = a[mid.a].scene, Detail = t.Last.Detail, X = t.Last.X, Y = t.Last.Y,
                FirstMs = t.FirstMs, LastMs = t.LastMs, Samples = t.Pairs.Count, PairA = mid.a, PairB = mid.b, Scenery = t.Last.Scenery
            });
        }

        TileFindings(res, tileDone, a, cfg);
        Frozen(res, matched, Anims(a, sa, cfg), Anims(b, sb, cfg), a, cfg);
        Settings(res, a, b, settledA, settledB, cfg);
        res.Logged = logA != null;
        if (logA != null) {
            OneSided(res, logA, logB!, a, b, cfg);
            VisualLog.AimsAtOwn(res, logA, logB!, cfg);
            VisualLasts.Find(res, logA, logB!, a, b, cfg);
        } else OneSided(res, a, b, cfg);
        if (cfg.Timing) VisualTiming.Find(res, a, b, cfg, logA, logB);
        foreach (var f in res.Findings) f.Weight = f.Kind == "tiles"
            ? f.Tiles.Max(n => TileWeight(a[f.PairA], b[f.PairB], n, cfg))
            : f.Kind == "setting" ? 1
            : Weight(f.X, f.Y, Important(a[f.PairA], b[f.PairB]), cfg);
        foreach (var f in res.Findings) f.Whole = f.FirstMs <= res.FirstComparedMs + cfg.GapSec * 1000 && f.LastMs >= res.LastComparedMs - cfg.GapSec * 1000;
        foreach (var f in res.Findings) f.Unique = f.PairA >= 0 && a[f.PairA].items.Count(i => i.key == f.Key) <= 1 && b[f.PairB].items.Count(i => i.key == f.Key) <= 1;
        res.Findings = res.Findings.OrderBy(f => f.FirstMs).ThenBy(f => f.Key, StringComparer.Ordinal).ThenBy(f => f.Kind, StringComparer.Ordinal).ToList();
        return res;
    }

    /// <summary>Moves findings that a recording of the same rooms at rest also has into the (always listed) ignored section.</summary>
    public static void ApplyBaseline(VisualResult res, VisualResult baseline, string name, VisualConfig cfg) {
        foreach (var f in res.Findings.ToList()) {
            var hit = baseline.Findings.Any(g => g.Scene == f.Scene && g.Kind == f.Kind && g.Key == f.Key &&
                (f.Kind == "tiles" ? g.Tiles.Intersect(f.Tiles).Count() * 2 >= f.Tiles.Count : Math.Sqrt(Sq(g.X - f.X) + Sq(g.Y - f.Y)) <= cfg.TrackDist));
            if (!hit) continue;
            f.Ignored = "also in the baseline " + name;
            res.Findings.Remove(f);
            res.Ignored.Add(f);
        }
    }

    /// <summary>Moves accepted differences into the ignored section, with the reason. Call before <see cref="Group"/>.</summary>
    public static void ApplyAccepted(VisualResult res, IReadOnlyList<VisualAccepted> accepted) {
        static bool Wild(string pattern, string text) => Regex.IsMatch(text, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$");
        foreach (var f in res.Findings.ToList()) {
            var hit = accepted.FirstOrDefault(e => e.kinds.Contains(f.Kind) && Wild(e.scene, f.Scene) && Wild(e.@object, f.Key));
            if (hit == null) continue;
            f.Ignored = $"accepted: {hit.reason} ({hit.by}, {hit.date})";
            res.Findings.Remove(f);
            res.Ignored.Add(f);
        }
    }

    /// <summary>The settings both rooms should share, compared on their own gate: a fade must not hide itself.</summary>
    private static void Settings(VisualResult res, IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, bool[] settledA, bool[] settledB, VisualConfig cfg) {
        var open = new Dictionary<string, (Track track, bool fade)>(StringComparer.Ordinal);
        void Close(string name) {
            var (t, fade) = open[name];
            open.Remove(name);
            if ((t.LastMs - t.FirstMs) / 1000.0 < (fade ? cfg.FadeSec : cfg.DurationSec) - 0.05) { res.ShortDifferences++; return; }
            var mid = t.Pairs[t.Pairs.Count / 2];
            res.Findings.Add(new VisualFinding {
                Kind = "setting", Key = name, Scene = a[mid.a].scene, Detail = t.Last.Detail, FirstMs = t.FirstMs, LastMs = t.LastMs, Samples = t.Pairs.Count,
                PairA = mid.a, PairB = mid.b
            });
        }

        var j = 0;
        for (var i = 0; i < a.Count; i++) {
            var s = a[i];
            while (j + 1 < b.Count && Math.Abs(b[j + 1].t - s.t) <= Math.Abs(b[j].t - s.t)) j++;
            if (b.Count == 0 || Math.Abs(b[j].t - s.t) > cfg.PairSec * 1000) continue;
            var o = b[j];
            if (s.settings == null || o.settings == null || s.scene != o.scene || !InPlay(s) || !InPlay(o) || !settledA[i] || !settledB[j]) continue;
            // a hero in a darkness region or a camera elsewhere sees another room: only nearly alike views compare
            var mine = s.heroes.FirstOrDefault(h => h.name == "local");
            var theirs = o.heroes.FirstOrDefault(h => h.name == "local");
            if (mine == null || theirs == null || Math.Sqrt(Sq(mine.x - theirs.x) + Sq(mine.y - theirs.y)) > cfg.SettingNear ||
                Math.Sqrt(Sq(s.camX - o.camX) + Sq(s.camY - o.camY)) > cfg.SettingNear) continue;
            foreach (var (name, v) in s.settings) {
                if (!o.settings.TryGetValue(name, out var w)) continue;
                var fade = name == "fade";
                // cutscenes and dialogue dim one side on their own; only the fade is looked at then
                if (!fade && !Free(s, o, InputOff(a, cfg), InputOff(b, cfg), cfg)) continue;
                var differs = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    ? Math.Abs(x - y) > cfg.SettingTol : v != w;
                if (open.TryGetValue(name, out var cur) && (!differs || s.t - cur.track.LastMs > cfg.GapSec * 1000)) Close(name);
                if (!differs) continue;
                var detail = $"host {(v.Length > 0 ? v : "(none)")}, client {(w.Length > 0 ? w : "(none)")}";
                if (!open.ContainsKey(name)) open[name] = (new Track { Last = new Diff("setting", name, 0, 0, detail), FirstMs = s.t }, fade);
                var track = open[name].track;
                track.Last = track.Last with { Detail = detail };
                track.LastMs = s.t;
                track.Pairs.Add((i, j));
            }
        }

        foreach (var name in open.Keys.ToList()) Close(name);
    }

    /// <summary>
    /// One line per object (or group of objects) and kind: repeats join into one finding with the times it was seen. Call last (after <see cref="Explain"/>):
    /// picture differences follow their joined cause, unexplained ones join where they share tiles.
    /// </summary>
    public static void Join(VisualResult res, VisualConfig cfg) {
        var into = new Dictionary<VisualFinding, VisualFinding>(ReferenceEqualityComparer.Instance);
        List<VisualFinding> JoinList(List<VisualFinding> list, Func<VisualFinding, VisualFinding, bool> same) {
            var clusters = new List<List<VisualFinding>>();
            foreach (var f in list.OrderBy(f => f.FirstMs)) {
                var hits = clusters.Where(c => c.Any(g => g.Kind == f.Kind && g.Scene == f.Scene && g.Scenery == f.Scenery && g.Ignored == f.Ignored && same(g, f))).ToList();
                if (hits.Count == 0) { clusters.Add([f]); continue; }
                foreach (var h in hits.Skip(1)) { hits[0].AddRange(h); clusters.Remove(h); }
                hits[0].Add(f);
            }

            return clusters.Select(c => {
                var one = One(c, cfg);
                foreach (var f in c) into[f] = one;
                return one;
            }).ToList();
        }

        // one of several objects of a key is told apart by its place; two seen at the same time in two places are two
        bool SameObject(VisualFinding x, VisualFinding y) => Objects(x).Any(m => Objects(y).Any(n => m.key == n.key &&
            (x.Unique && y.Unique || Math.Sqrt(Sq(m.x - n.x) + Sq(m.y - n.y)) <= (x.FirstMs <= y.LastMs && y.FirstMs <= x.LastMs ? 0.1 : 1))));
        var causes = JoinList(res.Findings.Where(f => f.Tiles.Count == 0).ToList(), SameObject);
        var ignored = JoinList(res.Ignored.Where(f => f.Tiles.Count == 0).ToList(), SameObject);
        List<VisualFinding> Pictures(List<VisualFinding> list) {
            var parts = list.Where(f => f.Tiles.Count > 0).ToList();
            foreach (var p in parts) if (p.Explainer != null && into.TryGetValue(p.Explainer, out var joined)) p.Explainer = joined;
            return JoinList(parts, (x, y) => ReferenceEquals(x.Explainer, y.Explainer) && (x.Explainer != null || x.Tiles.Intersect(y.Tiles).Any()));
        }

        var pictures = Pictures(res.Findings);
        var ignoredPictures = Pictures(res.Ignored);
        res.Findings = [.. causes, .. pictures];
        res.Ignored = [.. ignored, .. ignoredPictures];
    }

    private static List<(string key, double x, double y)> Objects(VisualFinding f) => f.Members.Count > 0 ? f.Members : [(f.Key, f.X, f.Y)];

    private static VisualFinding One(List<VisualFinding> c, VisualConfig cfg) {
        if (c.Count == 1) return c[0];
        var main = c.MaxBy(f => f.LastMs - f.FirstMs)!;
        var spans = new List<(long from, long to)>();
        foreach (var (from, to) in c.Select(f => (f.FirstMs, f.LastMs)).OrderBy(s => s)) {
            if (spans.Count > 0 && from <= spans[^1].to + cfg.GapSec * 1000) spans[^1] = (spans[^1].from, Math.Max(spans[^1].to, to));
            else spans.Add((from, to));
        }

        var res = new VisualFinding {
            Kind = main.Kind, Key = main.Key, Scene = main.Scene, Detail = main.Detail, X = main.X, Y = main.Y, Scenery = main.Scenery, Ignored = main.Ignored,
            FirstMs = spans[0].from, LastMs = spans[^1].to, Spans = spans, Samples = c.Sum(f => f.Samples), PairA = main.PairA, PairB = main.PairB,
            Weight = c.Max(f => f.Weight), Whole = spans.Count == 1 && c.Any(f => f.Whole), Explainer = main.Explainer, Unique = main.Unique,
            Tiles = c.SelectMany(f => f.Tiles).Distinct().OrderBy(n => n).ToList()
        };
        if (res.Tiles.Count > 0) {
            res.Detail = TileText(res.Tiles);
            return res;
        }

        var members = c.SelectMany(Objects).GroupBy(m => m.key).Select(g => g.First()).ToList();
        res.Members = c.SelectMany(Objects).Distinct().ToList();
        if (members.Count == 1) {
            res.Key = members[0].key;
            res.Detail = main.Raw ?? main.Detail;
            res.Raw = res.Detail;
            return res;
        }

        var parts = members.Select(m => m.key.Split('/')).ToList();
        var common = 0;
        while (parts.All(p => p.Length > common + 1 && p[common] == parts[0][common])) common++;
        res.Key = string.Join("/", parts[0].Take(common));
        res.Count = members.Count;
        res.Raw = main.Raw ?? main.Detail;
        res.Detail = $"{members.Count} objects under this parent: {string.Join(", ", members.Select(m => m.key[(res.Key.Length == 0 ? 0 : res.Key.Length + 1)..]).OrderBy(n => n, StringComparer.Ordinal))}. First: {res.Raw}";
        return res;
    }

    /// <summary>The screen rectangle [x0, y0, x1, y1] in a 320x180 picture (origin top left) a finding is about on one side; null when there is none.</summary>
    public static (int[] box, bool present)? Box(VisualFinding f, VisualSample s, VisualSample other) {
        if (f.Tiles.Count > 0) {
            const int w = ImgW / TilesX, h = ImgH / TilesY;
            return ([f.Tiles.Min(n => n % TilesX) * w, (TilesY - 1 - f.Tiles.Max(n => n / TilesX)) * h, (f.Tiles.Max(n => n % TilesX) + 1) * w,
                (TilesY - f.Tiles.Min(n => n / TilesX)) * h], true);
        }

        if (f.Kind == "setting") return null;
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        var present = false;
        foreach (var (key, x, y) in Objects(f)) {
            VisualItem? Find(VisualSample from) => from.items.Where(i => i.key == key).MinBy(i => Sq(i.x - x) + Sq(i.y - y));
            var it = Find(s);
            // absent on this side: where it would be, taken from the other game
            present |= it != null;
            it ??= Find(other);
            if (it == null || !VisualView.Half(s, it.z, out var hw, out var hh)) continue;
            double ex = it.ex == 0 && it.ey == 0 ? 1 : it.ex, ey = it.ex == 0 && it.ey == 0 ? 1 : it.ey;
            x0 = Math.Min(x0, ((it.cx - ex - s.camX) / hw + 1) / 2 * ImgW);
            x1 = Math.Max(x1, ((it.cx + ex - s.camX) / hw + 1) / 2 * ImgW);
            y0 = Math.Min(y0, (1 - (it.cy + ey - s.camY) / hh) / 2 * ImgH);
            y1 = Math.Max(y1, (1 - (it.cy - ey - s.camY) / hh) / 2 * ImgH);
        }

        if (x0 > x1 || x1 <= 0 || y1 <= 0 || x0 >= ImgW || y0 >= ImgH) return null;
        return ([(int) Math.Max(0, x0), (int) Math.Max(0, y0), (int) Math.Min(ImgW, Math.Ceiling(x1)), (int) Math.Min(ImgH, Math.Ceiling(y1))], present);
    }

    /// <summary>
    /// Says for every differing tile which finding accounts for it: a differing object drawn there, or a differing setting. What nothing accounts for
    /// is "unexplained": a fault the data does not see yet. Call after <see cref="ApplyAccepted"/> and <see cref="Group"/>.
    /// </summary>
    public static void Explain(VisualResult res, IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, VisualConfig cfg) {
        const double slack = 600;
        var causes = res.Findings.Concat(res.Ignored).Where(f => f.Kind != "tiles").OrderBy(f => f.Kind == "setting").ToList();
        foreach (var tile in res.Findings.Where(f => f.Kind == "tiles").ToList()) {
            var left = tile.Tiles.ToList();
            var parts = new List<(VisualFinding cause, List<int> tiles)>();
            foreach (var cause in causes) {
                if (left.Count == 0 || cause.Scene != tile.Scene || cause.FirstMs > tile.LastMs + slack || cause.LastMs < tile.FirstMs - slack) continue;
                var at = (Math.Max(cause.FirstMs, tile.FirstMs) + Math.Min(cause.LastMs, tile.LastMs)) / 2;
                var hit = cause.Kind == "setting" ? left.ToList() : DrawnOn(cause, Nearest(a, at), Nearest(b, at), left);
                if (hit.Count == 0) continue;
                left.RemoveAll(hit.Contains);
                parts.Add((cause, hit));
            }

            res.Findings.Remove(tile);
            foreach (var (cause, tiles) in parts) {
                var part = Part(tile, "tiles", tiles);
                part.Explainer = cause;
                part.Ignored = cause.Ignored;
                (cause.Ignored != null ? res.Ignored : res.Findings).Add(part);
            }

            if (left.Count > 0) res.Findings.Add(Part(tile, "unexplained", left));
        }
    }

    private static VisualFinding Part(VisualFinding of, string kind, List<int> tiles) => new() {
        Kind = kind, Key = of.Key, Scene = of.Scene, Tiles = tiles, Detail = TileText(tiles), FirstMs = of.FirstMs, LastMs = of.LastMs, Samples = of.Samples,
        PairA = of.PairA, PairB = of.PairB, Weight = of.Weight, Whole = of.Whole
    };

    private static VisualSample Nearest(IReadOnlyList<VisualSample> list, long t) => list.MinBy(s => Math.Abs(s.t - t))!;

    /// <summary>Which of the tiles the objects of a finding are drawn on, in either game.</summary>
    private static List<int> DrawnOn(VisualFinding f, VisualSample a, VisualSample b, List<int> tiles) {
        var objects = f.Members.Count > 0 ? f.Members : [(f.Key, f.X, f.Y)];
        var res = new HashSet<int>();
        foreach (var s in new[] { a, b }) {
            foreach (var (key, x, y) in objects) {
                var it = s.items.Where(i => i.key == key).MinBy(i => Sq(i.x - x) + Sq(i.y - y));
                if (it == null || !VisualView.Half(s, it.z, out var hw, out var hh)) continue;
                // without recorded sizes an object is taken to be about two units
                var margin = it.ex == 0 && it.ey == 0 ? 1.0 : 0.3;
                double Col(double wx) => ((wx - s.camX) / hw + 1) / 2 * TilesX;
                double Row(double wy) => ((wy - s.camY) / hh + 1) / 2 * TilesY;
                double x0 = Col(it.cx - it.ex - margin), x1 = Col(it.cx + it.ex + margin), y0 = Row(it.cy - it.ey - margin), y1 = Row(it.cy + it.ey + margin);
                foreach (var n in tiles) if (n % TilesX + 1 > x0 && n % TilesX < x1 && n / TilesX + 1 > y0 && n / TilesX < y1) res.Add(n);
            }
        }

        return res.OrderBy(n => n).ToList();
    }

    // column,row from the top left of the picture
    private static string TileText(List<int> tiles) => $"{tiles.Count} image tile(s) differ, column,row: " + string.Join(" ", tiles.Select(n => $"{n % TilesX},{TilesY - 1 - n / TilesX}"));

    private static void TileFindings(VisualResult res, List<(int tile, Track t)> done, IReadOnlyList<VisualSample> a, VisualConfig cfg) {
        var lasting = done.Where(d => (d.t.LastMs - d.t.FirstMs) / 1000.0 >= cfg.DurationSec - 0.05).OrderBy(d => d.t.FirstMs).ThenBy(d => d.tile).ToList();
        var used = new bool[lasting.Count];
        for (var i = 0; i < lasting.Count; i++) {
            if (used[i]) continue;
            // neighbouring tiles that differ at the same time are one finding
            var group = new List<int> { i };
            used[i] = true;
            for (var g = 0; g < group.Count; g++) {
                var (tile, t) = lasting[group[g]];
                for (var j = 0; j < lasting.Count; j++) {
                    if (used[j]) continue;
                    var (other, u) = lasting[j];
                    var next = Math.Abs(tile % TilesX - other % TilesX) <= 1 && Math.Abs(tile / TilesX - other / TilesX) <= 1;
                    if (!next || u.FirstMs > t.LastMs || u.LastMs < t.FirstMs) continue;
                    used[j] = true;
                    group.Add(j);
                }
            }

            var members = group.Select(g => lasting[g]).ToList();
            var longest = members.OrderByDescending(m => m.t.LastMs - m.t.FirstMs).First().t;
            var mid = longest.Pairs[longest.Pairs.Count / 2];
            var nums = members.Select(m => m.tile).Distinct().OrderBy(n => n).ToList();
            res.Findings.Add(new VisualFinding {
                Kind = "tiles", Key = "image", Scene = a[mid.a].scene, Tiles = nums,
                Detail = TileText(nums),
                FirstMs = members.Min(m => m.t.FirstMs), LastMs = members.Max(m => m.t.LastMs), Samples = longest.Pairs.Count, PairA = mid.a, PairB = mid.b
            });
        }
    }

    private static double Sq(double d) => d * d;

    private static void Count(IDictionary<string, int> d, string k) => d[k] = d.TryGetValue(k, out var n) ? n + 1 : 1;

    private static bool[] Settled(IReadOnlyList<VisualSample> list, VisualConfig cfg) {
        var res = new bool[list.Count];
        // the first scene of a recording was there before it started: nothing to wait for
        var since = long.MinValue / 2;
        for (var i = 0; i < list.Count; i++) {
            if (i > 0 && list[i].scene != list[i - 1].scene) since = list[i].t;
            res[i] = list[i].t - since >= cfg.SettleSec * 1000;
        }

        return res;
    }

    internal static string? Gate(VisualSample a, VisualSample b, bool settledA, bool settledB, bool offA, bool offB, VisualConfig cfg) {
        if (a.scene != b.scene) return "different scenes";
        if (a.gameState != "PLAYING" || b.gameState != "PLAYING") return "not in play (menu, pause, cutscene, load)";
        if (a.transition || b.transition) return "scene transition";
        if (a.fade > cfg.FadeMax || b.fade > cfg.FadeMax) return "screen fade";
        if (!Free(a, b, offA, offB, cfg)) return "a hero without control (cutscene, dialogue, death)";
        if (!settledA || !settledB) return "scene just entered";
        return null;
    }

    /// <summary>
    /// Does neither side sit in a cutscene or dialogue? A hero who merely has no input sees the room as usual. Recordings without
    /// <see cref="VisualSample.held"/> cannot tell; there only the camera zoom is left to show it.
    /// </summary>
    private static bool Free(VisualSample a, VisualSample b, bool offA, bool offB, VisualConfig cfg) {
        bool Side(VisualSample s, bool off) => s.heroControl || (s.held == null ? off && Math.Abs(a.zoom - b.zoom) <= cfg.ZoomTol : s.held == false);
        return a.held != true && b.held != true && Side(a, offA) && Side(b, offB);
    }

    /// <summary>For recordings without <see cref="VisualSample.held"/>: was nearly the whole recording in play, and the hero without control for half of
    /// it or more (swimming, a test script)? Cutscenes and dialogue do not take up half of a recording that otherwise is in play.</summary>
    private static bool InputOff(IReadOnlyList<VisualSample> list, VisualConfig cfg) {
        var play = list.Where(InPlay).ToList();
        return play.Count > 0 && play.Count >= cfg.InputOffShare * list.Count && play.Count(s => !s.heroControl) >= cfg.NoControlShare * play.Count;
    }

    private static double SharedView(VisualSample a, VisualSample b) {
        if (!VisualView.Half(a, 0, out var w, out var h)) return 1;
        return Math.Max(0, 1 - Math.Abs(a.camX - b.camX) / (2 * w)) * Math.Max(0, 1 - Math.Abs(a.camY - b.camY) / (2 * h));
    }

    /// <summary>
    /// Did this game have the spot in view through the whole time from..to (in that room and in play)? Only then does it say anything that something was
    /// not there. A margin for the object's size. Returns the sample in the middle, or -1.
    /// </summary>
    internal static int Watched(IReadOnlyList<VisualSample> list, string scene, VisualItem item, long from, long to, VisualConfig cfg) {
        var margin = Math.Max(cfg.Inset, Math.Min(2, Math.Max(item.ex, item.ey)));
        var first = -1;
        var last = -1;
        for (var k = 0; k < list.Count && list[k].t <= to; k++) {
            var o = list[k];
            if (o.t < from) continue;
            if (o.scene != scene || !InPlay(o) || o.capped || o.fade > cfg.FadeMax || !VisualView.Contains(o, item.cx, item.cy, item.z, -margin)) return -1;
            if (first < 0) first = k;
            last = k;
        }

        return first < 0 ? -1 : (first + last) / 2;
    }

    private sealed class Episode {
        public long From, To;
        public int Sample;
        public required VisualItem Item;
        /// <summary>Seen in two samples in a row: it lives longer than a sampling gap, so the other game would not miss it by chance.</summary>
        public bool Lasts;
    }

    /// <summary>The last two names: a parent that differs between the games does not split an object in two.</summary>
    private static string Short(string key) {
        var parts = key.Split('/');
        return parts.Length <= 2 ? key : parts[^2] + "/" + parts[^1];
    }

    /// <summary>
    /// Short effects that show again and again on one side and never on the other: pairs miss them (too short, or not compared at all).
    /// Uses every sample in play, compared or not. An episode counts only when the other game was in the same scene at that moment, looked
    /// at that place and had nothing of that name near it.
    /// </summary>
    private static void OneSided(VisualResult res, IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, VisualConfig cfg) {
        if (a.Count == 0 || b.Count == 0) return;
        long start = Math.Max(a[0].t, b[0].t), end = Math.Min(a[^1].t, b[^1].t);
        var found = new List<(string scene, bool host, bool scenery, string id, List<(Episode e, int partner)> episodes)>();
        foreach (var host in new[] { true, false }) {
            var mine = host ? a : b;
            var other = host ? b : a;
            static (string, string) Id(VisualItem i) => (i.kind, Short(i.key));
            static bool Usable(VisualItem i) => i.a >= 0.05 && !i.key.StartsWith("_GameCameras/", StringComparison.Ordinal);
            var there = other.SelectMany(s => s.items).Where(Usable).Select(Id).ToHashSet();
            var seen = new Dictionary<(string scene, string kind, string id), List<Episode>>();
            for (var i = 0; i < mine.Count; i++) {
                var s = mine[i];
                if (s.t < start || s.t > end || !InPlay(s) || s.fade > cfg.FadeMax) continue;
                foreach (var it in s.items) {
                    if (!Usable(it) || it.kind != "p" && !cfg.OneSidedSprites || there.Contains(Id(it))) continue;
                    var id = (s.scene, it.kind, Short(it.key));
                    if (!seen.TryGetValue(id, out var list)) seen[id] = list = new List<Episode>();
                    if (list.Count > 0 && s.t - list[^1].To <= cfg.EpisodeGap * 1000) {
                        list[^1].Lasts |= s.t - list[^1].To <= cfg.NextSample * 1000;
                        list[^1].To = s.t;
                    }
                    else list.Add(new Episode { From = s.t, To = s.t, Sample = i, Item = it });
                }
            }

            foreach (var ((scene, kind, id), list) in seen) {
                var leaf = id[(id.LastIndexOf('/') + 1)..];
                var counted = new List<(Episode, int)>();
                var j = 0;
                foreach (var e in list) {
                    if (!e.Lasts) continue;
                    long from = e.From - (long) (cfg.PairSec * 1000), to = e.To + (long) (cfg.PairSec * 1000);
                    while (j < other.Count && other[j].t < from) j++;
                    var partner = Watched(other, scene, e.Item, from, to, cfg);
                    var twin = false;
                    for (var k = j; k < other.Count && other[k].t <= to; k++) {
                        var o = other[k];
                        if (o.scene != scene) continue;
                        twin |= o.items.Any(i => i.kind == kind && i.key[(i.key.LastIndexOf('/') + 1)..] == leaf && Math.Sqrt(Sq(i.x - e.Item.x) + Sq(i.y - e.Item.y)) <= cfg.TwinDist);
                    }

                    if (partner < 0) res.OutOfView++;
                    else {
                        res.Judged++;
                        if (!twin) counted.Add((e, partner));
                    }
                }

                if (counted.Count >= cfg.Episodes) found.Add((scene, host, IsScenery(counted[0].Item1.Item), id, counted));
            }
        }

        ReportOneSided(res, found, cfg);
    }

    /// <summary>One thing, one finding: what is one-sided below an object that is one-sided itself (a shot's trail and dust) is listed as its part.</summary>
    private static void FoldParts(List<VisualFinding> findings, VisualConfig cfg) {
        var list = findings.Where(f => f.Kind == "one-sided").OrderBy(f => f.Key.Length).ToList();
        foreach (var root in list) {
            // not a synced entity itself: all its attacks are below it
            if (!findings.Contains(root) || root.Key.StartsWith("entity:", StringComparison.Ordinal) && !root.Key.Contains('/')) continue;
            var side = root.Detail.Contains("times on the host,");
            foreach (var part in list.Where(f => findings.Contains(f) && f.Scene == root.Scene && f.Key.StartsWith(root.Key + "/", StringComparison.Ordinal))) {
                if (part.Detail.Contains("times on the host,") != side || part.FirstMs > root.LastMs + cfg.EpisodeGap * 1000 || root.FirstMs > part.LastMs + cfg.EpisodeGap * 1000) continue;
                if (root.Members.Count == 0) root.Members.Add((root.Key, root.X, root.Y));
                root.Members.AddRange(part.Members.Count > 0 ? part.Members : [(part.Key, part.X, part.Y)]);
                root.Count = root.Members.Count;
                root.Detail += ", " + part.Detail[(part.Detail.IndexOf(": ", StringComparison.Ordinal) + 2)..];
                root.Scenery &= part.Scenery;
                findings.Remove(part);
            }
        }
    }

    /// <summary>The same rule from the activation logs: every switching on is there, however short and on or off camera.</summary>
    private static void OneSided(VisualResult res, VisualLog a, VisualLog b, IReadOnlyList<VisualSample> samplesA, IReadOnlyList<VisualSample> samplesB, VisualConfig cfg) {
        var found = new List<(string scene, bool host, bool scenery, string id, List<(Episode e, int partner)> episodes)>();
        foreach (var host in new[] { true, false }) {
            var (mine, other) = host ? (a, b) : (b, a);
            static (string, string) Id(string kind, string key) => (kind, Short(key));
            var there = other.Events.Select(e => Id(e.kind, e.key)).ToHashSet();
            there.UnionWith((host ? samplesB : samplesA).SelectMany(s => s.items).Where(i => i.a >= 0.05).Select(i => Id(i.kind, i.key)));
            var (wait, pair) = ((long) (cfg.RoomSec * 1000), (long) (cfg.PairSec * 1000));
            foreach (var g in mine.Events.Where(e => !there.Contains(Id(e.kind, e.key)) && !VisualTiming.Personal(e.key)).GroupBy(e => (e.scene, e.kind, id: Short(e.key)))) {
                var list = new List<Episode>();
                var counted = new List<(Episode, int)>();
                var leaf = g.Key.id[(g.Key.id.LastIndexOf('/') + 1)..];
                foreach (var e in g) {
                    var to = e.t1 == 0 ? e.t0 : e.t1;
                    if (list.Count > 0 && e.t0 - list[^1].To <= cfg.EpisodeGap * 1000) {
                        list[^1].To = Math.Max(list[^1].To, to);
                        continue;
                    }

                    var episode = new Episode { From = e.t0, To = to, Sample = mine.Sample(e.t0), Item = VisualLog.Item(e) };
                    list.Add(episode);
                    // what starts at this game's own hero is the player's own, which only their game need show
                    if (!mine.Ready(e, cfg) || !other.Watching(e.scene, e.t0 - wait, e.t0 + pair) || mine.AtHero(e, cfg.OwnDist, ownOnly: true)) continue;
                    if (other.Missable(e)) {
                        res.Unjudged++;
                        continue;
                    }
                    res.Judged++;
                    // the same name at the same place and time under another parent
                    if (other.Events.Any(o => o.scene == e.scene && o.kind == e.kind && Math.Abs(o.t0 - e.t0) <= pair && o.key[(o.key.LastIndexOf('/') + 1)..] == leaf &&
                                              Math.Sqrt(Sq(o.x - e.x) + Sq(o.y - e.y)) <= cfg.TwinDist)) continue;
                    counted.Add((episode, other.Sample(e.t0)));
                }

                if (counted.Count >= cfg.Episodes) found.Add((g.Key.scene, host, IsScenery(counted[0].Item1.Item), g.Key.id, counted));
            }
        }

        ReportOneSided(res, found, cfg);
    }

    private static void ReportOneSided(VisualResult res, List<(string scene, bool host, bool scenery, string id, List<(Episode e, int partner)> episodes)> found, VisualConfig cfg) {
        foreach (var g in found.GroupBy(f => (f.scene, f.host, f.scenery, parent: f.id.Contains('/') ? f.id[..f.id.IndexOf('/')] : f.id))) {
            var members = g.OrderByDescending(m => m.episodes.Count).ThenBy(m => m.id, StringComparer.Ordinal).ToList();
            var spans = new List<(long from, long to)>();
            foreach (var (from, to) in members.SelectMany(m => m.episodes).Select(x => (x.e.From, x.e.To)).OrderBy(x => x)) {
                if (spans.Count > 0 && from <= spans[^1].to + cfg.EpisodeGap * 1000) spans[^1] = (spans[^1].from, Math.Max(spans[^1].to, to));
                else spans.Add((from, to));
            }

            var (first, partner) = members[0].episodes[0];
            var keys = members.Select(m => m.episodes[0].e.Item.key).ToList();
            var split = keys.Select(k => k.Split('/')).ToList();
            var common = 0;
            while (split.All(p => p.Length > common + 1 && p[common] == split[0][common])) common++;
            var names = members.Select(m => $"{m.id[(m.id.LastIndexOf('/') + 1)..]} ({m.episodes.Count}x{(m.episodes[0].e.Item.kind == "p" ? "" : ", sprite")})");
            res.Findings.Add(new VisualFinding {
                Kind = "one-sided", Scene = g.Key.scene, Scenery = g.Key.scenery, X = first.Item.x, Y = first.Item.y,
                Key = members.Count == 1 ? keys[0] : common > 0 ? string.Join("/", split[0].Take(common)) : g.Key.parent,
                Count = members.Count == 1 ? 0 : members.Count,
                Members = members.Select((m, n) => (keys[n], m.episodes[0].e.Item.x, m.episodes[0].e.Item.y)).ToList(),
                Detail = $"{spans.Count} times on the {(g.Key.host ? "host" : "client")}, never on the {(g.Key.host ? "client" : "host")}: {string.Join(", ", names)}",
                FirstMs = spans[0].from, LastMs = spans[^1].to, Spans = spans, Samples = members.Max(m => m.episodes.Count),
                PairA = g.Key.host ? first.Sample : partner, PairB = g.Key.host ? partner : first.Sample
            });
        }

        FoldParts(res.Findings, cfg);
    }

    /// <summary>Per sample and item: how fast it moves and when its picture last changed, followed by key and nearest position.</summary>
    private static List<Dictionary<VisualItem, State>> History(IReadOnlyList<VisualSample> list, VisualConfig cfg) {
        var res = new List<Dictionary<VisualItem, State>>(list.Count);
        var tracks = 0;
        for (var i = 0; i < list.Count; i++) {
            var cur = new Dictionary<VisualItem, State>(ReferenceEqualityComparer.Instance);
            var prev = i > 0 && list[i - 1].scene == list[i].scene && list[i].t - list[i - 1].t <= cfg.GapSec * 1000 ? list[i - 1] : null;
            var matched = prev == null ? [] : Match(list[i].items, prev.items, cfg.TrackDist);
            foreach (var it in list[i].items) cur[it] = new State(0, 0, list[i].t, null, -1);
            foreach (var (now, before) in matched) {
                if (now == null || before == null) continue;
                var p = res[i - 1][before];
                var dt = (list[i].t - prev!.t) / 1000.0;
                var speed = dt > 0.05 ? Math.Min(cfg.SpeedCap, Math.Sqrt(Sq(now.x - before.x) + Sq(now.y - before.y)) / dt) : p.Speed;
                var rise = dt > 0.05 ? Math.Min(cfg.SpeedCap, Math.Abs(now.y - before.y) / dt) : p.Rise;
                cur[now] = new State(speed, rise, p.FirstSeen, Picture(now) != Picture(before) ? list[i].t : p.LastChange, p.Track);
            }

            foreach (var it in list[i].items) if (cur[it].Track < 0) cur[it] = cur[it] with { Track = tracks++ };

            res.Add(cur);
        }

        return res;
    }

    private static string Picture(VisualItem i) => $"{i.sprite}|{i.clip}|{i.frame}";

    /// <summary>Pairs items of equal key and kind, nearest first; leftovers come with a null partner.</summary>
    private static List<(VisualItem? a, VisualItem? b)> Match(IEnumerable<VisualItem> a, IEnumerable<VisualItem> b, double maxDist = double.MaxValue) {
        var res = new List<(VisualItem?, VisualItem?)>();
        var others = b.GroupBy(i => i.kind + "\n" + i.key).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var g in a.GroupBy(i => i.kind + "\n" + i.key)) {
            var mine = g.ToList();
            var theirs = others.TryGetValue(g.Key, out var l) ? l : new List<VisualItem>();
            others.Remove(g.Key);
            var cand = new List<(double d, int i, int j)>();
            for (var i = 0; i < mine.Count; i++)
                for (var j = 0; j < theirs.Count; j++) {
                    var d = Math.Sqrt(Sq(mine[i].x - theirs[j].x) + Sq(mine[i].y - theirs[j].y) + Sq(mine[i].z - theirs[j].z));
                    if (d <= maxDist) cand.Add((d, i, j));
                }

            var usedA = new bool[mine.Count];
            var usedB = new bool[theirs.Count];
            foreach (var (_, i, j) in cand.OrderBy(c => c.d)) {
                if (usedA[i] || usedB[j]) continue;
                usedA[i] = usedB[j] = true;
                res.Add((mine[i], theirs[j]));
            }

            for (var i = 0; i < mine.Count; i++) if (!usedA[i]) res.Add((mine[i], null));
            for (var j = 0; j < theirs.Count; j++) if (!usedB[j]) res.Add((null, theirs[j]));
        }

        foreach (var l in others.Values) res.AddRange(l.Select(i => ((VisualItem?) null, (VisualItem?) i)));
        return res;
    }

    private static List<Diff> Items(VisualSample a, VisualSample b, Dictionary<VisualItem, State> sa, Dictionary<VisualItem, State> sb, Dictionary<int, Own> ownA, Dictionary<int, Own> ownB, VisualConfig cfg, int ia, int ib, List<Matched> matched) {
        var res = new List<Diff>();
        bool Both(VisualItem i) => VisualView.Contains(a, i.cx, i.cy, i.z, -cfg.Inset) && VisualView.Contains(b, i.cx, i.cy, i.z, -cfg.Inset);
        var capped = a.capped || b.capped;
        double camX = b.camX - a.camX, camY = b.camY - a.camY;
        var apart = Math.Sqrt(Sq(camX) + Sq(camY)) >= cfg.FollowMin;
        // the camera rig's own objects (masks, overlays) sit wherever each camera is
        static bool Scenery(VisualItem i) => !i.key.StartsWith("_GameCameras/", StringComparison.Ordinal);
        var several = a.items.GroupBy(i => i.key).Concat(b.items.GroupBy(i => i.key)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (h, c) in Match(a.items.Where(Scenery), b.items.Where(Scenery))) {
            if (h == null || c == null) {
                var one = (h ?? c)!;
                // with a capped list an absent item proves nothing; a fully transparent one is as good as absent
                if (capped || one.a < 0.05 || !Both(one)) continue;
                var where = $"at ({F(one.x)}, {F(one.y)}, z {F(one.z)}){(one.sprite != null ? " sprite " + one.sprite : "")}";
                var kind = (one.kind == "p" ? "particles-" : "") + (h != null ? "missing" : "extra");
                res.Add(new(kind, one.key, one.x, one.y, h != null ? $"on the host {where}, not on the client" : $"on the client {where}, not on the host", IsScenery(one)));
                continue;
            }

            if (h.kind == "p" || (!Both(h) && !Both(c))) continue;
            var x = sa[h];
            var y = sb[c];
            // two things nobody can see are not at different places
            if (h.a < 0.05 && c.a < 0.05) continue;
            var scenery = IsScenery(h) && IsScenery(c);
            // finished one-shot effects of pooled objects stay switched on where they last played; which one lies where differs between games
            if (Leftover(h, ownA[x.Track], x, a, cfg) && Leftover(c, ownB[y.Track], y, b, cfg)) continue;
            var lag = cfg.SpeedFactor * Math.Max(x.Speed, y.Speed);
            var allow = (scenery ? cfg.SceneryPosTol : cfg.PosTol) + lag;
            void Add(string kind, string detail) => res.Add(new(kind, h.key, h.x, h.y, detail, scenery));
            // Things that change by themselves (random waterfalls, waving strands) differ at any one moment. Never for synced entities or known gameplay.
            var free = !Synced(h) && !Synced(c);
            var oa = ownA[x.Track];
            var ob = ownB[y.Track];
            bool Random(Func<VisualItem, double> p, double tol, double wander) => Math.Abs(p(h) - p(c)) <= tol || Within(oa, ob, h, c, p, tol, wander);
            // for a place the range is not enough (a sea out of step covers the same range): the difference must also be no more than its own jitter
            bool Jitter(Func<VisualItem, double> p) => Math.Abs(p(h) - p(c)) <= 0.3 ||
                Within(oa, ob, h, c, p, cfg.RangeTol, cfg.HeightTol) && Math.Abs(p(h) - p(c)) <= Math.Max(oa.Step(p, a.t, cfg.TileWindowSec), ob.Step(p, b.t, cfg.TileWindowSec));
            var dist = Math.Sqrt(Sq(h.x - c.x) + Sq(h.y - c.y));
            // the client shows where the host's was a moment ago
            var late = dist > allow ? Late(oa, a.t, h, c, cfg) : dist;
            // One of several of a name, paired with one that not both cameras saw: that is another object, not this one somewhere else.
            // What can be said: the one that both did see is missing on the other side.
            if (dist > allow && several.Contains(h.key) && !(Both(h) && Both(c))) {
                foreach (var (one, side) in new[] { (h, true), (c, false) })
                    if (!capped && one.a >= 0.05 && Both(one))
                        res.Add(new(side ? "missing" : "extra", one.key, one.x, one.y, $"on the {(side ? "host" : "client")} at ({F(one.x)}, {F(one.y)}, z {F(one.z)}), not on the {(side ? "client" : "host")}", IsScenery(one)));
                continue;
            }

            var follows = apart && Math.Sqrt(Sq(c.x - h.x - camX) + Sq(c.y - h.y - camY)) <= cfg.FollowTol + cfg.SpeedFactor * Math.Max(x.Speed, y.Speed);
            matched.Add(new Matched(ia, ib, h, c, x.Track, y.Track));
            // the tighter height limit is for levels (water): things that change height, or exist once; not one of many placed at random
            var level = !several.Contains(h.key) || Height(oa) > cfg.HeightTol || Height(ob) > cfg.HeightTol;
            static double Height(Own o) => o.Range(PY) is var (lo, hi) ? hi - lo : 0;
            if ((late > allow || level && Math.Abs(h.y - c.y) > cfg.HeightTol + cfg.SpeedFactor * Math.Max(0, Math.Max(x.Rise, y.Rise) - 1)) && !follows &&
                !(free && Jitter(PX) && Jitter(PY))) Add("elsewhere", $"host ({F(h.x)}, {F(h.y)}), client ({F(c.x)}, {F(c.y)}), {F(dist)} apart");
            if (Math.Abs(h.z - c.z) > cfg.ZTol) Add("z", $"z host {F(h.z)}, client {F(c.z)}");
            // for scenery only presence, place, depth and standing still (see Frozen) count
            if (scenery) continue;
            if (Math.Abs(h.a - c.a) > cfg.AlphaTol && !(free && Random(PA, 0.05, cfg.AlphaTol))) Add("alpha", $"alpha host {F(h.a)}, client {F(c.a)}");
            var ownScale = free && Random(PSx, 0.3, 0.3) && Random(PSy, 0.3, 0.3);
            if (ownScale) { }
            else if (Math.Sign(h.sx) != Math.Sign(c.sx) || Math.Sign(h.sy) != Math.Sign(c.sy)) Add("flip", $"facing: host scale ({F(h.sx)}, {F(h.sy)}), client ({F(c.sx)}, {F(c.sy)})");
            else if (Ratio(h.sx, c.sx) > cfg.ScaleRatio || Ratio(h.sy, c.sy) > cfg.ScaleRatio) Add("scale", $"scale host ({F(h.sx)}, {F(h.sy)}), client ({F(c.sx)}, {F(c.sy)})");
            // Animation phases differ between games, so frames are never compared directly (a standing one: see Frozen)
            var still = (long) (cfg.AnimSec * 1000);
            bool Still(State s, long t) => t - (s.LastChange ?? s.FirstSeen) >= still;
            // an animator clip whose loop matches the sample rate looks still: only its name counts, never the frame
            if (Still(x, a.t) && Still(y, b.t) && (h.clip != c.clip || (h.clip == null && h.sprite != c.sprite))) Add("sprite", $"host shows {Picture(h)}, client {Picture(c)}");
        }

        return res;
    }

    /// <summary>How far <paramref name="c"/> is from the way <paramref name="h"/> came in the last <see cref="VisualConfig.LagSec"/> (straight between samples).</summary>
    private static double Late(Own own, long t, VisualItem h, VisualItem c, VisualConfig cfg) {
        var k = own.Seen.FindLastIndex(o => o.t < t);
        double dx = 0, dy = 0;
        if (k >= 0 && t - own.Seen[k].t <= 800) {
            var f = Math.Min(1, cfg.LagSec * 1000 / (t - own.Seen[k].t));
            (dx, dy) = ((own.Seen[k].item.x - h.x) * f, (own.Seen[k].item.y - h.y) * f);
        }

        var len = dx * dx + dy * dy;
        var at = len == 0 ? 0 : Math.Clamp(((c.x - h.x) * dx + (c.y - h.y) * dy) / len, 0, 1);
        return Math.Sqrt(Sq(h.x + dx * at - c.x) + Sq(h.y + dy * at - c.y));
    }

    private static bool Leftover(VisualItem i, Own own, State s, VisualSample sample, VisualConfig cfg) {
        // only what was switched on during the recording: a misplaced piece of the room has been there all along
        if (i.role != "scenery" || i.key.StartsWith("entity:", StringComparison.Ordinal) || s.FirstSeen <= own.RecordingStart + 1000) return false;
        var since = sample.t - (long) (cfg.LeftoverSec * 1000);
        if (s.FirstSeen > since) return false;
        return own.Seen.Where(o => o.t >= since && o.t <= sample.t)
            .All(o => Math.Abs(o.item.x - i.x) < 0.05 && Math.Abs(o.item.y - i.y) < 0.05 && Math.Abs(o.item.sx - i.sx) < 0.01 && Math.Abs(o.item.a - i.a) < 0.01 && o.item.sprite == i.sprite);
    }

    private static bool InPlay(VisualSample s) => s.gameState == "PLAYING" && !s.transition;

    private static Dictionary<int, Anim> Anims(IReadOnlyList<VisualSample> list, List<Dictionary<VisualItem, State>> history, VisualConfig cfg) {
        var res = new Dictionary<int, Anim>();
        for (var i = 0; i < list.Count; i++) {
            // a paused or loading game holds every picture
            if (!InPlay(list[i])) continue;
            foreach (var it in list[i].items) {
                var id = history[i][it].Track;
                if (!res.TryGetValue(id, out var an)) res[id] = an = new Anim();
                an.Seen.Add((list[i].t, i, it));
            }
        }

        foreach (var an in res.Values) {
            var from = 0;
            for (var k = 1; k <= an.Seen.Count; k++) {
                if (k < an.Seen.Count && Picture(an.Seen[k].item) == Picture(an.Seen[from].item) && an.Seen[k].t - an.Seen[k - 1].t <= cfg.GapSec * 1000) continue;
                an.Runs.Add((from, k - 1));
                from = k;
            }
        }

        return res;
    }

    /// <summary>
    /// One side holds a picture while the other's animation runs, for longer than the running object ever holds one itself
    /// (idle animations rest on pictures; a fixed time cannot tell that from a stopped animator).
    /// </summary>
    private static void Frozen(VisualResult res, List<Matched> matched, Dictionary<int, Anim> host, Dictionary<int, Anim> client, IReadOnlyList<VisualSample> a, VisualConfig cfg) {
        foreach (var standsHost in new[] { true, false }) {
            var mine = standsHost ? host : client;
            var other = standsHost ? client : host;
            foreach (var group in matched.GroupBy(m => standsHost ? m.TrackA : m.TrackB)) {
                if (!mine.TryGetValue(group.Key, out var x)) continue;
                var partners = group.Select(m => standsHost ? m.TrackB : m.TrackA).Distinct().Where(other.ContainsKey).Select(id => other[id]).ToList();
                if (partners.Count == 0) continue;
                var rest = partners.Max(p => p.LongestSec);
                foreach (var (from, to) in x.Runs) {
                    var scenery = group.All(m => IsScenery(m.ItemA) && IsScenery(m.ItemB));
                    var need = Math.Max(scenery ? cfg.SceneryStillSec : cfg.AnimSec, cfg.HoldFactor * rest);
                    long start = x.Seen[from].t, end = x.Seen[to].t;
                    if ((end - start) / 1000.0 < need) continue;
                    var pairs = group.Where(m => (standsHost ? m.A : m.B) >= x.Seen[from].sample && (standsHost ? m.A : m.B) <= x.Seen[to].sample).OrderBy(m => m.A).ToList();
                    if (pairs.Count == 0 || (a[pairs[^1].A].t - a[pairs[0].A].t) / 1000.0 < cfg.DurationSec - 0.05) continue;
                    var changes = 0;
                    foreach (var p in partners) {
                        var seen = p.Seen.Where(e => e.t >= start && e.t <= end).ToList();
                        for (var k = 1; k < seen.Count; k++) if (Picture(seen[k].item) != Picture(seen[k - 1].item)) changes++;
                    }

                    // one change is a switch of state, not a running animation
                    if (changes < 2) continue;
                    var mid = pairs[pairs.Count / 2];
                    var at = standsHost ? mid.ItemA : mid.ItemB;
                    var side = standsHost ? "host" : "client";
                    res.Findings.Add(new VisualFinding {
                        Kind = "frozen", Key = mid.ItemA.key, Scene = a[mid.A].scene, X = mid.ItemA.x, Y = mid.ItemA.y,
                        Detail = $"animation stands on the {side} ({Picture(at)}) for {F((end - start) / 1000.0)} s, runs on the {(standsHost ? "client" : "host")} (longest rest there {F(rest)} s)",
                        FirstMs = a[pairs[0].A].t, LastMs = a[pairs[^1].A].t, Samples = pairs.Count, PairA = mid.A, PairB = mid.B, Scenery = scenery
                    });
                }
            }
        }
    }

    /// <summary>
    /// Neighbours under one parent that differ in the same way from the same moment to the same moment become one finding naming all of them.
    /// Call after <see cref="ApplyBaseline"/> (it matches single objects).
    /// </summary>
    public static void Group(List<VisualFinding> findings, VisualConfig cfg) {
        static string Top(string key) => key.Contains('/') ? key[..key.IndexOf('/')] : "";
        var window = cfg.GroupSec * 1000;
        for (var i = 0; i < findings.Count; i++) {
            var first = findings[i];
            if (first.Kind is "tiles" or "one-sided" or "out-of-step" or "aims-own" or "lasts" || Top(first.Key).Length == 0) continue;
            var members = new List<VisualFinding> { first };
            for (var m = 0; m < members.Count; m++)
                for (var j = findings.Count - 1; j > i; j--) {
                    var f = findings[j];
                    if (members.Contains(f) || f.Kind != first.Kind || f.Scene != first.Scene || f.Ignored != first.Ignored || f.Scenery != first.Scenery || Top(f.Key) != Top(first.Key)) continue;
                    if (Math.Abs(f.FirstMs - first.FirstMs) > window || Math.Abs(f.LastMs - first.LastMs) > window) continue;
                    if (Math.Sqrt(Sq(f.X - members[m].X) + Sq(f.Y - members[m].Y)) <= cfg.GroupDist) members.Add(f);
                }

            if (members.Count == 1) continue;
            var parts = members.Select(f => f.Key.Split('/')).ToList();
            var common = 0;
            while (parts.All(p => p.Length > common + 1 && p[common] == parts[0][common])) common++;
            var parent = string.Join("/", parts[0].Take(common));
            var names = members.Select(f => f.Key[(parent.Length + 1)..]).OrderBy(n => n, StringComparer.Ordinal).ToList();
            first.Raw = first.Detail;
            first.Members = members.Select(f => (f.Key, f.X, f.Y)).ToList();
            foreach (var f in members.Skip(1)) findings.Remove(f);
            first.Count = members.Count;
            first.Detail = $"{members.Count} objects under this parent: {string.Join(", ", names)}. First: {first.Detail}";
            first.Key = parent;
        }
    }

    private static double Ratio(double a, double b) {
        double x = Math.Abs(a), y = Math.Abs(b);
        return Math.Min(x, y) < 0.01 ? (Math.Max(x, y) < 0.01 ? 1 : double.MaxValue) : Math.Max(x, y) / Math.Min(x, y);
    }

    internal static bool SameView(VisualSample a, VisualSample b, VisualConfig cfg) =>
        Math.Abs(a.camX - b.camX) <= cfg.ViewDist && Math.Abs(a.camY - b.camY) <= cfg.ViewDist && Math.Abs(a.camZ - b.camZ) <= cfg.ViewDist &&
        Math.Abs(a.fov - b.fov) <= 0.2 && Math.Abs(a.aspect - b.aspect) <= 0.02;

    internal static byte[] Pack(byte[] rgb) {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Fastest, true)) z.Write(rgb);
        return ms.ToArray();
    }

    internal static byte[]? Rgb(VisualSample s) {
        if (s.img == null || s.imgW != ImgW || s.imgH != ImgH) return null;
        using var z = new DeflateStream(new MemoryStream(Convert.FromBase64String(s.img)), CompressionMode.Decompress);
        var buf = new byte[ImgW * ImgH * 3];
        z.ReadExactly(buf);
        return buf;
    }

    /// <summary>Luminance of the 4x4 pixel cells of each picture, computed once.</summary>
    private sealed class Cells(IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b) {
        public const int W = ImgW / Cell, H = ImgH / Cell;
        public readonly IReadOnlyList<VisualSample> A = a, B = b;
        private readonly Dictionary<VisualSample, double[]?> _cache = new(ReferenceEqualityComparer.Instance);

        public double[]? Of(VisualSample s) {
            if (_cache.TryGetValue(s, out var res)) return res;
            var rgb = Rgb(s);
            if (rgb != null) {
                res = new double[W * H];
                for (var y = 0; y < ImgH; y++)
                    for (var x = 0; x < ImgW; x++) {
                        var o = (y * ImgW + x) * 3;
                        res[y / Cell * W + x / Cell] += (0.299 * rgb[o] + 0.587 * rgb[o + 1] + 0.114 * rgb[o + 2]) / (Cell * Cell);
                    }
            }

            return _cache[s] = res;
        }
    }

    /// <summary>Where the important things are: heroes, synced entities and items marked gameplay (not the merely unknown ones).</summary>
    private static List<(double x, double y)> Important(VisualSample a, VisualSample b) {
        var res = new List<(double, double)>();
        foreach (var s in new[] { a, b }) {
            res.AddRange(s.heroes.Select(h => (h.x, h.y)));
            res.AddRange(s.items.Where(i => i.role == "gameplay" || i.key.StartsWith("entity:", StringComparison.Ordinal)).Select(i => (i.cx, i.cy)));
        }

        return res;
    }

    /// <summary>1 within <see cref="VisualConfig.WeightNear"/> units of something important, falling smoothly to the floor at <see cref="VisualConfig.WeightFar"/>.</summary>
    internal static double Weight(double x, double y, List<(double x, double y)> important, VisualConfig cfg) {
        var d = important.Count == 0 ? double.MaxValue : Math.Sqrt(important.Min(p => Sq(p.x - x) + Sq(p.y - y)));
        var t = Math.Clamp((cfg.WeightFar - d) / (cfg.WeightFar - cfg.WeightNear), 0, 1);
        return cfg.WeightFloor + (1 - cfg.WeightFloor) * t * t * (3 - 2 * t);
    }

    private static double TileWeight(VisualSample a, VisualSample b, int n, VisualConfig cfg, List<(double x, double y)>? important = null) {
        if (!VisualView.Half(a, 0, out var hw, out var hh)) return 1;
        return Weight(a.camX + ((n % TilesX + 0.5) / TilesX * 2 - 1) * hw, a.camY + ((n / TilesX + 0.5) / TilesY * 2 - 1) * hh, important ?? Important(a, b), cfg);
    }

    /// <summary>Per tile how far the cells lie outside the range of the other picture's neighbouring cells (both directions): a few pixels of lag cost nothing.</summary>
    private static double[] ShiftedMeans(double[] x, double[] y) {
        const int per = Cells.W / TilesX;
        double[] Near(double[] from, double[] to) {
            var res = new double[TilesX * TilesY];
            for (var cy = 0; cy < Cells.H; cy++)
                for (var cx = 0; cx < Cells.W; cx++) {
                    double low = double.MaxValue, high = double.MinValue;
                    for (var ny = Math.Max(0, cy - 1); ny <= Math.Min(Cells.H - 1, cy + 1); ny++)
                        for (var nx = Math.Max(0, cx - 1); nx <= Math.Min(Cells.W - 1, cx + 1); nx++)
                        {
                            low = Math.Min(low, to[ny * Cells.W + nx]);
                            high = Math.Max(high, to[ny * Cells.W + nx]);
                        }
                    var v = from[cy * Cells.W + cx];
                    res[cy / per * TilesX + cx / per] += Math.Max(0, Math.Max(low - v, v - high)) / (per * per);
                }

            return res;
        }

        var ab = Near(x, y);
        var ba = Near(y, x);
        return ab.Select((v, i) => Math.Max(v, ba[i])).ToArray();
    }

    private static double[] TileMeans(double[] x, double[] y) {
        const int per = Cells.W / TilesX;
        var res = new double[TilesX * TilesY];
        for (var cy = 0; cy < Cells.H; cy++)
            for (var cx = 0; cx < Cells.W; cx++)
                res[cy / per * TilesX + cx / per] += Math.Abs(x[cy * Cells.W + cx] - y[cy * Cells.W + cx]) / (per * per);
        return res;
    }

    /// <summary>
    /// One side around one moment (same view only): per tile how much it changes from sample to sample by itself (the third largest step, so that
    /// the onset and end of a fault do not count as its own movement), and its average picture.
    /// </summary>
    private static (double[] own, double[] average) Around(Cells cells, IReadOnlyList<VisualSample> list, int i, VisualConfig cfg) {
        var window = (long) (cfg.TileWindowSec * 1000);
        var from = i;
        while (from > 0 && list[i].t - list[from - 1].t <= window) from--;
        var sum = new double[Cells.W * Cells.H];
        var steps = new List<double[]>();
        double[]? prev = null;
        var n = 0;
        for (var k = from; k < list.Count && list[k].t - list[i].t <= window; k++) {
            var s = list[k];
            var g = s.scene == list[i].scene && InPlay(s) && SameView(s, list[i], cfg) ? cells.Of(s) : null;
            if (g == null) { prev = null; continue; }
            for (var c = 0; c < sum.Length; c++) sum[c] += g[c];
            n++;
            if (prev != null) steps.Add(TileMeans(prev, g));
            prev = g;
        }

        var own = new double[TilesX * TilesY];
        for (var t = 0; t < own.Length; t++) own[t] = steps.Count < 3 ? 0 : steps.Select(d => d[t]).OrderByDescending(v => v).ElementAt(2);
        for (var c = 0; c < sum.Length; c++) sum[c] /= Math.Max(1, n);
        return (own, sum);
    }

    /// <summary>
    /// Per tile the difference of the pair; on tiles that move by themselves 0 or 255 (see below); null entry = masked (a hero is there);
    /// null result = the images cannot be compared.
    /// </summary>
    private static double?[]? BadTiles(Cells cells, int ia, int ib, VisualConfig cfg) {
        var a = cells.A[ia];
        var b = cells.B[ib];
        if (a.img == null || b.img == null || !SameView(a, b, cfg)) return null;
        var x = cells.Of(a);
        var y = cells.Of(b);
        if (x == null || y == null) return null;
        var diff = TileMeans(x, y);
        var res = new double?[diff.Length];
        for (var n = 0; n < res.Length; n++) res[n] = diff[n];
        var (ownA, avgA) = Around(cells, cells.A, ia, cfg);
        var (ownB, avgB) = Around(cells, cells.B, ib, cfg);
        var avg = TileMeans(avgA, avgB);
        var ring = cfg.Importance ? NearHeroes(a, b, cfg.HeroRadius) : [];
        var shifted = ring.Count > 0 ? ShiftedMeans(x, y) : diff;
        for (var n = 0; n < res.Length; n++) {
            var own = Math.Max(ownA[n], ownB[n]);
            var d = ring.Contains(n) ? shifted[n] : diff[n];
            res[n] = d;
            if (own <= cfg.TileTol / 2) continue; // a still tile: the difference of the pair says it all
            // a moving one differs when the pair is further apart than the movement explains, or when the two differ on average
            var average = avg[n] > cfg.TileAvgTol ? avg[n] * cfg.TileTol / cfg.TileAvgTol : 0;
            res[n] = Math.Max(d > cfg.TileTol && d > own ? d : 0, average);
        }

        foreach (var n in NearHeroes(a, b, cfg.Importance ? cfg.HeroCore : cfg.HeroRadius)) res[n] = null;
        LateTiles(cells, ia, ib, res, cfg);
        // a difference over much of the picture counts as it is
        if (!cfg.Importance || res.Count(v => v > cfg.TileTol) >= cfg.LargeShare * res.Length) return res;
        var important = Important(a, b);
        for (var n = 0; n < res.Length; n++) if (res[n] is { } v) res[n] = v * TileWeight(a, b, n, cfg, important);
        return res;
    }

    /// <summary>A tile that the first game's picture shortly before shows the second's way, or the second's shortly after shows the first's, is only late.</summary>
    private static void LateTiles(Cells cells, int ia, int ib, double?[] res, VisualConfig cfg) {
        if (!res.Any(v => v > cfg.TileTol)) return;
        var lag = (long) (cfg.LagSec * 1000);
        var a = cells.A[ia];
        var b = cells.B[ib];
        void Fit(VisualSample other, double[]? x, double[]? y) {
            if (x == null || y == null || other.scene != a.scene || !InPlay(other) || !SameView(a, b.t == other.t ? a : other, cfg)) return;
            var d = TileMeans(x, y);
            for (var n = 0; n < res.Length; n++) if (res[n] > cfg.TileTol && d[n] <= cfg.TileTol) res[n] = d[n];
        }

        for (var k = ia - 1; k >= 0 && b.t - cells.A[k].t <= lag; k--)
            if (cells.A[k].t < b.t) Fit(cells.A[k], cells.Of(cells.A[k]), cells.Of(b));
        for (var k = ib + 1; k < cells.B.Count && cells.B[k].t - a.t <= lag; k++)
            if (cells.B[k].t > a.t && SameView(a, cells.B[k], cfg)) Fit(cells.B[k], cells.Of(a), cells.Of(cells.B[k]));
    }

    private static HashSet<int> NearHeroes(VisualSample a, VisualSample b, double radius) {
        var res = new HashSet<int>();
        foreach (var s in new[] { a, b }) {
            if (!VisualView.Half(s, 0, out var hw, out var hh)) continue;
            foreach (var h in s.heroes) {
                int Tile(double world, double cam, double half, int n) => (int) Math.Floor(((world - cam) / half + 1) / 2 * n);
                for (var ty = Math.Max(0, Tile(h.y - radius, s.camY, hh, TilesY)); ty <= Math.Min(TilesY - 1, Tile(h.y + radius, s.camY, hh, TilesY)); ty++)
                    for (var tx = Math.Max(0, Tile(h.x - radius, s.camX, hw, TilesX)); tx <= Math.Min(TilesX - 1, Tile(h.x + radius, s.camX, hw, TilesX)); tx++)
                        res.Add(ty * TilesX + tx);
            }
        }

        return res;
    }
}
