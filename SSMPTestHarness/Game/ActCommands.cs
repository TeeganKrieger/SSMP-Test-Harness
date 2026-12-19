using System.Collections;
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
            "(hit direction), settleMs=400. hit: stand beside, face, Attack count times (0.45 s apart). interact: stand at x, " +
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
        InputInjector.Clear();
        GameCommands.SetHeroPosition(hero, standX, floor + feetOffset + 0.05f, true);
        // aim=auto: up when the target is more than 1.5 units above the hero (transform), e.g. a lever overhead;
        // else side (a down slash needs the hero in the air).
        if (aim == "auto") aim = y > floor + feetOffset + 1.5f ? "up" : "side";
        steps.Add($"stand at {Geometry.R(standX)},{Geometry.R(floor)} (target {Geometry.R(x)},{Geometry.R(y)}), facing {(dir > 0 ? "right" : "left")}");
        yield return new WaitForSecondsRealtime(settle);

        var dirKey = dir > 0 ? "Right" : "Left";
        switch (action) {
            case "hit":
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
    }
}
