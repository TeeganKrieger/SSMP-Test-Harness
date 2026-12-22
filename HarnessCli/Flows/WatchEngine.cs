using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>
/// The brain of `harness watch-sync`: takes what the runner fetched (status of both games, entity lists, world values, events) and decides what is a sync problem.
/// No I/O and no clock (times are seconds since the start), so the whole behaviour is selftested with made-up data (WatchSelfTest.cs).
/// </summary>
internal sealed class WatchEngine {
    public readonly WatchConfig Cfg;
    public readonly string Host, Client;
    public readonly FindingBook Book = new();
    public readonly WatchEvents Events;
    public readonly TogetherGate Together = new();
    private readonly EpisodeTracker _ent, _world, _health, _arena;
    private SideSnap? _prevH, _prevC;
    private readonly HashSet<string> _aliveH = new(StringComparer.Ordinal), _aliveC = new(StringComparer.Ordinal);
    private double _prevT = -1;
    private double _lastStatusT = -1;
    private Gate _lastGate = Gate.Down;
    private double _worldSince = -1;
    private bool _worldFirst = true;
    private double _now;
    private readonly string?[] _proc = new string?[2];

    // what was compared, for the final report
    public int Polls, EntitySamples, WorldChecks, WorldKeysCompared, ItemKeysCompared, MaxUnregistered;
    public long EntityPairsCompared;
    public readonly HashSet<string> DistinctEntities = new(StringComparer.Ordinal);
    public readonly Dictionary<Gate, double> TimeByGate = new();
    public readonly Dictionary<string, double> ReadySecondsByScene = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> SceneVisits = new(StringComparer.Ordinal);
    public readonly List<string> Timeline = new();
    public readonly List<JsonObject> Ring = new();
    public Gate Gate => _lastGate;
    public bool ClientRestarts, HostRestarts;
    public int Restarts;
    public string? HostScene, ClientScene;
    public readonly Dictionary<string, List<double>> FpsSamples = new() { ["host"] = new(), ["client"] = new() };

    public WatchEngine(WatchConfig cfg, string host, string client) {
        Cfg = cfg;
        Host = host;
        Client = client;
        _ent = new EpisodeTracker(cfg);
        _world = new EpisodeTracker(Copy(cfg, c => c.GapSec = Math.Max(c.GapSec, 4 * c.FlagPollSec)));
        _arena = new EpisodeTracker(Copy(cfg, c => c.GapSec = Math.Max(c.GapSec, 4 * c.PollSec)));
        _health = new EpisodeTracker(Copy(cfg, c => c.GapSec = Math.Max(c.GapSec, 4 * c.PollSec)));
        Events = new WatchEvents(cfg, Book, host) { OnRevive = id => Emit(_ent.NoteRevive(id, _now)) };
    }

    private static WatchConfig Copy(WatchConfig c, Action<WatchConfig> edit) { var n = (WatchConfig) c.Clone(); edit(n); return n; }

    private readonly List<Note> _pending = new();

    private void Emit(IEnumerable<TrackEvent> evs) {
        foreach (var e in evs) {
            Book.Note(e);
            var ep = e.Ep;
            switch (e.What) {
                case "confirmed":
                case "escalated":
                    _pending.Add(new Note(ep.Level, $"{ep.Kind}{(e.What == "escalated" ? " (now certain)" : "")}: {ep.Detail} [{ep.Scene}, {Hx.F(ep.Duration)}s{(ep.Preexisting ? ", already there at first look" : "")}]{(ep.Hint.Length > 0 ? " - " + ep.Hint : "")}"));
                    break;
                case "resolved":
                    _pending.Add(new Note(Level.Info, $"cleared after {Hx.F(ep.Duration)}s: {ep.Kind} {ep.Type} #{ep.Id}"));
                    break;
            }
        }
    }

    private List<Note> Take() { var l = _pending.ToList(); _pending.Clear(); return l; }

    /// <summary>Transient differences (seen, but gone before their threshold) by kind, over all trackers.</summary>
    public Dictionary<string, int> Transient() {
        var res = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in new[] { _ent, _world, _health, _arena }) foreach (var kv in t.TransientByKind) res[kv.Key] = res.GetValueOrDefault(kv.Key) + kv.Value;
        return res;
    }

    public IEnumerable<Episode> OpenEpisodes => _ent.Open.Concat(_world.Open).Concat(_health.Open).Concat(_arena.Open);

    /// <summary>One status sample of both players. <paramref name="hostRttMs"/> = how long the status call took (hang sign).</summary>
    public List<Note> OnStatus(double t, StatusObs h, StatusObs c, double hostRttMs = 0, double clientRttMs = 0) {
        _now = t;
        Polls++;
        HostScene = h.Scene; ClientScene = c.Scene;
        var gate = Together.Update(t, h, c, Cfg);
        if (_lastStatusT >= 0) TimeByGate[_lastGate] = TimeByGate.GetValueOrDefault(_lastGate) + (t - _lastStatusT);
        if (_lastGate == Gate.Ready && _lastStatusT >= 0 && Together.Scene != null) ReadySecondsByScene[Together.Scene] = ReadySecondsByScene.GetValueOrDefault(Together.Scene) + (t - _lastStatusT);
        _lastStatusT = t;
        if (gate != _lastGate) Timeline.Add($"{t:0}s {_lastGate} -> {gate}{(Together.Reason.Length > 0 ? " (" + Together.Reason + ")" : "")}{(Together.Scene != null ? " in " + Together.Scene : "")}");

        // restarts: a new process id on an instance
        for (var i = 0; i < 2; i++) {
            var s = i == 0 ? h : c;
            if (s.Process != null && _proc[i] != null && s.Process != _proc[i]) {
                Restarts++;
                if (i == 0) HostRestarts = true; else ClientRestarts = true;
                Timeline.Add($"{t:0}s {(i == 0 ? Host : Client)} restarted (new game process)");
                _pending.Add(new Note(Level.Info, $"{(i == 0 ? Host : Client)} restarted: comparison starts again when both are back in the same scene"));
                _worldSince = -1; _worldFirst = true;
            }

            if (s.Process != null) _proc[i] = s.Process;
        }

        if (Together.Changed || gate is Gate.Apart or Gate.Busy or Gate.Down) {
            if (_lastGate is Gate.Ready or Gate.Settling || Together.Changed) {
                Emit(_ent.Interrupt(t));
                Emit(_arena.Interrupt(t));
                Events.Pairs.Clear();
                _prevH = _prevC = null;
                _aliveH.Clear(); _aliveC.Clear();
                _ent.ResetStart();
            }
        }

        if (Together.Changed && gate == Gate.Settling && Together.Scene != null) SceneVisits[Together.Scene] = SceneVisits.GetValueOrDefault(Together.Scene) + 1;
        _lastGate = gate;

        // world data needs both in a game, not the same scene
        var inGame = h.Ok && c.Ok && h.Connected && c.Connected && h.GameState is "PLAYING" or "PAUSED" or "CUTSCENE" && c.GameState is "PLAYING" or "PAUSED" or "CUTSCENE";
        if (!inGame) { _worldSince = -1; _worldFirst = true; } else if (_worldSince < 0) _worldSince = t;

        HealthDiffs(t, h, c, hostRttMs, clientRttMs);
        var res = Take();
        Ring.Add(Digest(t));
        if (Ring.Count > 14) Ring.RemoveAt(0);
        return res;
    }

    private void HealthDiffs(double t, StatusObs h, StatusObs c, double hostRtt, double clientRtt) {
        var diffs = new List<Diff>();
        foreach (var (name, s, rtt, side) in new[] { (Host, h, hostRtt, "host"), (Client, c, clientRtt, "client") }) {
            if (!s.Ok) {
                if (s.Error?.StartsWith("gone") != true) diffs.Add(new Diff("hang", name, name, "(game)", $"{name} does not answer: {Hx.Trunc(s.Error, 80)}", 999));
                continue;
            }

            if (rtt / 1000.0 > Cfg.HangRttSec) diffs.Add(new Diff("hang", name, name, "(game)", $"{name} answered the status call only after {Hx.F(rtt / 1000.0)}s", rtt / 1000.0));
            if (s.FpsAvg is { } fps) {
                FpsSamples[side].Add(fps);
                if (FpsSamples[side].Count > 20000) FpsSamples[side].RemoveRange(0, 10000);
                if (s.GameState == "PLAYING" && !s.Paused && !s.Transition && fps < Cfg.FpsLow)
                    diffs.Add(new Diff("fps", name, name, s.Scene ?? "?", $"{name} runs at {Hx.F(fps)} fps (min {Hx.F(s.FpsMin ?? 0)})", fps, Hint: s.Focused ? "" : "its window is not focused: the game may be throttled"));
            }
        }

        Emit(_health.Update(t, diffs));
    }

    /// <summary>Wanted this poll: the entity lists of both players (only when comparing makes sense).</summary>
    public bool WantEntities => _lastGate == Gate.Ready;
    public bool WantWorld(double t) => _worldSince >= 0 && t - _worldSince >= Cfg.WorldSettleSec;
    public string? SceneNow => Together.Scene;

    public List<Note> OnEntities(double t, JsonObject? hostRes, JsonObject? clientRes) {
        _now = t;
        if (_lastGate != Gate.Ready || hostRes == null || clientRes == null) return Take();
        var h = WatchNormalize.Side(hostRes);
        var c = WatchNormalize.Side(clientRes);
        if (h.Scene != Together.Scene || c.Scene != Together.Scene) {
            // the scene changed between the status call and the entity call: drop this sample
            Emit(_ent.Interrupt(t));
            _prevH = _prevC = null;
            _aliveH.Clear(); _aliveC.Clear();
            return Take();
        }

        EntitySamples++;
        MaxUnregistered = Math.Max(MaxUnregistered, Math.Max(h.Unregistered, c.Unregistered));
        var ids = h.Ents.Keys.Union(c.Ents.Keys, StringComparer.Ordinal).ToList();
        EntityPairsCompared += ids.Count;
        foreach (var id in ids) DistinctEntities.Add($"{h.Scene}|{id}");
        var diffs = WatchCompare.Entities(h, c, _prevH, _prevC, _prevT < 0 ? 0 : t - _prevT, Cfg, _aliveH, _aliveC);
        foreach (var kv in h.Ents) if (kv.Value.Life == Life.Alive) _aliveH.Add(kv.Key);
        foreach (var kv in c.Ents) if (kv.Value.Life == Life.Alive) _aliveC.Add(kv.Key);
        Emit(_ent.Update(t, diffs));
        _prevH = h; _prevC = c; _prevT = t;
        return Take();
    }

    /// <summary>arena/state of both games (doors, battle progress, corpses; see <see cref="ArenaSync"/>). Only what lasts over <see cref="WatchConfig.ArenaLook"/> is reported.</summary>
    public List<Note> OnArena(double t, JsonObject? hostRes, JsonObject? clientRes) {
        _now = t;
        if (_lastGate != Gate.Ready || hostRes == null || clientRes == null) return Take();
        var scene = Together.Scene ?? "?";
        if ((string?) hostRes["scene"] != scene || (string?) clientRes["scene"] != scene) {
            Emit(_arena.Interrupt(t));
            return Take();
        }

        var r = ArenaSync.Compare(hostRes, clientRes, Host, Client, false, true);
        Emit(_arena.Update(t, r.Diffs.Select(d => new Diff("arena", d.Key, d.Key.Split('|')[0], scene, d.Text))));
        return Take();
    }

    /// <summary>World values of both players (PlayerData world keys; scene items of the current scene, by id).</summary>
    public List<Note> OnWorld(double t, IReadOnlyDictionary<string, string> hostPd, IReadOnlyDictionary<string, string> clientPd,
        string? scene, IReadOnlyDictionary<string, string>? hostItems, IReadOnlyDictionary<string, string>? clientItems) {
        _now = t;
        WorldChecks++;
        WorldKeysCompared = Math.Max(WorldKeysCompared, hostPd.Count);
        var diffs = WatchCompare.WorldFlags(hostPd, clientPd);
        if (scene != null && hostItems != null && clientItems != null && scene == Together.Scene && _lastGate == Gate.Ready) {
            ItemKeysCompared = Math.Max(ItemKeysCompared, hostItems.Count);
            diffs.AddRange(WatchCompare.WorldItems(scene, hostItems, clientItems));
        }

        Emit(_world.Update(t, diffs, _worldFirst));
        _worldFirst = false;
        return Take();
    }

    public List<Note> OnEvent(double t, string instance, JsonObject evt) {
        _now = t;
        var notes = Events.Ingest(t, instance, evt, _lastGate is Gate.Ready or Gate.Settling, Together.Scene ?? "?");
        notes.AddRange(Take());
        return notes;
    }

    public List<Note> Tick(double t) {
        _now = t;
        var notes = Events.Tick(t);
        notes.AddRange(Take());
        return notes;
    }

    /// <summary>Close everything at the end of the run and refresh the findings with what is still open.</summary>
    public void Finish(double t) {
        Book.Refresh(OpenEpisodes);
        _pending.Clear();
        Events.Tick(t + 60);
    }

    /// <summary>A compact picture of the state now: gate, scene, what is open. Goes into the marker snapshots and the poll ring.</summary>
    public JsonObject Digest(double t) => new() {
        ["t"] = Math.Round(t, 1), ["gate"] = _lastGate.ToString(), ["reason"] = Together.Reason, ["hostScene"] = HostScene, ["clientScene"] = ClientScene,
        ["hostEntities"] = _prevH?.Ents.Count, ["clientEntities"] = _prevC?.Ents.Count,
        ["open"] = new JsonArray(OpenEpisodes.Where(e => e.Level >= Level.Look).Select(e => (JsonNode) new JsonObject { ["kind"] = e.Kind, ["level"] = e.Level.ToString(), ["detail"] = e.Detail, ["seconds"] = Math.Round(e.Duration, 1) }).ToArray()),
        ["watching"] = OpenEpisodes.Count(e => e.Level == Level.None)
    };
}
