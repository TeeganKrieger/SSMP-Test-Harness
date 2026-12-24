using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;
using static HarnessCli.Flows.Arena;

namespace HarnessCli;

/// <summary>Selftest of the arena placement decisions (Flows/Arena.cs): in view / out of view, two sides, no floor, hazard, flying boss, boss missing, client a scene behind, plus the step against a fake game.</summary>
internal static class ArenaSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    private static readonly Rect Lock = new(40, 70, 5, 25);
    private static readonly LockArea Area = new("Camera Lock Boss", Lock, 1);
    private static readonly Rect View = new(30, 60, 2, 20);

    private static HeroState Hero(string name, double x, double y = 8, string scene = "Organ_01", bool? inView = true, string[]? heroAreas = null, string[]? bossAreas = null, bool? controllable = true, bool withArea = true) =>
        new(name, scene, x, y, controllable, View, heroAreas ?? [], bossAreas ?? ["Camera Lock Boss"], inView, withArea ? [Area] : [], 200, 100);

    private static readonly BossState Boss = new(55, 8, true, false);

    internal static int Run() {
        _failures = 0;
        Console.WriteLine("-- arena placement");
        var data = new Data(null, null, null, null);

        // arena from the live scene: the camera lock area that contains the boss; the boss is the reference
        var a = ArenaRectOf(data, Boss, [Hero("a", 10, inView: false), Hero("b", 55)])!;
        Check(a.Rect == Lock && a.BossIsRef && a.RefX == 55 && a.Source.Contains("lock area"), "arena = camera lock area containing the boss; boss is the reference");
        // data wins over the live scene
        var d = ArenaRectOf(new Data(48, 75.5, 60, 9), Boss, [Hero("a", 10)])!;
        Check(d.Rect.MinX == 48 && d.Rect.MaxX == 75.5 && d.Source.Contains("data"), "explicit arenaMinX/arenaMaxX win");
        // fallback: no lock area, no data: around the boss, one camera view wide
        var f = ArenaRectOf(data, Boss, [Hero("a", 10, withArea: false)])!;
        Check(f.Source.StartsWith("around the boss") && f.BossIsRef && f.Rect.MinX == 40 && f.Rect.MaxX == 70, "no lock area, no data: rectangle around the boss as wide as the view");

        // in view / out of view
        Check(Evaluate(Hero("a", 50, heroAreas: ["Camera Lock Boss"]), "Organ_01", a, Boss).Ok, "hero inside the arena, boss in view, same lock zone: in place");
        var v1 = Evaluate(Hero("a", 10), "Organ_01", a, Boss);
        Check(!v1.Ok && v1.Reason.Contains("outside the arena"), "hero outside the arena: out");
        var v2 = Evaluate(Hero("a", 50, inView: false), "Organ_01", a, Boss);
        Check(!v2.Ok && v2.Reason.Contains("camera view"), "hero inside, boss NOT in its camera view: out");
        var v3 = Evaluate(Hero("a", 50, heroAreas: ["Other Zone"]), "Organ_01", a, Boss);
        Check(!v3.Ok && v3.Reason.Contains("lock zone"), "hero in another camera lock zone than the boss: out");
        Check(Evaluate(Hero("a", 50, inView: null, withArea: false, bossAreas: []), "Organ_01", a, Boss).Ok, "view and lock zones unknown (old plugin): positions decide");

        // two sides
        var left = Candidates(a, -1, []);
        var right = Candidates(a, 1, []);
        Check(left[0].X < 55 && right[0].X > 55 && Math.Abs(left[0].X - 55) >= BossClear && left.All(s => s.X >= 41.5 && s.X <= 68.5), "first candidates: one left, one right of the boss, inside the arena edges, clear of the boss body");
        var first = Choose(left.Select(s => new Probed(s.X, s.Y, 7, null, null, [])).ToList(), a, null).spot!;
        var second = Choose(right.Select(s => new Probed(s.X, s.Y, 7, null, null, [])).ToList(), a, [first.X]).spot!;
        Check(first.X < 55 && second.X > 55 && Math.Abs(first.X - second.X) >= MinGap, "two heroes end on different sides of the boss");
        // narrow arena (one side only): still a few units apart
        var narrow = ArenaRectOf(new Data(46, 66, null, null), new BossState(56, 8, true, false), [Hero("a", 10, withArea: false)])!;
        var n1 = Choose(Candidates(narrow, -1, []).Select(s => new Probed(s.X, s.Y, 7, null, null, [])).ToList(), narrow, null).spot!;
        var n2 = Choose(Candidates(narrow, 1, [n1.X]).Select(s => new Probed(s.X, s.Y, 7, null, null, [])).ToList(), narrow, [n1.X]).spot;
        Check(n2 != null && Math.Abs(n1.X - n2.X) >= MinGap && narrow.Rect.ContainsX(n1.X) && narrow.Rect.ContainsX(n2.X), "narrow arena: both inside, at least 3 units apart");

        // no floor / terrain / hazard
        var (none, why) = Choose([new Probed(48, 8, null, "no standable floor", null, []), new Probed(62, 8, 7, "the hero would be inside terrain ('Wall')", null, []), new Probed(50, 8, 7, null, "SPIKES 'Spikes'", []), new Probed(52, 8, 7, null, null, [])], a, [52]);
        Check(none == null && why.Contains("no floor") && why.Contains("terrain") && why.Contains("hazard") && why.Contains("on the other hero"), "no floor / terrain / hazard / other hero: no spot, reasons listed");
        var (hz, _) = Choose([new Probed(50, 8, 7, null, "SPIKES 'Spikes'", []), new Probed(46, 8, 7, null, null, [])], a, null);
        Check(hz?.X == 46, "a hazard spot is skipped for the next candidate");
        var (outFloor, _) = Choose([new Probed(46, 8, 90, null, null, [])], a, null);
        Check(outFloor == null, "a floor outside the arena (another storey) is not used");

        // flying / hidden boss: the arena is the reference
        var fly = ArenaRectOf(data, new BossState(55, 60, true, false), [Hero("a", 10)]);
        Check(fly != null && !fly.BossIsRef && fly.RefX == 55 && fly.Source.Contains("data") == false, "boss far above/outside the arena: not chased, reference is the arena centre");
        var flyCands = Candidates(ArenaRectOf(data, new BossState(55, 60, true, false), [Hero("a", 10, bossAreas: [])])!, -1, []);
        Check(flyCands.Count > 0 && flyCands[0].Y < 20, "flying boss: spots are searched near the arena floor, not near the boss height");
        var viaData = ArenaRectOf(new Data(null, null, null, null), new BossState(55, 8, true, true), [Hero("a", 10)])!;
        Check(!viaData.BossIsRef && viaData.RefNote.Contains("arenaRef"), "arenaRef=arena in the data: arena centre even if the boss is inside");
        Check(Evaluate(Hero("a", 50, inView: false), "Organ_01", viaData, new BossState(55, 8, true, true)).Ok, "arena as the reference: boss out of view is not a reason to move");

        // boss missing
        var none1 = ArenaRectOf(data, new BossState(null, null, false, false), [Hero("a", 50), Hero("b", 52)]);
        Check(none1 != null && none1.Rect == Lock && !none1.BossIsRef, "boss missing: the lock area both heroes stand in");
        var none2 = ArenaRectOf(data, new BossState(null, null, false, false), [Hero("a", 10, withArea: false)]);
        Check(none2 == null && Evaluate(Hero("a", 10, withArea: false), "Organ_01", none2, new BossState(null, null, false, false)).Ok, "boss missing and nothing else known: no arena, nothing moved");
        Check(ArenaRectOf(new Data(null, null, 60, 9), new BossState(null, null, false, false), [Hero("a", 10, withArea: false)])?.RefX == 60, "boss missing, data arenaX given: that is the reference");

        // client a scene behind
        var behind = Evaluate(Hero("b", 50, scene: "Bone_01"), "Organ_01", a, Boss);
        Check(!behind.Ok && behind.Reason.Contains("Bone_01"), "client still in the previous scene: reported, not 'in place'");

        // the step against a fake game
        RunStep().GetAwaiter().GetResult();
        return _failures;
    }

    /// <summary>Fake game: two heroes (pc-a host far left, pc-a-2 on the boss) in Organ_01, boss at (55,8), lock area 40..70, floor everywhere at y 7 except x 48..50 (spikes).</summary>
    private sealed class Fake : IHarnessBackend {
        public readonly Dictionary<string, (double x, double y)> Pos = new() { ["pc-a"] = (10, 8), ["pc-a-2"] = (55.5, 8) };
        public readonly Dictionary<string, string> Scene = new() { ["pc-a"] = "Organ_01", ["pc-a-2"] = "Organ_01" };
        public readonly Dictionary<string, bool> Controllable = new() { ["pc-a"] = true, ["pc-a-2"] = true };
        public bool NoProbe, NoFloor, HighCeiling;
        private readonly HashSet<string> _asked = new();
        public readonly List<string> Sets = [];
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private static JsonObject R(JsonObject r) => new() { ["ok"] = true, ["result"] = r };
        public Task<JsonObject> Call(string i, string command, JsonObject? args, int timeoutMs) {
            switch (command) {
                case "ssmp/status": return Task.FromResult(R(new JsonObject { ["isSceneHost"] = i == "pc-a" }));
                case "status": return Task.FromResult(R(new JsonObject { ["game"] = new JsonObject { ["scene"] = Scene[i] }, ["hero"] = new JsonObject { ["position"] = new JsonObject { ["x"] = Pos[i].x, ["y"] = Pos[i].y } } }));
                case "entities": return Task.FromResult(R(new JsonObject { ["entities"] = new JsonArray(new JsonObject { ["name"] = "Phantom", ["active"] = true, ["isDead"] = false, ["position"] = new JsonObject { ["x"] = 55.0, ["y"] = 8.0 } }) }));
                case "hero/set": {
                    var x = args!["x"]!.GetValue<double>();
                    Pos[i] = (x, 8);
                    Sets.Add($"{i}@{x:0.#}");
                    return Task.FromResult(R(new JsonObject { ["applied"] = new JsonObject() }));
                }
                case "arena/probe": {
                    if (NoProbe) return Task.FromResult(Hx.Fail("unknown_command", "arena/probe"));
                    var res = new JsonObject {
                        ["scene"] = Scene[i], ["hero"] = new JsonObject { ["controllable"] = Controllable[i] },
                        ["camera"] = new JsonObject { ["view"] = new JsonObject { ["minX"] = Pos[i].x - 15, ["maxX"] = Pos[i].x + 15, ["minY"] = 0, ["maxY"] = 18 } },
                        ["lockAreas"] = new JsonArray(new JsonObject { ["name"] = "Camera Lock Boss", ["priority"] = 1, ["bounds"] = new JsonObject { ["minX"] = 40, ["maxX"] = 70, ["minY"] = 5, ["maxY"] = 25 } })
                    };
                    var pts = new JsonArray();
                    foreach (var p in args?["points"] as JsonArray ?? []) {
                        var px = p!["x"]!.GetValue<double>();
                        var inLock = px >= 40 && px <= 70;
                        pts.Add(new JsonObject { ["name"] = (string?) p["name"], ["inView"] = Math.Abs(px - Pos[i].x) <= 14 || (string?) p["name"] == "hero", ["lockAreas"] = inLock ? new JsonArray("Camera Lock Boss") : new JsonArray() });
                    }

                    res["points"] = pts;
                    var cands = new JsonArray();
                    foreach (var c in args?["candidates"] as JsonArray ?? []) {
                        var cx = c!["x"]!.GetValue<double>();
                        var high = HighCeiling && !_asked.Contains(i);
                        cands.Add(new JsonObject { ["x"] = cx, ["y"] = 8, ["floorY"] = NoFloor ? null : high ? 40.0 : 7.0, ["problem"] = NoFloor ? "no standable floor" : null, ["hazard"] = cx >= 48 && cx <= 50 ? "SPIKES 'Spikes'" : null });
                    }

                    _asked.Add(i);
                    res["candidates"] = cands;
                    return Task.FromResult(R(res));
                }
                default: return Task.FromResult(R(new JsonObject()));
            }
        }
    }

    private static async Task RunStep() {
        var d = new Data(null, null, null, null);
        var g = new Fake();
        var r = await Arena.Run(g, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        var xs = g.Pos.ToDictionary(k => k.Key, k => k.Value.x);
        Check((int) r["moved"]! >= 1 && xs["pc-a"] >= 41.5 && xs["pc-a"] <= 68.5 && Math.Abs(xs["pc-a"] - 55) >= 2.5, $"step: the far hero is moved into the arena beside the boss (x {xs["pc-a"]:0.#})");
        Check(g.Sets.Count == 1 && g.Sets[0].StartsWith("pc-a@"), "step: the hero that was already in place is not touched (" + string.Join(",", g.Sets) + ")");
        Check(!g.Sets[0].Contains("@48") && !g.Sets[0].Contains("@50") && Math.Abs(xs["pc-a"] - xs["pc-a-2"]) >= MinGap, "step: spike spot skipped, heroes apart (" + xs["pc-a"].ToString("0.#") + " vs " + xs["pc-a-2"].ToString("0.#") + ")");
        Check((string?) r["summary"] is { } sm && sm.Contains("pc-a (") && sm.Contains("boss in view") && sm.Contains("boss (55,8)"), "step: summary names both heroes, the view state and the boss: " + r["summary"]);
        Check(r["ok"]!.GetValue<bool>(), "step: no warning when everything could be placed");

        var g7 = new Fake { HighCeiling = true };
        var r7 = await Arena.Run(g7, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        Check((int) r7["moved"]! >= 1 && r7["ok"]!.GetValue<bool>(), "step: floor nearest to the boss above the arena: looked for again from where heroes stand");

        var g2 = new Fake { NoFloor = true };
        // nobody stands in the arena yet: there is no other player to be set down beside
        g2.Pos["pc-a-2"] = (5, g2.Pos["pc-a-2"].y);
        var r2 = await Arena.Run(g2, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        Check(!r2["ok"]!.GetValue<bool>() && g2.Sets.Count == 0 && ((string?) r2["warnings"]![0]!).Contains("NO floor spot"), "step: no floor: warning, nobody moved");

        // a shaft: no floor the probe knows; the second player is set down where the first stands
        var shaft = new Fake { NoFloor = true };
        shaft.Pos["pc-a-2"] = (55, shaft.Pos["pc-a-2"].y);
        var r8 = await Arena.Run(shaft, ["pc-a-2", "pc-a"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        Check(r8["ok"]!.GetValue<bool>() && shaft.Sets.Count == 1 && shaft.Pos["pc-a"].x == 55 && r8["lines"]!.AsArray().Any(l => l!.ToString().Contains("stands")),
            "step: no floor of its own: set down where the other player stands: " + r8["summary"]);

        var g3 = new Fake();
        g3.Scene["pc-a-2"] = "Bone_01";
        var r3 = await Arena.Run(g3, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        Check(!g3.Sets.Any(x => x.StartsWith("pc-a-2")) && ((string?) r3["warnings"]!.AsArray().FirstOrDefault()?.ToString() ?? "").Contains("Bone_01"), "step: a client a scene behind is a warning and is not moved");

        var g4 = new Fake();
        g4.Controllable["pc-a"] = false;
        var r4 = await Arena.Run(g4, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        Check(g4.Sets.Count == 0 && ((string?) r4["warnings"]![0]!).Contains("not controllable"), "step: a hero in an intro (not controllable) is not moved, warning");

        var g5 = new Fake { NoProbe = true };
        var r5 = await Arena.Run(g5, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, true, 0, 0, CancellationToken.None);
        Check(r5["arena"] != null && g5.Sets.Count <= 1, "step: plugin without arena/probe still works (positions only, around the boss)");

        var g6 = new Fake();
        var r6 = await Arena.Run(g6, ["pc-a", "pc-a-2"], "Phantom", "test", d, false, false, 0, 0, CancellationToken.None);
        Check(g6.Sets.Count == 0, "step: place=false only reports");
    }
}
