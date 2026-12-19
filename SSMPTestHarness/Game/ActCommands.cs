using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// hero/act: do something to a world object at (x, y) the generic way a player would: teleport next to it (feet on
/// the floor), face it, then attack / interact (Up) / walk over it. Used by world-sync-check (breakable walls, levers,
/// pickups). Needs the hero in gameplay; inputs go through the injector like hero/goto.
/// </summary>
internal sealed class ActCommands {
    public void Register(CommandDispatcher d) {
        d.Register("hero/act",
            "Act on a world object at x,y. Args: action=hit|interact|pickup, x, y, count=3 (hits), side=auto|left|right (where " +
            "to stand; auto = the side the hero is on now), distance=1.4 (hit: stand this far from x), aim=auto|side|up|down (auto: up if the target is > 1.5 above the hero, else side) " +
            "(hit direction), settleMs=400, force=false (hit: an object that looks song/needolin-activated fails with not_hit_activatable unless force). hit: stand beside, face, Attack count times (0.45 s apart); if a Lever/Lever_tk2d/BridgeLever is within 3 units of x,y it tries both facing directions and aim side/up/down, checks the lever's live activated state after each, and returns leverAttempts + leverWorked. interact: stand at x, " +
            "press Up. pickup: stand 1.5 units before x and walk over it (then Up). Returns the stand position and steps.",
            Act);
    }

    private static IEnumerator Act(CommandRequest req) {
        var hero = SceneMapCommands.RequireHero();
        var action = (req.Str("action") ?? "hit").ToLowerInvariant();
        var x = req.Float("x") ?? throw new HarnessException("bad_args", "hero/act needs x");
        var y = req.Float("y") ?? throw new HarnessException("bad_args", "hero/act needs y");
        var count = Mathf.Clamp(req.Int("count") ?? 3, 1, 30);
        var side = (req.Str("side") ?? "auto").ToLowerInvariant();
        var distance = req.Float("distance") ?? 1.4f;
        var aim = (req.Str("aim") ?? "auto").ToLowerInvariant();
        var settle = (req.Int("settleMs") ?? 400) / 1000f;
        if (action is not ("hit" or "interact" or "pickup")) throw new HarnessException("bad_args", "action must be hit, interact or pickup");

        // dir: +1 = stand left of the target and face right.
        var dir = side switch {
            "left" => 1,
            "right" => -1,
            _ => hero.transform.position.x <= x ? 1 : -1
        };
        var standX = action switch {
            "hit" => x - dir * distance,
            "pickup" => x - dir * 1.5f,
            _ => x
        };
        var floor = SceneMapCommands.FloorBelow(standX, y + 1.5f, 12f) ??
                    throw new HarnessException("not_found", $"No floor below ({Geometry.R(standX)}, {Geometry.R(y + 1.5f)}) to stand on");
        var col = hero.GetComponent<Collider2D>();
        var feetOffset = col != null ? hero.transform.position.y - col.bounds.min.y : 1.3f;
        var steps = new JArray();
        if (action == "hit" && !(req.Bool("force") ?? false)) {
            // Song/needolin-activated objects ignore nail hits: say so at once instead of 6 pointless attempts.
            var notHit = new List<string>();
            var p = new Vector2(x, y);
            var anyHit = false;
            foreach (var mb in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) {
                if (mb == null || Vector2.Distance(mb.transform.position, p) > 2.5f) continue;
                var kind = ActivationKind(mb.gameObject);
                if (kind == "hit") { anyHit = true; break; }
                if (kind == "song" && SongActivationReason(mb.gameObject) is { } why && !notHit.Contains(why)) notHit.Add(why);
            }

            if (!anyHit && notHit.Count > 0) {
                throw new HarnessException("not_hit_activatable",
                    $"The object at ({Geometry.R(x)},{Geometry.R(y)}) looks song/needolin-activated, not hit-activatable ({string.Join("; ", notHit.Take(3))}); " +
                    "pick a hit lever (scenedata/list-candidates: activation=hit) or pass force=true to try anyway");
            }
        }

        InputInjector.Clear();
        GameCommands.SetHeroPosition(hero, standX, floor + feetOffset + 0.05f, true);
        // aim=auto: up when the target is more than 1.5 units above the hero (transform), e.g. a lever overhead;
        // else side (a down slash needs the hero in the air).
        if (aim == "auto") aim = y > floor + feetOffset + 1.5f ? "up" : "side";
        steps.Add($"stand at {Geometry.R(standX)},{Geometry.R(floor)} (target {Geometry.R(x)},{Geometry.R(y)}), facing {(dir > 0 ? "right" : "left")}");
        yield return new WaitForSecondsRealtime(settle);

        JArray? leverAttempts = null;
        JObject? leverWorked = null;
        var dirKey = dir > 0 ? "Right" : "Left";
        switch (action) {
            case "hit":
                var levers = FindLevers(x, y);
                if (levers.Count == 0) {
                    InputInjector.Hold(dirKey, 0.06f);
                    yield return new WaitForSecondsRealtime(0.12f);
                    for (var i = 0; i < count && !req.Cancelled; i++) {
                        if (aim == "up") InputInjector.Hold("Up", 0.2f);
                        if (aim == "down") InputInjector.Hold("Down", 0.2f);
                        InputInjector.Hold("Attack", 0.08f);
                        yield return new WaitForSecondsRealtime(0.45f);
                    }

                    steps.Add($"attacked {count}x ({aim})");
                    break;
                }

                // Lever(s) at the target: try facing/aim variants until the lever's live state flips.
                var info = new JArray(levers.Select(l => new JObject {
                    ["type"] = l.GetType().Name, ["path"] = Path(l.transform), ["pos"] = GameCommands.Vec(l.transform.position),
                    ["activated"] = ReadActivated(l), ["range"] = ReadRange(l)
                }));
                steps.Add($"{levers.Count} lever component(s) at the target: {info.ToString(Newtonsoft.Json.Formatting.None)}");
                if (levers.All(l => ReadActivated(l) == true)) steps.Add("all levers were already activated before the hit");
                var firstAim = aim;
                var aims = new List<string> { firstAim };
                foreach (var a in new[] { "side", "up", "down" }) if (!aims.Contains(a)) aims.Add(a);
                var dirs = side is "left" or "right" ? new[] { dir } : new[] { dir, -dir };
                var attempts = new JArray();
                var worked = (JObject?) null;
                foreach (var a in aims) {
                    foreach (var dd in dirs) {
                        if (worked != null || req.Cancelled) break;
                        var sx = a == "down" ? x : x - dd * distance;
                        var fl = SceneMapCommands.FloorBelow(sx, y + 1.5f, 12f);
                        if (fl == null) { attempts.Add(new JObject { ["aim"] = a, ["facing"] = dd > 0 ? "right" : "left", ["skipped"] = "no floor" }); continue; }
                        // down slash: be in the air above the lever; otherwise on the floor beside it.
                        var sy = a == "down" ? y + 2.2f : fl.Value + feetOffset + 0.05f;
                        InputInjector.Clear();
                        GameCommands.SetHeroPosition(hero, sx, sy, true);
                        yield return new WaitForSecondsRealtime(settle);
                        var key = dd > 0 ? "Right" : "Left";
                        InputInjector.Hold(key, 0.06f);
                        yield return new WaitForSecondsRealtime(0.12f);
                        var n = attempts.Count == 0 ? count : Mathf.Min(count, 2);
                        for (var i = 0; i < n && !req.Cancelled; i++) {
                            if (a == "up") InputInjector.Hold("Up", 0.2f);
                            if (a == "down") InputInjector.Hold("Down", 0.2f);
                            InputInjector.Hold("Attack", 0.08f);
                            yield return new WaitForSecondsRealtime(0.45f);
                            if (levers.Any(l => ReadActivated(l) == true)) break;
                        }

                        yield return new WaitForSecondsRealtime(0.5f);
                        var changed = levers.Any(l => ReadActivated(l) == true);
                        var att = new JObject {
                            ["aim"] = a, ["facing"] = dd > 0 ? "right" : "left", ["standX"] = Geometry.R(sx), ["standY"] = Geometry.R(sy),
                            ["leverActivated"] = changed
                        };
                        attempts.Add(att);
                        if (changed) worked = att;
                    }
                }

                InputInjector.Clear();
                steps.Add(worked != null
                    ? $"lever activated after {attempts.Count} attempt(s): aim={worked["aim"]}, facing={worked["facing"]}"
                    : $"lever state did not change after {attempts.Count} attempt(s) (see leverAttempts; Lever_tk2d.checkHeroRange / canHitTrigger may block)");
                leverAttempts = attempts;
                leverWorked = worked;
                break;
            case "interact":
                InputInjector.Hold("Up", 0.15f);
                yield return new WaitForSecondsRealtime(1f);
                steps.Add("pressed Up");
                break;
            case "pickup":
                InputInjector.Hold(dirKey, 0.6f);
                yield return new WaitForSecondsRealtime(0.7f);
                InputInjector.Hold("Up", 0.15f);
                yield return new WaitForSecondsRealtime(0.8f);
                steps.Add("walked over the target, pressed Up");
                break;
        }

        InputInjector.Clear();
        var h = HeroController.UnsafeInstance;
        req.Result = new JObject {
            ["action"] = action, ["target"] = new JArray(Geometry.R(x), Geometry.R(y)), ["standX"] = Geometry.R(standX),
            ["floorY"] = Geometry.R(floor), ["facing"] = dir > 0 ? "right" : "left", ["steps"] = steps,
            ["hero"] = h != null ? GameCommands.Vec(h.transform.position) : null, ["scene"] = GameCommands.CurrentScene()
        };
        if (leverAttempts != null) {
            ((JObject) req.Result)["leverAttempts"] = leverAttempts;
            ((JObject) req.Result)["leverWorked"] = leverWorked;
        }
    }

    private static readonly string[] HitTypes = { "Lever", "Lever_tk2d", "BridgeLever", "BossStatueLever", "Breakable" };

    private static IEnumerable<Transform> OwnerAndParent(GameObject go) {
        yield return go.transform;
        if (go.transform.parent != null) yield return go.transform.parent;
    }

    private static bool IsSongName(string? n) =>
        n != null && (n.IndexOf("needolin", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("song", StringComparison.OrdinalIgnoreCase) >= 0);

    /// <summary>
    /// Why this object is activated by song/needolin rather than by a nail hit, or null if nothing says so. Looks at the
    /// object and its parent: GameObject names, component type names (NeedolinTextOwner, SongGate...), PlayMaker FSM
    /// names, FSM state names and events mentioning needolin/song. (Hit objects: Lever, Lever_tk2d, BridgeLever, Breakable.)
    /// </summary>
    internal static string? SongActivationReason(GameObject go) {
        foreach (var t in OwnerAndParent(go)) {
            if (IsSongName(t.name)) return $"object name \"{t.name}\"";
            foreach (var c in t.GetComponents<Component>()) {
                if (c == null) continue;
                var n = c.GetType().Name;
                if (IsSongName(n)) return $"component {n} on {t.name}";
                if (c is PlayMakerFSM f) {
                    if (IsSongName(f.FsmName)) return $"FSM \"{f.FsmName}\" on {t.name}";
                    try {
                        foreach (var st in f.Fsm.States) {
                            if (st.Name.IndexOf("needolin", StringComparison.OrdinalIgnoreCase) >= 0 || st.Name.IndexOf("song", StringComparison.OrdinalIgnoreCase) >= 0) {
                                return $"FSM \"{f.FsmName}\" state \"{st.Name}\" on {t.name}";
                            }
                        }
                    } catch {
                        // FSM not initialised
                    }
                }
            }
        }

        return null;
    }

    /// <summary>"hit" (a hit component such as Lever/Breakable), "song" (needolin/song marker, no hit component) or null.</summary>
    internal static string? ActivationKind(GameObject go) {
        foreach (var t in OwnerAndParent(go)) {
            if (t.GetComponents<Component>().Any(c => c != null && Array.IndexOf(HitTypes, c.GetType().Name) >= 0)) return "hit";
        }

        return SongActivationReason(go) != null ? "song" : null;
    }

    private static readonly string[] LeverTypes = { "Lever", "Lever_tk2d", "BridgeLever" };

    /// <summary>Lever components (Lever, Lever_tk2d, BridgeLever) whose transform or collider is within 3 units of (x, y).</summary>
    private static List<MonoBehaviour> FindLevers(float x, float y) {
        var res = new List<MonoBehaviour>();
        var p = new Vector2(x, y);
        foreach (var mb in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) {
            if (mb == null || Array.IndexOf(LeverTypes, mb.GetType().Name) < 0) continue;
            var near = Vector2.Distance(mb.transform.position, p) <= 3f;
            if (!near) {
                foreach (var c in mb.GetComponentsInChildren<Collider2D>()) {
                    if (Vector2.Distance(c.ClosestPoint(p), p) <= 1f) { near = true; break; }
                }
            }

            if (near) res.Add(mb);
        }

        return res;
    }

    private static bool? ReadActivated(object o) {
        var f = o.GetType().GetField("activated", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        return f?.GetValue(o) as bool?;
    }

    private static JObject? ReadRange(object o) {
        object? Get(string n) => o.GetType().GetField(n, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(o);
        if (Get("checkHeroRange") is not bool check) return null;
        return new JObject { ["checkHeroRange"] = check, ["xMin"] = Get("xMin") is float a ? a : null, ["xMax"] = Get("xMax") is float b ? b : null,
                             ["yMin"] = Get("yMin") is float c ? c : null, ["yMax"] = Get("yMax") is float d ? d : null };
    }

    private static string Path(Transform t) {
        var s = t.name;
        for (var p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
        return s;
    }
}
