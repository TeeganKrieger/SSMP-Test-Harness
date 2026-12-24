using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// "arena" scenario step (flows/boss-start.json, flows/boss-defeat-shared.json): BOTH players must stand IN the arena, on solid floor, with the boss in their camera view,
/// while the fight runs. Generic (no per-boss data needed): the boss position, the camera lock areas (CameraLockArea, plugin command arena/probe) and each player's camera
/// view say where the arena is; a hero that is outside is moved onto a floor spot near the boss (inside the arena, not in a hazard or terrain, the two heroes on
/// different sides or at least MinGap apart). Per-boss data (bosses.json arenaMinX/arenaMaxX/arenaX/arenaY) wins over the live scene where given.
/// Bosses that fly, hide off screen or sit in the background are not chased: when the boss is outside the arena or has arenaRef=arena the arena centre is the reference.
/// Never fails the step: a hero that cannot be placed is a WARNING in the result (the boss verdict is separate). A hero that is not controllable (intro/cutscene) is not
/// moved (waits up to waitMs): an intro must not be interrupted.
/// The decision logic is pure (Evaluate / ArenaRectOf / Candidates / Choose), see ArenaSelfTest.
/// </summary>
public static class Arena {
    public const double MinGap = 3.0;          // heroes closer than this to each other count as stacked
    public const double BossClear = 2.5;       // never closer than this (x) to a boss body that is the reference
    public const double EdgeMargin = 1.5;      // keep this far inside the arena edges
    public const double ViewMargin = 1.0;      // boss must be this far inside the view rectangle
    public const double FootToCentre = 1.6;    // a standing hero's position is this far above the floor
    public const double LevelBand = 3.0;       // a spot is "on the same level" within this height of where a hero stands

    public sealed record Rect(double MinX, double MaxX, double MinY, double MaxY) {
        public double CenterX => (MinX + MaxX) / 2;
        public double Area => Math.Max(0, MaxX - MinX) * Math.Max(0, MaxY - MinY);
        public bool Contains(double x, double y, double margin = 0) => x >= MinX + margin && x <= MaxX - margin && y >= MinY - 1 && y <= MaxY + 1;
        public bool ContainsX(double x, double margin = 0) => x >= MinX + margin && x <= MaxX - margin;
        public override string ToString() => $"x {MinX:0.#}..{MaxX:0.#} y {MinY:0.#}..{MaxY:0.#}";
    }

    public sealed record LockArea(string Name, Rect? Bounds, int Priority);

    /// <summary>What the plugin reports for one player (null probe fields = plugin without arena/probe or value unknown).</summary>
    public sealed record HeroState(string Name, string? Scene, double? X, double? Y, bool? Controllable, Rect? View, IReadOnlyList<string> HeroLockAreas,
        IReadOnlyList<string> BossLockAreas, bool? BossInView, IReadOnlyList<LockArea> LockAreas, double? SceneW = null, double? SceneH = null);

    public sealed record BossState(double? X, double? Y, bool Active, bool ArenaRef);

    public sealed record ArenaInfo(Rect Rect, string Source, double RefX, double RefY, bool BossIsRef, string RefNote);

    public sealed record Verdict(bool Ok, string Reason);

    public sealed record Spot(double X, double Y);

    public sealed record Probed(double X, double Y, double? FloorY, string? Problem, string? Hazard, IReadOnlyList<string> LockAreas);

    public sealed record Data(double? MinX, double? MaxX, double? X, double? Y);

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Pure decision logic
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Arena rectangle and the reference point spots are chosen around. Order: data arenaMinX/MaxX (+ lock area / boss for y) > the smallest highest-priority lock area that contains the boss
    /// (or, with no boss, the heroes' shared lock area) > a rectangle around the boss as wide as one camera view (clipped to the scene). The boss is the reference unless it is
    /// outside the arena (flying away / hidden / background), inactive with no better knowledge, or the data says arenaRef=arena; then the arena centre at its lower edge is.
    /// </summary>
    public static ArenaInfo? ArenaRectOf(Data data, BossState boss, IReadOnlyList<HeroState> heroes, IReadOnlyList<Spot>? gates = null) {
        var sceneW = heroes.FirstOrDefault(h => h.SceneW != null)?.SceneW;
        var sceneH = heroes.FirstOrDefault(h => h.SceneH != null)?.SceneH;
        // a boss that waits outside the scene (above the ceiling, before it appears) says nothing about where the arena is, except its x
        var bossX = boss.X;
        if (boss.X != null && boss.Y != null && (boss.Y < 0 || boss.X < 0 || boss.Y > sceneH || boss.X > sceneW)) boss = boss with { X = null, Y = null };
        var anyHero = heroes.FirstOrDefault(h => h.X != null);
        var areas = heroes.SelectMany(h => h.LockAreas).Where(a => a.Bounds != null).GroupBy(a => a.Name).Select(g => g.First()).ToList();
        LockArea? lockOfBoss = null;
        if (boss.X != null && boss.Y != null)
            lockOfBoss = areas.Where(a => a.Bounds!.Contains(boss.X.Value, boss.Y.Value)).OrderByDescending(a => a.Priority).ThenBy(a => a.Bounds!.Area).FirstOrDefault();
        Rect? rect = null;
        var source = "";
        if (data.MinX != null && data.MaxX != null) {
            var yMin = lockOfBoss?.Bounds?.MinY ?? (boss.Y ?? data.Y ?? anyHero?.Y ?? 0) - 12;
            var yMax = lockOfBoss?.Bounds?.MaxY ?? (boss.Y ?? data.Y ?? anyHero?.Y ?? 0) + 12;
            rect = new Rect(data.MinX.Value, data.MaxX.Value, yMin, yMax);
            source = "data arenaMinX/arenaMaxX";
        } else if (lockOfBoss != null) {
            rect = lockOfBoss.Bounds;
            source = $"camera lock area '{lockOfBoss.Name}' containing the boss";
        } else if (boss.X == null) {
            // No boss to compare with: the lock area all heroes stand in, else the data point.
            var shared = areas.Where(a => heroes.Where(h => h.X != null).All(h => a.Bounds!.Contains(h.X!.Value, h.Y ?? 0))).OrderByDescending(a => a.Priority).ThenBy(a => a.Bounds!.Area).FirstOrDefault();
            if (shared != null) { rect = shared.Bounds; source = $"camera lock area '{shared.Name}' of the heroes (no boss entity)"; }
            else if (data.X != null) {
                rect = new Rect(data.X.Value - 12, data.X.Value + 12, (data.Y ?? anyHero?.Y ?? 0) - 10, (data.Y ?? anyHero?.Y ?? 0) + 10);
                source = "data arenaX (no boss entity, no lock area)";
            }
        }

        // A boss just past the edge of the area a hero stands in still fights there; the room spanning its x may be a floor lower.
        if (rect == null && boss.X != null && boss.Y != null) {
            var here = areas.Where(a => DistX(a.Bounds!, boss.X.Value) <= 3 && DistY(a.Bounds!, boss.Y.Value) <= 3 &&
                                        heroes.Any(h => h.X != null && h.Y != null && a.Bounds!.Contains(h.X.Value, h.Y.Value))).OrderByDescending(a => a.Priority).ThenBy(a => a.Bounds!.Area).FirstOrDefault();
            if (here != null) { rect = here.Bounds; source = $"camera lock area '{here.Name}' of the heroes (boss just outside it)"; }
        }

        // Boss outside every lock area (flying high above / hidden): the lock area right below/above it, if one spans the boss's x. Not chased: the arena is the reference.
        if (rect == null && boss.X != null && boss.Y != null) {
            var near = areas.Where(a => a.Bounds!.ContainsX(boss.X.Value) && DistY(a.Bounds!, boss.Y.Value) <= 40).OrderBy(a => DistY(a.Bounds!, boss.Y.Value)).ThenBy(a => a.Bounds!.Area).FirstOrDefault();
            if (near != null) { rect = near.Bounds; source = $"camera lock area '{near.Name}' spanning the boss's x (boss itself is outside every lock area)"; }
        }

        if (rect == null && gates != null && BetweenGates(gates, bossX ?? anyHero?.X) is { } between) { rect = between; source = "between the arena gates"; }

        if (rect == null && boss.X != null && boss.Y != null) {
            var hw = heroes.Select(h => h.View).FirstOrDefault(v => v != null) is { } v ? (v.MaxX - v.MinX) / 2 : 17;
            var hh = heroes.Select(h => h.View).FirstOrDefault(v => v != null) is { } v2 ? (v2.MaxY - v2.MinY) / 2 : 9;
            rect = new Rect(Math.Max(0, boss.X.Value - hw), Math.Min(sceneW ?? double.MaxValue, boss.X.Value + hw), Math.Max(0, boss.Y.Value - hh), Math.Min(sceneH ?? double.MaxValue, boss.Y.Value + hh));
            source = "around the boss (one camera view wide; no lock area, no data)";
        }

        // an impossible box (min above max, or a sliver) is no arena
        if (rect == null || rect.MaxX - rect.MinX < 4 || rect.MaxY - rect.MinY < 2) return null;
        // Boss as reference only when it is a body inside the arena that the data does not call hidden/flying.
        var bossInside = boss.X != null && boss.Y != null && rect.Contains(boss.X.Value, boss.Y.Value, 0);
        var bossIsRef = bossInside && !boss.ArenaRef && boss.Active;
        // An inactive boss (before the start) at a spot inside the arena is still the best reference when nothing else is known.
        if (!bossIsRef && bossInside && !boss.ArenaRef && source.StartsWith("around the boss")) bossIsRef = true;
        var note = bossIsRef ? "boss position" : boss.ArenaRef ? "arena centre (arenaRef=arena: boss flies/hides)" : boss.X == null ? "arena centre (no boss entity)"
            : !bossInside ? "arena centre (boss is outside the arena: flying/hidden/background)" : "arena centre (boss not active yet)";
        double refX, refY;
        if (bossIsRef) { refX = boss.X!.Value; refY = boss.Y!.Value; }
        else {
            refX = data.X ?? rect.CenterX;
            refY = data.Y ?? rect.MinY + 3;
        }

        return new ArenaInfo(rect, source, refX, refY, bossIsRef, note);
    }

    /// <summary>The box between the nearest arena gate left and right of x.</summary>
    private static Rect? BetweenGates(IReadOnlyList<Spot> gates, double? x) {
        if (x == null) return null;
        var left = gates.Where(g => g.X < x).OrderByDescending(g => g.X).FirstOrDefault();
        var right = gates.Where(g => g.X > x).OrderBy(g => g.X).FirstOrDefault();
        if (left == null || right == null || right.X - left.X > 120) return null;
        var y = (left.Y + right.Y) / 2;
        return new Rect(left.X, right.X, y - 6, y + 12);
    }

    /// <summary>The arena gates of an arena/state result: those of the battle scenes, and others named like one.</summary>
    public static List<Spot> ReadGates(JsonNode? state) =>
        (state?["battleScenes"] as JsonArray ?? []).SelectMany(b => b?["gates"] as JsonArray ?? [])
            .Concat((state?["gates"] as JsonArray ?? []).Where(g => ((string?) g?["path"] ?? "").Contains("Battle Gate", StringComparison.OrdinalIgnoreCase)))
            .Where(g => Hx.Num(g?["x"]) != null && Hx.Num(g?["y"]) != null).Select(g => new Spot(Hx.Num(g!["x"])!.Value, Hx.Num(g["y"])!.Value)).ToList();

    private static double DistX(Rect r, double x) => x < r.MinX ? r.MinX - x : x > r.MaxX ? x - r.MaxX : 0;

    private static double DistY(Rect r, double y) => y < r.MinY ? r.MinY - y : y > r.MaxY ? y - r.MaxY : 0;

    /// <summary>Is this hero already where it should be? Reasons are for the report.</summary>
    public static Verdict Evaluate(HeroState h, string? expectedScene, ArenaInfo? arena, BossState boss) {
        if (expectedScene != null && h.Scene != null && h.Scene != expectedScene) return new Verdict(false, $"in scene {h.Scene}, not {expectedScene}");
        if (h.X == null || h.Y == null) return new Verdict(false, "hero position unknown");
        if (arena == null) return new Verdict(true, "no arena reference (nothing to compare with)");
        if (!arena.Rect.Contains(h.X.Value, h.Y.Value, 0)) return new Verdict(false, $"outside the arena ({arena.Rect})");
        if (arena.BossIsRef && h.BossInView == false) return new Verdict(false, "boss is not in this player's camera view");
        if (arena.BossIsRef && h.BossLockAreas.Count > 0 && !h.BossLockAreas.Intersect(h.HeroLockAreas).Any()) return new Verdict(false, $"another camera lock zone than the boss ({string.Join("/", h.BossLockAreas)})");
        return new Verdict(true, h.BossInView == true ? "in the arena, boss in view" : "in the arena");
    }

    /// <summary>Offsets from the reference x tried on each side, nearest to the boss first (but outside its body).</summary>
    private static readonly double[] Offsets = [6, 9, 4, 12, 15, 3];

    /// <summary>
    /// Candidate x/y spots for one hero, preferred side first (-1 left of the reference, +1 right), then the other side, then the arena centre. y = reference y; the plugin
    /// snaps to the standable floor nearest to y. x stays inside the arena minus EdgeMargin and at least BossClear from a boss body.
    /// </summary>
    public static List<Spot> Candidates(ArenaInfo a, int side, IEnumerable<double>? avoidX = null) {
        var list = new List<Spot>();
        void Add(double x) {
            x = Math.Clamp(x, a.Rect.MinX + EdgeMargin, Math.Max(a.Rect.MinX + EdgeMargin, a.Rect.MaxX - EdgeMargin));
            if (a.BossIsRef && Math.Abs(x - a.RefX) < BossClear) return;
            if (avoidX != null && avoidX.Any(o => Math.Abs(o - x) < MinGap)) return;
            if (!list.Any(s => Math.Abs(s.X - x) < 0.5)) list.Add(new Spot(Math.Round(x, 1), Math.Round(a.RefY, 1)));
        }

        foreach (var s in new[] { side, -side })
            foreach (var o in Offsets) Add(a.RefX + s * o);
        Add(a.Rect.CenterX);
        return list;
    }

    /// <summary>First probed candidate a hero can stand on: floor found, no terrain/hazard problem, floor inside the arena, not inside the boss, clear of the other hero.</summary>
    public static (Probed? spot, string why) Choose(IReadOnlyList<Probed> probed, ArenaInfo a, IEnumerable<double>? otherHeroX, double? standY = null) {
        // first a floor at the height a hero stands at now: a pit or a pool below the arena floor is in the box too
        if (standY is { } y) {
            var level = probed.Where(p => p.FloorY is { } f && Math.Abs(f + FootToCentre - y) <= LevelBand).ToList();
            if (level.Count > 0 && Choose(level, a, otherHeroX) is { spot: not null } found) return found;
        }

        var why = new List<string>();
        foreach (var p in probed) {
            if (p.FloorY == null) { why.Add($"x {p.X:0.#}: no floor"); continue; }
            if (p.Problem != null) { why.Add($"x {p.X:0.#}: {p.Problem}"); continue; }
            if (p.Hazard != null) { why.Add($"x {p.X:0.#}: hazard {p.Hazard}"); continue; }
            if (!a.Rect.Contains(p.X, p.FloorY.Value + 1, 0)) { why.Add($"x {p.X:0.#}: floor y {p.FloorY:0.#} outside the arena"); continue; }
            if (a.BossIsRef && Math.Abs(p.X - a.RefX) < BossClear && Math.Abs(p.FloorY.Value + 1 - a.RefY) < 3) { why.Add($"x {p.X:0.#}: inside the boss"); continue; }
            if (otherHeroX != null && otherHeroX.Any(o => Math.Abs(o - p.X) < MinGap)) { why.Add($"x {p.X:0.#}: on the other hero"); continue; }
            return (p, "");
        }

        return (null, probed.Count == 0 ? "no candidates" : string.Join("; ", why.Take(8)));
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // Reading the game
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    private static Rect? RectOf(JsonNode? n) =>
        n is JsonObject o && Hx.Num(o["minX"]) is { } a && Hx.Num(o["maxX"]) is { } b && Hx.Num(o["minY"]) is { } c && Hx.Num(o["maxY"]) is { } d ? new Rect(a, b, c, d) : null;

    private static List<string> Names(JsonNode? arr) => (arr as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();

    /// <summary>HeroState from a status result (scene, hero position) and an arena/probe result (may be null: plugin without it). Probe points: [0] = boss, [1] = hero.</summary>
    public static HeroState ReadHero(string name, JsonNode? status, JsonNode? probe) {
        var pos = status?["hero"]?["position"] ?? probe?["hero"]?["position"];
        var areas = new List<LockArea>();
        foreach (var a in probe?["lockAreas"] as JsonArray ?? []) areas.Add(new LockArea((string?) a?["name"] ?? "?", RectOf(a?["bounds"]), (int?) Hx.Long(a?["priority"]) ?? 0));
        var pts = probe?["points"] as JsonArray ?? [];
        var boss = pts.OfType<JsonObject>().FirstOrDefault(p => (string?) p["name"] == "boss");
        var hero = pts.OfType<JsonObject>().FirstOrDefault(p => (string?) p["name"] == "hero");
        return new HeroState(name, (string?) status?["game"]?["scene"] ?? (string?) probe?["scene"], Hx.Num(pos?["x"]), Hx.Num(pos?["y"]),
            probe?["hero"]?["controllable"]?.GetValue<bool>(), RectOf(probe?["camera"]?["view"]), Names(hero?["lockAreas"]), Names(boss?["lockAreas"]),
            boss?["inView"]?.GetValue<bool>(), areas, Hx.Num(probe?["sceneBounds"]?["w"]), Hx.Num(probe?["sceneBounds"]?["h"]));
    }

    public static Probed ReadProbed(JsonObject c) =>
        new(Hx.Num(c["x"]) ?? 0, Hx.Num(c["y"]) ?? 0, Hx.Num(c["floorY"]), (string?) c["problem"], (string?) c["hazard"], Names(c["lockAreas"]));

    /// <summary>Position of the boss entity: the active live one, else any live one, else any (inactive twin: usually the same spot). Null when there is none.</summary>
    public static BossState? ReadBoss(JsonNode? entities, bool arenaRef) {
        var all = (entities as JsonArray ?? []).OfType<JsonObject>().Where(e => Hx.Num(e["position"]?["x"]) != null).ToList();
        var e = all.FirstOrDefault(x => (bool?) x["active"] != false && (bool?) x["isDead"] != true) ?? all.FirstOrDefault(x => (bool?) x["isDead"] != true) ?? all.FirstOrDefault();
        if (e == null) return null;
        return new BossState(Hx.Num(e["position"]!["x"]), Hx.Num(e["position"]!["y"]), (bool?) e["active"] != false && (bool?) e["isDead"] != true, arenaRef);
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------
    // The step
    // ---------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Check (and, with place=true, fix) the position of every player. instances = [scene host, other, ...]. Result: ok, moved, warnings, heroes[], boss, arena, lines, summary.
    /// </summary>
    public static async Task<JsonObject> Run(IHarnessBackend b, IReadOnlyList<string> instances, string bossName, string phase, Data data, bool arenaRef, bool place, int waitMs, int settleMs, CancellationToken ct) {
        var lines = new List<string>();
        var warnings = new List<string>();
        var heroesJson = new JsonArray();
        async Task<JsonObject> Call(string inst, string cmd, JsonObject? args, int t = 20000) => await Hx.Call(b, inst, cmd, args, t);
        void Say(string l) => lines.Add(l);

        // Scene host first: its game runs the real boss (the other game only holds the SSMP clone).
        var order = instances.ToList();
        if (order.Count > 1) {
            var s0 = Hx.R(await Call(order[0], "ssmp/status", null, 8000))?["isSceneHost"]?.GetValue<bool>();
            var s1 = Hx.R(await Call(order[1], "ssmp/status", null, 8000))?["isSceneHost"]?.GetValue<bool>();
            if (Engage.PickSceneHost(order[0], order[1], s0, s1) != order[0]) order.Reverse();
        }

        // Boss: scene host's entity, else the others'.
        BossState? boss = null;
        foreach (var inst in order) {
            var r = await Call(inst, "entities", new JsonObject { ["name"] = bossName, ["includeInactive"] = true });
            boss = ReadBoss(Hx.R(r)?["entities"], arenaRef);
            if (boss != null && boss.Active) break;
        }

        string? expectedScene = null;
        {
            var st = Hx.R(await Call(order[0], "status", null, 8000));
            expectedScene = (string?) st?["game"]?["scene"];
        }

        // Controllable (not in an intro/cutscene): wait, then act; never move a hero during an intro.
        var uncontrollable = new HashSet<string>();
        var waited = DateTime.UtcNow;
        async Task<(HeroState h, JsonObject? probe)> Read(string inst, string label) {
            var st = Hx.R(await Call(inst, "status", null, 8000));
            var pts = new JsonArray();
            if (boss?.X != null) pts.Add(new JsonObject { ["name"] = "boss", ["x"] = boss.X, ["y"] = boss.Y });
            var hx = Hx.Num(st?["hero"]?["position"]?["x"]);
            var hy = Hx.Num(st?["hero"]?["position"]?["y"]);
            if (hx != null) pts.Add(new JsonObject { ["name"] = "hero", ["x"] = hx, ["y"] = hy });
            var pr = await Call(inst, "arena/probe", new JsonObject { ["points"] = pts }, 15000);
            var probe = Hx.Ok(pr) ? Hx.R(pr) as JsonObject : null;
            return (ReadHero(label, st, probe), probe);
        }

        var states = new List<HeroState>();
        while (true) {
            states.Clear();
            foreach (var inst in order) states.Add((await Read(inst, inst)).h);
            var notReady = states.Where(h => h.Controllable == false && h.Scene == expectedScene).Select(h => h.Name).ToList();
            if (notReady.Count == 0 || (DateTime.UtcNow - waited).TotalMilliseconds >= waitMs || ct.IsCancellationRequested) { foreach (var n in notReady) uncontrollable.Add(n); break; }
            await Task.Delay(1000, ct);
        }

        var noProbe = states.All(h => h.LockAreas.Count == 0 && h.View == null);
        var gates = ReadGates(Hx.R(await Call(order[0], "arena/state", new JsonObject { ["name"] = bossName }, 15000)));
        var arena = ArenaRectOf(data, boss ?? new BossState(null, null, false, arenaRef), states.Where(h => h.Scene == expectedScene).ToList(), gates);
        Say($"{phase}: boss {(boss?.X == null ? "not found" : $"at ({boss.X:0.#},{boss.Y:0.#}) {(boss.Active ? "active" : "inactive")}")}; arena {(arena == null ? "unknown" : $"{arena.Rect} from {arena.Source}; reference = {arena.RefNote} ({arena.RefX:0.#},{arena.RefY:0.#})")}");
        if (noProbe) Say("plugin has no arena/probe (or it failed): camera view and lock zones unknown, only positions are compared");

        var moved = 0;
        var chosenX = new List<double>();
        var verdicts = states.Select(h => Evaluate(h, expectedScene, arena, boss ?? new BossState(null, null, false, arenaRef))).ToList();
        // Heroes that stay are obstacles for the ones that move.
        for (var i = 0; i < states.Count; i++) if (verdicts[i].Ok && states[i].X != null && states[i].Scene == expectedScene) chosenX.Add(states[i].X!.Value);
        var finalPos = new Dictionary<string, (double x, double y)?>();
        async Task<bool> BesideMate(int i) {
            for (var j = 0; j < order.Count; j++) {
                // one that was already in place, or was put there before this one
                if (j == i || !(verdicts[j].Ok || (j < i && (bool?) heroesJson[j]?["moved"] == true))) continue;
                var mate = (await Read(order[j], order[j])).h;
                if (mate.Scene != expectedScene || mate.X is not { } x || mate.Y is not { } y || !arena!.Rect.Contains(x, y, 0)) continue;
                var set = await Call(order[i], "hero/set", new JsonObject { ["x"] = x, ["y"] = y, ["snapToFloor"] = true, ["floor"] = "below", ["floorWaitMs"] = 3000 }, 15000);
                if (!Hx.Ok(set)) continue;
                if (settleMs > 0) await Task.Delay(settleMs, ct);
                var landed = (await Read(order[i], order[i])).h.Y;
                if (landed == null || Math.Abs(landed.Value - y) > 1.5) continue;
                Say($"{order[i]}: no floor spot of its own, set down where {order[j]} stands ({x:0.#},{y:0.#})");
                return true;
            }

            return false;
        }

        for (var i = 0; i < states.Count; i++) {
            var h = states[i];
            var inst = order[i];
            var entry = new JsonObject { ["instance"] = inst, ["scene"] = h.Scene, ["before"] = h.X == null ? null : new JsonObject { ["x"] = h.X, ["y"] = h.Y }, ["bossInView"] = h.BossInView, ["verdict"] = verdicts[i].Reason, ["moved"] = false };
            string? warn = null;
            if (verdicts[i].Ok) Say($"{inst}: OK at ({h.X:0.#},{h.Y:0.#}): {verdicts[i].Reason}");
            else if (h.Scene != expectedScene) { warn = $"{inst} is in scene {h.Scene}, the fight scene is {expectedScene}: not placed (client a scene behind?)"; }
            else if (arena == null) warn = $"{inst}: no arena reference (no boss entity, no lock area, no data): not placed";
            else if (!place) Say($"{inst}: NOT in place ({verdicts[i].Reason}); place=false, left alone");
            else if (uncontrollable.Contains(inst)) warn = $"{inst}: not controllable after {waitMs / 1000.0:0.#} s (intro/cutscene?): not placed to keep the intro intact ({verdicts[i].Reason})";
            else {
                var side = i % 2 == 0 ? -1 : 1;
                var cands = Candidates(arena, side, chosenX);
                var pr = await Call(inst, "arena/probe", new JsonObject { ["candidates"] = new JsonArray(cands.Select(c => (JsonNode) new JsonObject { ["x"] = c.X, ["y"] = c.Y }).ToArray()) }, 20000);
                List<Probed> probed;
                if (Hx.Ok(pr) && Hx.R(pr)?["candidates"] is JsonArray ca) probed = ca.OfType<JsonObject>().Select(ReadProbed).ToList();
                else {
                    // Older plugin: no floor/hazard knowledge, let hero/set snapToFloor decide (floor nearest to y), hazards unchecked.
                    probed = cands.Select(c => new Probed(c.X, c.Y, c.Y, null, null, [])).ToList();
                    Say($"{inst}: arena/probe unavailable ({Hx.Err(pr)}): spots are not checked for hazards");
                }

                var standY = states.Where(o => o.X != null && o.Y != null && o.Scene == expectedScene && arena.Rect.Contains(o.X.Value, o.Y.Value, 0))
                    .OrderBy(o => o.Name == h.Name ? 0 : 1).Select(o => o.Y).FirstOrDefault();
                var lowered = false;
                for (var attempt = 0; attempt < 3; attempt++) {
                    var (spot, why) = Choose(probed, arena, chosenX, standY);
                    // a boss high in the air: the floor nearest to its height may be above the arena (Trobbio's stage), so look once from where heroes stand
                    if (spot == null && !lowered && Hx.Ok(pr)) {
                        lowered = true;
                        var from = standY ?? arena.Rect.MinY + 3;
                        var low = await Call(inst, "arena/probe", new JsonObject { ["candidates"] = new JsonArray(cands.Select(c => (JsonNode) new JsonObject { ["x"] = c.X, ["y"] = from }).ToArray()) }, 20000);
                        if (Hx.Ok(low) && Hx.R(low)?["candidates"] is JsonArray lower) probed = lower.OfType<JsonObject>().Select(ReadProbed).ToList();
                        (spot, why) = Choose(probed, arena, chosenX, standY);
                    }

                    if (spot == null) { warn = $"{inst}: NO floor spot found in the arena {arena.Rect} ({why}); left at ({h.X:0.#},{h.Y:0.#}) ({verdicts[i].Reason})"; break; }
                    var set = await Call(inst, "hero/set", new JsonObject { ["x"] = spot.X, ["y"] = spot.FloorY!.Value + 0.5, ["snapToFloor"] = true, ["floorWaitMs"] = 3000 }, 15000);
                    if (!Hx.Ok(set)) { warn = $"{inst}: hero/set to ({spot.X:0.#},{spot.FloorY:0.#}) failed: {Hx.Err(set)}"; break; }
                    // water and the like: the hero floats or falls instead of standing where put
                    if (settleMs > 0) await Task.Delay(settleMs, ct);
                    var landed = (await Read(inst, inst)).h.Y;
                    // an old plugin gives no floor to compare with
                    if (Hx.Ok(pr) && landed != null && Math.Abs(landed.Value - (spot.FloorY.Value + FootToCentre)) > 1.5) {
                        Say($"{inst}: does not stay at x {spot.X:0.#} on floor y {spot.FloorY:0.#} (at y {landed:0.#}): another spot");
                        probed = probed.Where(p => p.X != spot.X).ToList();
                        warn = $"{inst}: no spot in the arena where the hero stays";
                        continue;
                    }

                    warn = null;
                    moved++;
                    chosenX.Add(spot.X);
                    entry["moved"] = true;
                    entry["to"] = new JsonObject { ["x"] = spot.X, ["floorY"] = spot.FloorY };
                    entry["reason"] = verdicts[i].Reason;
                    Say($"{inst}: MOVED from ({h.X:0.#},{h.Y:0.#}) [{verdicts[i].Reason}] to x {spot.X:0.#} on floor y {spot.FloorY:0.#}");
                    break;
                }

                // a shaft or a room over spikes: no floor the probe knows, but the other player stands somewhere in it
                if (warn != null && (bool?) entry["moved"] != true && await BesideMate(i)) {
                    warn = null;
                    moved++;
                    entry["moved"] = true;
                    entry["reason"] = verdicts[i].Reason;
                }

                if (warn != null && (bool?) entry["moved"] != true) entry["unplaced"] = true;
            }

            if (warn != null) { warnings.Add(warn); entry["warning"] = warn; Say("WARNING " + warn); }
            heroesJson.Add(entry);
        }

        // Verify after a move (camera follows, lock zone triggers fire on the next physics steps).
        if (moved > 0) {
            if (settleMs > 0) await Task.Delay(settleMs, ct);
            for (var i = 0; i < order.Count; i++) {
                if (heroesJson[i]?["moved"]?.GetValue<bool>() != true) continue;
                var (h, _) = await Read(order[i], order[i]);
                var v = Evaluate(h, expectedScene, arena, boss ?? new BossState(null, null, false, arenaRef));
                var entry = (JsonObject) heroesJson[i]!;
                entry["after"] = h.X == null ? null : new JsonObject { ["x"] = h.X, ["y"] = h.Y };
                entry["bossInViewAfter"] = h.BossInView;
                entry["verdictAfter"] = v.Reason;
                Say($"{order[i]}: after the move at ({h.X:0.#},{h.Y:0.#}): {v.Reason}{(h.BossInView == null ? "" : $", boss in view: {h.BossInView}")}");
                if (!v.Ok) { var w = $"{order[i]} was placed but is still not in place: {v.Reason}"; warnings.Add(w); Say("WARNING " + w); }
            }
        }

        // where everybody stands now: in the arena or not (without an arena nobody can be said to be)
        var inside = arena != null;
        for (var i = 0; i < order.Count; i++) {
            var e = (JsonObject) heroesJson[i]!;
            var pos = (e["after"] ?? e["before"]) as JsonObject;
            var within = arena != null && (bool?) e["unplaced"] != true && states[i].Scene == expectedScene && pos != null && arena.Rect.Contains(Hx.Num(pos["x"])!.Value, Hx.Num(pos["y"])!.Value);
            e["inside"] = within;
            inside &= within;
        }

        var ok = warnings.Count == 0;
        var summary = $"{phase}: " + string.Join("; ", order.Select((inst, i) => {
            var e = (JsonObject) heroesJson[i]!;
            var pos = (e["after"] ?? e["before"]) is JsonObject p ? $"({Hx.Num(p["x"]):0.#},{Hx.Num(p["y"]):0.#})" : "(?)";
            var view = (bool?) (e["bossInViewAfter"] ?? e["bossInView"]) is { } iv ? (iv ? "boss in view" : "boss NOT in view") : "view unknown";
            return $"{inst} {pos} {view}{((bool?) e["moved"] == true ? ", moved" : ", in place or untouched")}";
        })) + $"; boss {(boss?.X == null ? "not found" : $"({boss.X:0.#},{boss.Y:0.#})")}" + (warnings.Count > 0 ? $"; WARNING: {string.Join(" | ", warnings)}" : "");
        return new JsonObject {
            ["ok"] = ok, ["inside"] = inside, ["moved"] = moved, ["phase"] = phase, ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode) JsonValue.Create(w)!).ToArray()),
            ["heroes"] = heroesJson,
            ["boss"] = boss?.X == null ? null : new JsonObject { ["x"] = boss.X, ["y"] = boss.Y, ["active"] = boss.Active },
            ["arena"] = arena == null ? null : new JsonObject { ["rect"] = arena.Rect.ToString(), ["source"] = arena.Source, ["reference"] = arena.RefNote },
            ["lines"] = new JsonArray(lines.Select(l => (JsonNode) JsonValue.Create(l)!).ToArray()), ["summary"] = summary
        };
    }
}
