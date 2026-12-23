using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using GM = GameManager;

namespace SSMPTestHarness.Game;

/// <summary>
/// arena/probe: read-only facts for the harness's arena placement step (HarnessCli/Flows/Arena.cs): where this player's camera looks, which camera lock area
/// the hero is in, which lock areas the scene has, and for candidate spots whether a hero could stand there (floor, free of terrain, no hazard).
/// Nothing is moved. The CLI decides; this only reports.
/// </summary>
internal sealed class ArenaCommands {
    private readonly HarnessPlugin _plugin;

    public ArenaCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("arena/probe",
            "Read-only arena facts for boss placement. Args: points=[{name,x,y}] (e.g. the boss: reported with inView + the lock areas that contain it), " +
            "candidates=[{x,y}] (per spot: floorY = standable floor nearest to y, problem = why a hero cannot stand there, hazard = hazard components at the feet, " +
            "lockAreas containing it). Returns scene, sceneBounds, hero position + controllable, camera {position, view {minX,maxX,minY,maxY,halfW,halfH}} (the world rectangle the camera " +
            "shows at z=0), lockArea (the camera's current CameraLockArea: name, bounds of its trigger, camera limits, priority) and lockAreas (all active ones, up to 40).",
            Probe);
    }

    private static JObject Rect(float minX, float minY, float maxX, float maxY) => new() {
        ["minX"] = Geometry.R(minX), ["maxX"] = Geometry.R(maxX), ["minY"] = Geometry.R(minY), ["maxY"] = Geometry.R(maxY)
    };

    private static JObject BoundsObj(Bounds b) => Rect(b.min.x, b.min.y, b.max.x, b.max.y);

    private static JObject AreaObj(CameraLockArea a) {
        var col = a.GetComponent<Collider2D>() ?? a.GetComponentInChildren<Collider2D>();
        var o = new JObject {
            ["name"] = a.name,
            ["cameraXMin"] = a.cameraXMin, ["cameraXMax"] = a.cameraXMax, ["cameraYMin"] = a.cameraYMin, ["cameraYMax"] = a.cameraYMax,
            ["priority"] = a.priority
        };
        if (col != null) o["bounds"] = BoundsObj(col.bounds);
        return o;
    }

    /// <summary>World rectangle the camera shows at z=0 (works for orthographic and perspective cameras).</summary>
    private static JObject? View(Camera? cam) {
        if (cam == null) return null;
        var plane = new Plane(Vector3.back, Vector3.zero);
        Vector3? P(float vx, float vy) {
            var ray = cam.ViewportPointToRay(new Vector3(vx, vy, 0f));
            return plane.Raycast(ray, out var t) ? ray.GetPoint(t) : null;
        }

        var a = P(0, 0);
        var b = P(1, 1);
        if (a == null || b == null) return null;
        var r = Rect(a.Value.x, a.Value.y, b.Value.x, b.Value.y);
        r["halfW"] = Geometry.R((b.Value.x - a.Value.x) / 2f);
        r["halfH"] = Geometry.R((b.Value.y - a.Value.y) / 2f);
        return r;
    }

    private static JArray AreasAt(IEnumerable<CameraLockArea> areas, float x, float y) {
        var arr = new JArray();
        foreach (var a in areas) {
            var col = a.GetComponent<Collider2D>() ?? a.GetComponentInChildren<Collider2D>();
            if (col != null && col.bounds.Contains(new Vector3(x, y, col.bounds.center.z))) arr.Add(a.name);
        }

        return arr;
    }

    private JToken Probe(CommandRequest req) {
        var gm = GM.UnsafeInstance;
        var hc = HeroController.UnsafeInstance;
        var result = new JObject { ["scene"] = GameCommands.CurrentScene() };
        if (gm != null && gm.sceneWidth > 0) result["sceneBounds"] = new JObject { ["w"] = gm.sceneWidth, ["h"] = gm.sceneHeight };
        if (hc != null) {
            result["hero"] = new JObject {
                ["position"] = GameCommands.Vec(hc.transform.position),
                ["controllable"] = hc.acceptingInput && !hc.controlReqlinquished && hc.cState?.transitioning != true && hc.cState?.dead != true
            };
        }

        var cc = gm?.cameraCtrl;
        if (cc != null) {
            var cam = new JObject { ["position"] = cc.transform.position is var cp ? GameCommands.Vec(cp) : null, ["atSceneBounds"] = cc.atSceneBounds };
            if (View(cc.cam) is { } view) cam["view"] = view;
            result["camera"] = cam;
            if (cc.CurrentLockArea != null) result["lockArea"] = AreaObj(cc.CurrentLockArea);
        }

        var areas = UnityEngine.Object.FindObjectsByType<CameraLockArea>(FindObjectsSortMode.None).Where(a => a != null && a.isActiveAndEnabled).ToList();
        result["lockAreas"] = new JArray(areas.Take(40).Select(AreaObj));
        var view2 = result["camera"]?["view"] as JObject;
        var points = new JArray();
        foreach (var p in req.Args["points"] as JArray ?? []) {
            var x = (float?) p["x"] ?? 0f;
            var y = (float?) p["y"] ?? 0f;
            var o = new JObject { ["name"] = (string?) p["name"], ["x"] = x, ["y"] = y, ["lockAreas"] = AreasAt(areas, x, y) };
            if (view2 != null) o["inView"] = x >= (float) view2["minX"]! && x <= (float) view2["maxX"]! && y >= (float) view2["minY"]! && y <= (float) view2["maxY"]!;
            points.Add(o);
        }

        result["points"] = points;
        var cands = new JArray();
        Physics2D.SyncTransforms();
        var water = UnityEngine.Object.FindObjectsByType<SurfaceWaterRegion>(FindObjectsSortMode.None)
            .Select(w => w.GetComponent<Collider2D>()).Where(w => w != null && w.enabled).Select(w => new { w.bounds }).ToList();
        foreach (var c in req.Args["candidates"] as JArray ?? []) {
            var x = (float?) c["x"] ?? 0f;
            var y = (float?) c["y"] ?? 0f;
            var o = new JObject { ["x"] = x, ["y"] = y };
            var floor = SceneMapCommands.NearestFloor(x, y);
            if (floor == null) {
                o["floorY"] = null;
                o["problem"] = "no standable floor";
            } else {
                o["floorY"] = Geometry.R(floor.Value);
                if (hc != null) {
                    var col = hc.GetComponent<Collider2D>();
                    var feet = col != null ? hc.transform.position.y - col.bounds.min.y : 1.3f;
                    var centre = floor.Value + feet + 0.05f;
                    // the game takes control from a hero in water
                    o["problem"] = water.Any(w => w.bounds.min.x <= x && x <= w.bounds.max.x && w.bounds.min.y <= centre && floor.Value <= w.bounds.max.y)
                        ? "in water" : GameCommands.HeroSpotProblem(hc, x, centre);
                }

                var hz = SceneMapCommands.Hazards(new Bounds(new Vector3(x, floor.Value + 1.2f, 0f), new Vector3(2.5f, 3.5f, 100f)));
                o["hazard"] = hz.Count > 0 ? string.Join(", ", hz.Take(3).Select(h => $"{h.type} '{h.name}'")) : null;
            }

            o["lockAreas"] = AreasAt(areas, x, floor ?? y);
            cands.Add(o);
        }

        result["candidates"] = cands;
        return result;
    }
}
