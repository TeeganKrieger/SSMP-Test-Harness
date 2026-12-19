using System;
using System.Collections.Generic;
using System.Linq;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// scene/map: compact description of the current scene around the hero, from game data (colliders, components), so
/// agents can navigate without screenshots. Facts used (from the game assembly, build 1.1.33404):
/// * HeroController ground checks (TouchGroundResult, CharacterBumpCheck, IsOnGroundLayer) use layer mask 0x2100
///   = layers 8 (TERRAIN) and 13; that mask is what "solid" means here.
/// * One-way platforms: colliders used by a PlatformEffector2D with useOneWay (checked per collider at runtime).
/// * Hazards: DamageHero components whose hazardType is not NON_HAZARD/ENEMY (SPIKES, ACID, LAVA, PIT, COAL, ZAP,
///   EXPLOSION, SINK, STEAM, RESPAWN_PIT, COAL_SPIKES).
/// * Transitions: TransitionPoint.TransitionPoints (name encodes the side: left/right/top/bot/door; targetScene,
///   entryPoint, isADoor). Non-door gates fire when the hero (layer 9) enters the trigger.
/// * Scene size: GameManager.sceneWidth/sceneHeight (tilemap size, origin 0,0).
/// * Interactables: RestBench/BellBench (bench), NPCControlBase (npc), other InteractableBase, Lever/BridgeLever,
///   Breakable.
/// </summary>
internal sealed class SceneMapCommands {
    public const int GroundMask = 0x2100; // layers 8 + 13, HeroController.IsOnGroundLayer

    private static readonly string[] AllParts = ["terrain", "hazards", "transitions", "interactables", "enemies", "players"];

    private readonly HarnessPlugin _plugin;

    public SceneMapCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("scene/map",
            "Scene map around the hero from game data. Args: format=json|grid, radius=30 (json), around=hero|[x,y], " +
            "include=[terrain,hazards,transitions,interactables,enemies,players], simplify=0.25; grid: cell=1, " +
            "width=40, height=20 (max 160x80), rle=false (runs as X{n}). Grid legend: # solid, = one-way, ^ hazard, D gate/door, B bench, " +
            "I interactable, E enemy, P player, H hero.",
            Map);
    }

    // Shared helpers (also used by hero/goto) ---------------------------------------------------------------------

    public static HeroController RequireHero() =>
        HeroController.UnsafeInstance ?? throw new HarnessException("not_in_game", "No hero (not in gameplay)");

    public static string ActiveSceneName() => GameCommands.CurrentScene() ?? "";

    /// <summary>Transition points of the current scene (active objects).</summary>
    public static List<TransitionPoint> Gates() {
        var list = TransitionPoint.TransitionPoints;
        if (list == null) return [];
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        return list.Where(t => t != null && t.isActiveAndEnabled &&
                               (t.gameObject.scene == scene || t.gameObject.scene.name == ActiveSceneName()))
            .ToList();
    }

    public static Bounds BoundsOf(Component c) {
        var col = c.GetComponent<Collider2D>() ?? c.GetComponentInChildren<Collider2D>();
        if (col != null) return col.bounds;
        return new Bounds(c.transform.position, Vector3.one);
    }

    private static JObject Box(Bounds b) => new() {
        ["x"] = Geometry.R(b.min.x), ["y"] = Geometry.R(b.min.y), ["w"] = Geometry.R(b.size.x), ["h"] = Geometry.R(b.size.y)
    };

    private static JArray Pt(float x, float y) => new(Geometry.R(x), Geometry.R(y));

    public static bool IsOneWay(Collider2D col) {
        if (!col.usedByEffector) return false;
        var eff = col.GetComponent<PlatformEffector2D>();
        return eff != null && eff.enabled && eff.useOneWay;
    }

    public static ContactFilter2D SolidFilter() {
        var filter = new ContactFilter2D { useTriggers = false };
        filter.SetLayerMask(GroundMask);
        return filter;
    }

    // Map ----------------------------------------------------------------------------------------------------------

    private JToken Map(CommandRequest req) {
        var hero = RequireHero();
        var heroPos = (Vector2) hero.transform.position;
        var center = heroPos;
        if (req.Args["around"] is JArray around && around.Count >= 2) {
            center = new Vector2(around[0].Value<float>(), around[1].Value<float>());
        }

        var include = req.Args["include"] is JArray inc
            ? new HashSet<string>(inc.Select(t => t.ToString().ToLowerInvariant()))
            : new HashSet<string>(AllParts);
        var format = (req.Str("format") ?? "json").ToLowerInvariant();
        return format switch {
            "grid" => Grid(req, hero, center, include),
            "json" => Json(req, hero, center, include),
            _ => throw new HarnessException("bad_args", "format must be json or grid")
        };
    }

    private JObject Common(HeroController hero) {
        var gm = GameManager.UnsafeInstance;
        var col = hero.GetComponent<Collider2D>();
        var cs = hero.cState;
        var rb = hero.GetComponent<Rigidbody2D>();
        var heroObj = new JObject {
            ["pos"] = Pt(hero.transform.position.x, hero.transform.position.y),
            ["vel"] = rb != null ? Pt(rb.linearVelocity.x, rb.linearVelocity.y) : null,
            ["box"] = col != null ? Box(col.bounds) : null,
            ["facing"] = cs != null && cs.facingRight ? "right" : "left"
        };
        if (cs != null) {
            var flags = new List<string>();
            if (cs.onGround) flags.Add("onGround");
            if (cs.jumping) flags.Add("jumping");
            if (cs.doubleJumping) flags.Add("doubleJumping");
            if (cs.falling) flags.Add("falling");
            if (cs.dashing) flags.Add("dashing");
            if (cs.touchingWall) flags.Add("touchingWall");
            if (cs.wallSliding) flags.Add("wallSliding");
            if (cs.wallClinging) flags.Add("wallClinging");
            if (cs.swimming) flags.Add("swimming");
            if (cs.transitioning) flags.Add("transitioning");
            if (cs.dead) flags.Add("dead");
            if (cs.nearBench) flags.Add("nearBench");
            if (PlayerData.instance != null && PlayerData.instance.atBench) flags.Add("atBench");
            if (!hero.acceptingInput) flags.Add("noInput");
            heroObj["state"] = new JArray(flags);
        }

        return new JObject {
            ["scene"] = ActiveSceneName(),
            ["bounds"] = gm != null ? new JObject { ["x"] = 0, ["y"] = 0, ["w"] = gm.sceneWidth, ["h"] = gm.sceneHeight } : null,
            ["hero"] = heroObj,
            ["solidLayers"] = new JArray(LayerMask.LayerToName(8), LayerMask.LayerToName(13))
        };
    }

    private JObject Json(CommandRequest req, HeroController hero, Vector2 center, HashSet<string> include) {
        var radius = Mathf.Clamp(req.Float("radius") ?? 30f, 2f, 400f);
        var tolerance = Mathf.Clamp(req.Float("simplify") ?? 0.25f, 0f, 5f);
        var region = new Bounds(center, new Vector3(radius * 2, radius * 2, 1000));
        var result = Common(hero);
        result["region"] = Box(region);

        if (include.Contains("terrain")) result["terrain"] = Terrain(region, tolerance);
        if (include.Contains("hazards")) result["hazards"] = new JArray(Hazards(region).Select(h => {
            var o = Box(h.bounds);
            o["type"] = h.type;
            o["name"] = h.name;
            return (JToken) o;
        }));
        if (include.Contains("transitions")) result["transitions"] = Transitions(null);
        if (include.Contains("interactables")) result["interactables"] = new JArray(Interactables(region).Select(i => {
            var o = Box(i.bounds);
            o["type"] = i.type;
            o["name"] = i.name;
            return (JToken) o;
        }));
        if (include.Contains("enemies")) result["enemies"] = Enemies(region);
        if (include.Contains("players")) result["players"] = Players();
        return result;
    }

    private static JArray Terrain(Bounds region, float tolerance) {
        var shapes = new JArray();
        var cols = Physics2D.OverlapBoxAll(region.center, region.size, 0f, GroundMask);
        var points = 0;
        foreach (var col in cols.Where(c => c != null && !c.isTrigger && c.enabled).Distinct().Take(400)) {
            var oneWay = IsOneWay(col);
            foreach (var shape in Shapes(col, tolerance)) {
                if (oneWay) shape["oneWay"] = true;
                shapes.Add(shape);
                points += (shape["pts"] as JArray)?.Count ?? 4;
            }

            if (points > 4000) {
                shapes.Add(new JObject { ["truncated"] = true });
                break;
            }
        }

        return shapes;
    }

    /// <summary>A collider as boxes ({x,y,w,h}) or simplified polygons/lines ({poly|line: [[x,y],...]}).</summary>
    private static IEnumerable<JObject> Shapes(Collider2D col, float tolerance) {
        var t = col.transform;
        switch (col) {
            case BoxCollider2D box when Mathf.Abs(t.eulerAngles.z % 90f) < 0.5f:
                yield return Box(col.bounds);
                yield break;
            case PolygonCollider2D poly:
                for (var p = 0; p < poly.pathCount; p++) {
                    var ring = poly.GetPath(p).Select(v => World(t, v + poly.offset)).ToList();
                    yield return RingShape(ring, tolerance);
                }

                yield break;
            case CompositeCollider2D comp:
                for (var p = 0; p < comp.pathCount; p++) {
                    var buf = new Vector2[comp.GetPathPointCount(p)];
                    comp.GetPath(p, buf);
                    var ring = buf.Select(v => World(t, v)).ToList();
                    yield return RingShape(ring, tolerance);
                }

                yield break;
            case EdgeCollider2D edge: {
                var line = edge.points.Select(v => World(t, v + edge.offset)).ToList();
                var simple = Geometry.Simplify(line, tolerance);
                yield return new JObject { ["line"] = new JArray(simple.Select(q => (JToken) Pt(q.X, q.Y))) };
                yield break;
            }
            default:
                yield return Box(col.bounds);
                yield break;
        }
    }

    private static (float X, float Y) World(Transform t, Vector2 local) {
        var w = t.TransformPoint(local);
        return (w.x, w.y);
    }

    private static JObject RingShape(List<(float X, float Y)> ring, float tolerance) {
        // Simplify as a closed ring: split at the point farthest from the first to keep both halves' corners.
        if (ring.Count > 4) {
            var far = 0;
            var best = -1f;
            for (var i = 1; i < ring.Count; i++) {
                var d = (ring[i].X - ring[0].X) * (ring[i].X - ring[0].X) + (ring[i].Y - ring[0].Y) * (ring[i].Y - ring[0].Y);
                if (d > best) {
                    best = d;
                    far = i;
                }
            }

            var a = Geometry.Simplify(ring.Take(far + 1).ToList(), tolerance);
            var b = Geometry.Simplify(ring.Skip(far).Concat([ring[0]]).ToList(), tolerance);
            ring = a.Concat(b.Skip(1).Take(Math.Max(0, b.Count - 2))).ToList();
        }

        if (Geometry.IsAxisAlignedBox(ring, 0.02f, out var box)) {
            return new JObject {
                ["x"] = Geometry.R(box.X), ["y"] = Geometry.R(box.Y), ["w"] = Geometry.R(box.W), ["h"] = Geometry.R(box.H)
            };
        }

        return new JObject { ["poly"] = new JArray(ring.Select(q => (JToken) Pt(q.X, q.Y))) };
    }

    internal static List<(Bounds bounds, string type, string name)> Hazards(Bounds region) {
        var list = new List<(Bounds, string, string)>();
        foreach (var dh in UnityEngine.Object.FindObjectsByType<DamageHero>(FindObjectsSortMode.None)) {
            if (dh == null || !dh.isActiveAndEnabled) continue;
            if (dh.hazardType is HazardType.NON_HAZARD or HazardType.ENEMY) continue;
            var col = dh.GetComponent<Collider2D>();
            if (col != null && !col.enabled) continue;
            var b = col != null ? col.bounds : new Bounds(dh.transform.position, Vector3.one);
            if (!region.Intersects(b)) continue;
            list.Add((b, dh.hazardType.ToString(), dh.gameObject.name));
            if (list.Count >= 200) break;
        }

        return list;
    }

    internal static JArray Transitions(Bounds? region) {
        var arr = new JArray();
        foreach (var g in Gates()) {
            var b = BoundsOf(g);
            if (region.HasValue && !region.Value.Intersects(b)) continue;
            var o = Box(b);
            o["name"] = g.name;
            o["side"] = g.GetGatePosition().ToString();
            o["targetScene"] = g.targetScene;
            o["targetGate"] = g.entryPoint;
            if (g.isADoor) o["door"] = true;
            if (g.isInactive) o["inactive"] = true;
            arr.Add(o);
        }

        return arr;
    }

    internal static List<(Bounds bounds, string type, string name)> Interactables(Bounds region) {
        var list = new List<(Bounds, string, string)>();
        var seen = new HashSet<GameObject>();

        void Add(Component c, string type) {
            if (c == null || !c.gameObject.activeInHierarchy || !seen.Add(c.gameObject)) return;
            var b = BoundsOf(c);
            if (!region.Intersects(b) || list.Count >= 150) return;
            list.Add((b, type, c.gameObject.name));
        }

        foreach (var c in UnityEngine.Object.FindObjectsByType<RestBench>(FindObjectsSortMode.None)) Add(c, "bench");
        foreach (var c in UnityEngine.Object.FindObjectsByType<BellBench>(FindObjectsSortMode.None)) Add(c, "bench");
        foreach (var c in UnityEngine.Object.FindObjectsByType<NPCControlBase>(FindObjectsSortMode.None)) Add(c, "npc");
        foreach (var c in UnityEngine.Object.FindObjectsByType<InteractableBase>(FindObjectsSortMode.None)) {
            Add(c, c.GetType().Name);
        }

        foreach (var c in UnityEngine.Object.FindObjectsByType<Lever>(FindObjectsSortMode.None)) Add(c, "lever");
        foreach (var c in UnityEngine.Object.FindObjectsByType<BridgeLever>(FindObjectsSortMode.None)) Add(c, "lever");
        foreach (var c in UnityEngine.Object.FindObjectsByType<Breakable>(FindObjectsSortMode.None)) Add(c, "breakable");
        return list;
    }

    private static IEnumerable<(Bounds bounds, HealthManager hm)> EnemyBounds(Bounds region) {
        foreach (var hm in UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None)) {
            if (hm == null || hm.isDead || !hm.gameObject.activeInHierarchy) continue;
            var b = BoundsOf(hm);
            if (region.Intersects(b)) yield return (b, hm);
        }
    }

    private JArray Enemies(Bounds region) {
        var ssmp = _plugin.Ssmp.EntityMap();
        var arr = new JArray();
        foreach (var (b, hm) in EnemyBounds(region).Take(100)) {
            var o = Box(b);
            o["name"] = hm.gameObject.name;
            o["hp"] = hm.hp;
            o["instanceId"] = hm.gameObject.GetInstanceID();
            for (var t = hm.transform; t != null; t = t.parent) {
                if (ssmp.TryGetValue(t.gameObject, out var info)) {
                    o["ssmpId"] = info.id;
                    break;
                }
            }

            arr.Add(o);
        }

        return arr;
    }

    private JArray Players() {
        try {
            if (!_plugin.Ssmp.Present || !_plugin.Ssmp.IsConnected()) return [];
            var arr = new JArray();
            foreach (var p in _plugin.Ssmp.Players().OfType<JObject>()) {
                if (p["isInLocalScene"]?.Value<bool>() != true) continue;
                arr.Add(new JObject { ["username"] = p["username"], ["pos"] = p["position"] });
            }

            return arr;
        } catch (HarnessException) {
            return [];
        }
    }

    // Grid ---------------------------------------------------------------------------------------------------------

    private JObject Grid(CommandRequest req, HeroController hero, Vector2 center, HashSet<string> include) {
        var cell = Mathf.Clamp(req.Float("cell") ?? 1f, 0.25f, 8f);
        var width = Mathf.Clamp(req.Int("width") ?? 40, 8, 160);
        var height = Mathf.Clamp(req.Int("height") ?? 20, 4, 80);
        var left = center.x - width * cell / 2f;
        var top = center.y + height * cell / 2f;
        var grid = new AsciiGrid(width, height, left, top, cell);
        var region = new Bounds(center, new Vector3(width * cell, height * cell, 1000));

        if (include.Contains("terrain")) {
            var filter = SolidFilter();
            var hits = new Collider2D[8];
            var size = new Vector2(cell * 0.9f, cell * 0.9f);
            for (var r = 0; r < height; r++)
            for (var c = 0; c < width; c++) {
                var (x, y) = grid.CellCenter(c, r);
                var n = Physics2D.OverlapBox(new Vector2(x, y), size, 0f, filter, hits);
                if (n == 0) continue;
                var solid = false;
                for (var i = 0; i < n; i++) {
                    if (!IsOneWay(hits[i])) solid = true;
                }

                grid.Set(c, r, solid ? '#' : '=');
            }
        }

        if (include.Contains("transitions")) {
            foreach (var g in Gates()) {
                var b = BoundsOf(g);
                grid.FillRect(b.min.x, b.min.y, b.max.x, b.max.y, 'D');
            }
        }

        if (include.Contains("interactables")) {
            foreach (var (b, type, _) in Interactables(region)) {
                grid.FillRect(b.min.x, b.min.y, b.max.x, b.max.y, type == "bench" ? 'B' : 'I');
            }
        }

        if (include.Contains("hazards")) {
            foreach (var (b, _, _) in Hazards(region)) grid.FillRect(b.min.x, b.min.y, b.max.x, b.max.y, '^');
        }

        if (include.Contains("enemies")) {
            foreach (var (b, _) in EnemyBounds(region)) grid.FillRect(b.min.x, b.min.y, b.max.x, b.max.y, 'E');
        }

        if (include.Contains("players")) {
            foreach (var p in Players().OfType<JObject>()) {
                var pos = p["pos"];
                if (pos?["x"] != null) grid.MarkPoint(pos["x"]!.Value<float>(), pos["y"]!.Value<float>(), 'P');
            }
        }

        var heroCol = hero.GetComponent<Collider2D>();
        if (heroCol != null) {
            var hb = heroCol.bounds;
            grid.FillRect(hb.min.x, hb.min.y, hb.max.x, hb.max.y, 'H');
        } else {
            grid.MarkPoint(hero.transform.position.x, hero.transform.position.y, 'H');
        }

        var rows = grid.Rows();
        var rle = req.Bool("rle") ?? false;
        if (rle) rows = rows.Select(r => AsciiGrid.Rle(r)).ToList();
        var result = Common(hero);
        result["format"] = "grid";
        result["cell"] = cell;
        result["origin"] = new JObject {
            ["left"] = Geometry.R(left), ["top"] = Geometry.R(top),
            ["note"] = "row 0 is the top; cell (col,row) covers x in [left+col*cell, +cell], y in [top-(row+1)*cell, top-row*cell]"
        };
        result["width"] = width;
        result["height"] = height;
        result["legend"] = string.Join(" ", AsciiGrid.Legend.Select(l => $"{l.Symbol}={l.Meaning}")) +
                           (rle ? " ; X{n} = symbol X repeated n times" : "");
        if (rle) result["rle"] = true;
        result["transitions"] = Transitions(null);
        result["rows"] = new JArray(rows);
        result["gridText"] = string.Join("\n", rows);
        return result;
    }
}
