using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>One difference that has been seen in consecutive samples. It becomes a finding only when it lasted long enough for its kind.</summary>
internal sealed class Episode {
    public string Kind = "", Id = "", Type = "", Scene = "", Detail = "", Hint = "";
    public double Start, Last, Magnitude;
    public int Samples;
    public Level Level;
    public bool Stable, Moving, Preexisting;
    public double Duration => Last - Start;
    public string Key => Kind + "|" + Id;
}

internal sealed record TrackEvent(string What, Episode Ep, double T, Level Previous = Level.None);

/// <summary>
/// Keeps differences between consecutive samples and reports only those that last. Differences that vanish before their kind's threshold are counted as transient (network delay,
/// movement) and never reported. Gaps (pause, transition, a slow poll) and scene changes end every open difference: nothing carries over to a new scene visit.
/// </summary>
internal sealed class EpisodeTracker(WatchConfig cfg) {
    private readonly Dictionary<string, Episode> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _grace = new(StringComparer.Ordinal);
    private double _lastUpdate = -1;
    private bool _firstSample = true;
    public Dictionary<string, int> TransientByKind { get; } = new(StringComparer.Ordinal);
    public IEnumerable<Episode> Open => _open.Values;

    /// <summary>Level of an episode now (None until it lasted long enough in enough consecutive samples).</summary>
    internal static Level LevelOf(Episode e, WatchConfig c) {
        if (e.Samples < c.MinSamples) return Level.None;
        var d = e.Duration;
        Level Ramp(double look, double certain, bool canCertain = true) => d >= certain && canCertain ? Level.Certain : d >= look ? Level.Look : Level.None;
        return e.Kind switch {
            "death" => Ramp(c.DeathLook, c.DeathCertain),
            "arena" => Ramp(c.ArenaLook, c.ArenaCertain),
            "presence" => Ramp(c.PresenceLook, c.PresenceCertain),
            "dying" => Ramp(c.DyingLook, double.MaxValue, false),
            "hp" => Ramp(c.HpLook, c.HpCertain, e.Stable && e.Hint.Length == 0),
            "position" => e.Moving && e.Magnitude < c.PosFar ? Level.None : Ramp(c.PosLook, c.PosCertain, e.Stable),
            "worldflag" => Ramp(c.WorldLook, c.WorldCertain),
            "worlditem" => Ramp(c.WorldLook, double.MaxValue, false),
            "fps" => Ramp(c.FpsLookSec, c.FpsCertainSec, e.Magnitude < c.FpsCritical && e.Hint.Length == 0),
            "hang" => Ramp(c.HangLookSec, c.HangCertainSec),
            _ => Ramp(c.PresenceLook, c.PresenceCertain)
        };
    }

    /// <summary>The scene host reported a revive of this entity: its differences are not counted for a while.</summary>
    public List<TrackEvent> NoteRevive(string id, double t) {
        _grace[id] = t + cfg.ReviveGraceSec;
        var ev = new List<TrackEvent>();
        foreach (var e in _open.Values.Where(x => x.Id == id && x.Kind is "death" or "presence" or "hp" or "position" or "dying").ToList()) Close(e, t, ev, countTransient: false);
        return ev;
    }

    /// <summary>The set of differences seen in the sample at <paramref name="t"/> (an empty list is a sample without differences). Returns what changed in reporting.</summary>
    public List<TrackEvent> Update(double t, IEnumerable<Diff> diffs, bool preexistingWindow = false) {
        var ev = new List<TrackEvent>();
        if (_lastUpdate >= 0 && t - _lastUpdate > cfg.GapSec) ev.AddRange(Interrupt(t));
        _lastUpdate = t;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in diffs) {
            if (_grace.TryGetValue(d.Id, out var until) && t < until && d.Kind is "death" or "presence" or "hp" or "position" or "dying") continue;
            var key = d.Kind + "|" + d.Id;
            seen.Add(key);
            if (!_open.TryGetValue(key, out var ep)) {
                ep = new Episode { Kind = d.Kind, Id = d.Id, Type = d.Type, Scene = d.Scene, Start = t, Preexisting = preexistingWindow || _firstSample };
                _open[key] = ep;
            }

            ep.Last = t; ep.Samples++; ep.Detail = d.Detail; ep.Stable = d.Stable; ep.Moving = d.Moving; ep.Hint = d.Hint; ep.Magnitude = Math.Max(ep.Magnitude, d.Magnitude);
            var level = LevelOf(ep, cfg);
            if (level > ep.Level) {
                var prev = ep.Level;
                ep.Level = level;
                ev.Add(new TrackEvent(prev == Level.None ? "confirmed" : "escalated", ep, t, prev));
            }
        }

        foreach (var e in _open.Values.Where(x => !seen.Contains(x.Key)).ToList()) Close(e, t, ev, true);
        _firstSample = false;
        return ev;
    }

    private void Close(Episode e, double t, List<TrackEvent> ev, bool countTransient) {
        _open.Remove(e.Key);
        if (e.Level >= Level.Look) ev.Add(new TrackEvent("resolved", e, t));
        else if (countTransient) TransientByKind[e.Kind] = TransientByKind.GetValueOrDefault(e.Kind) + 1;
    }

    /// <summary>The players left the comparable state (scene change, transition, pause, restart): every open difference ends here.</summary>
    public List<TrackEvent> Interrupt(double t) {
        var ev = new List<TrackEvent>();
        foreach (var e in _open.Values.ToList()) Close(e, t, ev, true);
        _grace.Clear();
        _lastUpdate = -1;
        return ev;
    }

    /// <summary>Only for a new scene visit / restart: the next sample counts as a fresh start (differences seen then are "at arrival").</summary>
    public void ResetStart() => _firstSample = true;
}

/// <summary>Findings grouped per category, entity type and scene: one line each with a count, however often the same problem repeated.</summary>
internal sealed class FindingBook {
    internal sealed class Group {
        public string Category = "", Type = "", Scene = "";
        public Level Level;
        public int Certain, Look, Resolved, Preexisting;
        public HashSet<string> Ids = new(StringComparer.Ordinal);
        public double First = double.MaxValue, Last, MaxDuration;
        public List<string> Examples = new();
        public string Hint = "";
        public int Occurrences;
        public string Key => $"{Category}|{Type}|{Scene}";
    }

    public Dictionary<string, Group> Groups { get; } = new(StringComparer.Ordinal);

    private Group Get(string category, string type, string scene) {
        var k = $"{category}|{type}|{scene}";
        if (!Groups.TryGetValue(k, out var g)) Groups[k] = g = new Group { Category = category, Type = type, Scene = scene };
        return g;
    }

    public Group Note(TrackEvent e) {
        var ep = e.Ep;
        var g = Get(ep.Kind, ep.Type, ep.Scene);
        if (e.What == "confirmed") {
            g.Ids.Add(ep.Id);
            if (ep.Level == Level.Certain) g.Certain++; else g.Look++;
            if (ep.Preexisting) g.Preexisting++;
            g.First = Math.Min(g.First, ep.Start);
            g.Last = Math.Max(g.Last, ep.Last);
            if (g.Examples.Count < 3) g.Examples.Add(ep.Detail);
            if (ep.Hint.Length > 0) g.Hint = ep.Hint;
        } else if (e.What == "escalated") {
            if (e.Previous == Level.Look) g.Look--;
            if (ep.Level == Level.Certain) g.Certain++; else g.Look++;
        } else if (e.What == "resolved") {
            g.Resolved++;
            g.Last = Math.Max(g.Last, ep.Last);
        }

        g.MaxDuration = Math.Max(g.MaxDuration, ep.Duration);
        if (ep.Level > g.Level) g.Level = ep.Level;
        return g;
    }

    /// <summary>Open episodes at the end of the run / at a snapshot: refresh last-seen and duration of the groups they belong to.</summary>
    public void Refresh(IEnumerable<Episode> open) {
        foreach (var ep in open.Where(x => x.Level >= Level.Look)) {
            var g = Get(ep.Kind, ep.Type, ep.Scene);
            g.Last = Math.Max(g.Last, ep.Last);
            g.MaxDuration = Math.Max(g.MaxDuration, ep.Duration);
        }
    }

    /// <summary>A single occurrence (an event, an unmatched effect, an exception). Level is the highest seen.</summary>
    public Group Occurrence(string category, string type, string scene, Level level, double t, string example, string? id = null, string hint = "") {
        var g = Get(category, type, scene);
        g.Occurrences++;
        if (level > g.Level) g.Level = level;
        if (level == Level.Certain) g.Certain++; else if (level == Level.Look) g.Look++;
        if (id != null) g.Ids.Add(id);
        g.First = Math.Min(g.First, t);
        g.Last = Math.Max(g.Last, t);
        if (g.Examples.Count < 3 && !g.Examples.Contains(example)) g.Examples.Add(example);
        if (hint.Length > 0) g.Hint = hint;
        return g;
    }

    /// <summary>Raise the level of a group (pair statistics decide it only after counting).</summary>
    public void SetLevel(string category, string type, string scene, Level level) {
        var g = Get(category, type, scene);
        if (level > g.Level) g.Level = level;
    }
}

/// <summary>
/// Matches an event on one player with its counterpart on the other within a time window (effect sent by the scene host / replayed by the client, shake on both, boss title shown on both,
/// boss reward sent / granted). Events can arrive in any order across the two sources. What is left after the window is unmatched.
/// </summary>
internal sealed class PairBook {
    internal sealed record Item(string Key, double T, string Src, char Role, string Example, string Scene);
    private readonly List<Item> _pending = new();
    public sealed class Stat { public int A, B, Matched, UnmatchedA, UnmatchedB; public List<string> Examples = new(); public string Scene = ""; }
    public Dictionary<string, Stat> Stats { get; } = new(StringComparer.Ordinal);

    private Stat S(string key, string scene) {
        if (!Stats.TryGetValue(key, out var s)) Stats[key] = s = new Stat { Scene = scene };
        return s;
    }

    /// <summary>Role 'A' = the origin (sent / host side), 'B' = the counterpart (replayed / other side).</summary>
    public void Add(string key, char role, double t, string src, string example, string scene, double window) {
        var s = S(key, scene);
        if (role == 'A') s.A++; else s.B++;
        var other = role == 'A' ? 'B' : 'A';
        var i = _pending.FindIndex(p => p.Key == key && p.Role == other && p.Src != src && Math.Abs(p.T - t) <= window);
        if (i >= 0) { _pending.RemoveAt(i); s.Matched++; return; }
        _pending.Add(new Item(key, t, src, role, example, scene));
    }

    /// <summary>Items older than the window are unmatched now. Returns them.</summary>
    public List<Item> Expire(double now, Func<string, double> window) {
        var gone = _pending.Where(p => now - p.T > window(p.Key)).ToList();
        foreach (var g in gone) {
            _pending.Remove(g);
            var s = S(g.Key, g.Scene);
            if (g.Role == 'A') s.UnmatchedA++; else s.UnmatchedB++;
            if (s.Examples.Count < 3 && !s.Examples.Contains(g.Example)) s.Examples.Add(g.Example);
        }

        return gone;
    }

    /// <summary>Drop what is pending (players apart, scene change): a pair across a scene change is no pair.</summary>
    public void Clear() => _pending.Clear();
}
