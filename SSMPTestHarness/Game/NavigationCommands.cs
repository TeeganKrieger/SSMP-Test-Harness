using System;
using System.Collections;
using System.Linq;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// hero/goto: a greedy, reactive walking controller on top of input injection (no pathfinding). Walks toward a
/// target x, jumps when terrain blocks the way ahead, when there is a gap ahead, or when the target is above; stops
/// within tolerance; detects being stuck. With a gate name it walks out through that transition and waits for the
/// scene change.
/// </summary>
internal sealed class NavigationCommands {
    private const float JumpHoldSeconds = 0.45f; // close to a full-height jump

    private sealed class Outcome {
        public bool Reached;
        public string Reason = "";
        public int Jumps;
    }

    private readonly HarnessPlugin _plugin;

    public NavigationCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.Register("hero/goto",
            "Walk the hero with injected input. Args: x (or dx relative to the hero), y?, tolerance=0.5, allowJump=true, failIfNotReached=true " +
            "(timeoutMs is the call's). Or gate=NAME (e.g. right1): walk out through that transition and wait for " +
            "the scene change. Greedy: jumps at walls/gaps/when the target is above; reports stuck/timeout with the " +
            "final position. No pathfinding, no wall jumps, dashes or climbing.",
            Goto);
    }

    private static Vector2 Pos(HeroController h) => h.transform.position;

    private IEnumerator Goto(CommandRequest req) {
        if (InputInjector.PatchError != null) {
            throw new HarnessException("input_unavailable", $"Input patch failed: {InputInjector.PatchError}");
        }

        var hero = SceneMapCommands.RequireHero();
        // Leave some of the call's budget to report back instead of being cancelled.
        var deadline = req.StartedRealtime + Mathf.Max(1f, req.TimeoutSeconds - 1f);
        var gateName = req.Str("gate");
        if (gateName != null) {
            yield return GotoGate(req, hero, gateName, deadline);
            yield break;
        }

        var dxArg = req.Float("dx");
        var tx = req.Float("x") ?? (dxArg.HasValue ? Pos(hero).x + dxArg.Value : (float?) null) ??
            throw new HarnessException("bad_args", "hero/goto needs x, dx (relative) or gate");
        var ty = req.Float("y");
        var tolerance = Mathf.Max(0.1f, req.Float("tolerance") ?? 0.5f);
        var allowJump = req.Bool("allowJump") ?? true;
        var start = Pos(hero);
        var outcome = new Outcome();
        yield return Walk(req, tx, ty, tolerance, allowJump, deadline, null, outcome);

        var end = Pos(SceneMapCommands.RequireHero());
        var result = new JObject {
            ["reached"] = outcome.Reached,
            ["reason"] = outcome.Reason,
            ["start"] = new JArray(Geometry.R(start.x), Geometry.R(start.y)),
            ["final"] = new JArray(Geometry.R(end.x), Geometry.R(end.y)),
            ["target"] = new JArray(tx, ty.HasValue ? ty.Value : null),
            ["distanceX"] = Geometry.R(Mathf.Abs(tx - end.x)),
            ["jumps"] = outcome.Jumps,
            ["scene"] = SceneMapCommands.ActiveSceneName()
        };
        if (!outcome.Reached && (req.Bool("failIfNotReached") ?? true)) {
            throw new HarnessException(outcome.Reason.StartsWith("timeout") ? "timeout" : "stuck",
                $"hero/goto did not reach x={tx}: {outcome.Reason} (at {end.x:0.##},{end.y:0.##})", result);
        }

        req.Result = result;
    }

    /// <summary>
    /// The controller loop. Holds Left/Right toward tx (refreshed every frame), jumps when needed, stops within
    /// tolerance. <paramref name="stopWhen"/> ends the walk early (e.g. a scene transition started).
    /// </summary>
    private IEnumerator Walk(CommandRequest req, float tx, float? ty, float tolerance, bool allowJump, float deadline,
        Func<bool>? stopWhen, Outcome outcome) {
        var progress = new GotoProgress();
        var startY = HeroController.UnsafeInstance != null ? Pos(HeroController.UnsafeInstance).y : 0f;
        try {
            while (true) {
                if (req.Cancelled) {
                    outcome.Reason = "cancelled";
                    yield break;
                }

                if (stopWhen != null && stopWhen()) {
                    outcome.Reached = true;
                    outcome.Reason = "stop condition";
                    yield break;
                }

                var hero = HeroController.UnsafeInstance;
                if (hero == null) {
                    outcome.Reason = "hero gone";
                    yield break;
                }

                var now = Time.realtimeSinceStartup;
                var pos = Pos(hero);
                var dx = tx - pos.x;
                var dist = Mathf.Abs(dx);
                var dir = dx > 0 ? 1 : -1;
                if (now > deadline) {
                    outcome.Reason = "timeout; " + Hint(hero, dir, progress.IdleSeconds(now), startY);
                    yield break;
                }

                if (dist <= tolerance) {
                    InputInjector.Release("Right");
                    InputInjector.Release("Left");
                    // Without a y target, x within tolerance is enough (even mid-air).
                    if (!ty.HasValue) {
                        outcome.Reached = true;
                        outcome.Reason = "reached";
                        yield break;
                    }

                    if (Mathf.Abs(ty.Value - pos.y) <= Mathf.Max(tolerance, 1.5f) && hero.cState.onGround) {
                        outcome.Reached = true;
                        outcome.Reason = "reached";
                        yield break;
                    }
                } else {
                    InputInjector.Release(dir > 0 ? "Left" : "Right");
                    InputInjector.Hold(dir > 0 ? "Right" : "Left", 0.2f);
                }

                // With a y target that needs jumping, the remaining "distance" includes the height difference.
                var measure = dist + (ty.HasValue && ty.Value - pos.y > 1.5f ? ty.Value - pos.y : 0f);
                var decision = progress.Update(now, measure, hero.cState.onGround, allowJump);
                if (decision == GotoProgress.Decision.Stuck) {
                    outcome.Reason = Hint(hero, dir, progress.IdleSeconds(now), startY);
                    yield break;
                }

                var jump = decision == GotoProgress.Decision.Jump;
                if (!jump && allowJump && hero.cState.onGround && progress.JumpReady(now) &&
                    progress.JumpsSinceProgress < 4 && JumpReason(hero, dir, dx, ty) != null) {
                    progress.NoteJump(now);
                    jump = true;
                }

                if (jump) InputInjector.Hold("Jump", JumpHoldSeconds);
                outcome.Jumps = progress.Jumps;
                yield return null;
            }
        } finally {
            InputInjector.Release("Right");
            InputInjector.Release("Left");
            InputInjector.Release("Jump");
        }
    }

    /// <summary>Terrain probes for a stuck/timeout message: wall ahead (x, height), gap ahead, level change.</summary>
    private static string Hint(HeroController hero, int dir, float idle, float startY) {
        var col = hero.GetComponent<Collider2D>();
        var pos = Pos(hero);
        float? wallX = null;
        float? wallHeight = null;
        var gap = false;
        if (col != null) {
            var b = col.bounds;
            var filter = SceneMapCommands.SolidFilter();
            var hits = new RaycastHit2D[4];
            var feet = b.min.y;
            if (FirstSolid(Physics2D.Raycast(new Vector2(b.center.x, feet + 0.4f), new Vector2(dir, 0), filter, hits,
                    b.extents.x + 3f), hits) is { } wall) {
                wallX = wall.point.x;
                // Height: raise the probe until it passes over the wall (max 10 units).
                for (var h = 0.5f; h <= 10f; h += 0.5f) {
                    if (FirstSolid(Physics2D.Raycast(new Vector2(b.center.x, feet + h), new Vector2(dir, 0), filter, hits,
                            Mathf.Abs(wall.point.x - b.center.x) + 0.3f), hits) == null) {
                        wallHeight = h;
                        break;
                    }
                }
            } else {
                var ahead = new Vector2(b.center.x + dir * (b.extents.x + 0.8f), feet + 0.2f);
                gap = Physics2D.Raycast(ahead, Vector2.down, filter, hits, 2.5f) == 0;
            }
        }

        return GotoProgress.StuckHint(idle, wallX, wallHeight, gap, startY, pos.y, hero.cState.onGround,
            hero.cState.touchingWall || hero.cState.wallClinging || hero.cState.wallSliding);
    }

    private static RaycastHit2D? FirstSolid(int count, RaycastHit2D[] hits) {
        for (var i = 0; i < count; i++) {
            if (hits[i].collider != null && !SceneMapCommands.IsOneWay(hits[i].collider)) return hits[i];
        }

        return null;
    }

    /// <summary>Why to jump now, or null: terrain ahead at body height, a gap ahead, or the target is above.</summary>
    private static string? JumpReason(HeroController hero, int dir, float dx, float? ty) {
        var col = hero.GetComponent<Collider2D>();
        if (col == null) return null;
        var b = col.bounds;
        var filter = SceneMapCommands.SolidFilter();
        var hits = new RaycastHit2D[4];

        // Wall: a solid (not one-way) collider within ~0.6 units ahead, slightly above the feet.
        var origin = new Vector2(b.center.x, b.min.y + 0.4f);
        var n = Physics2D.Raycast(origin, new Vector2(dir, 0), filter, hits, b.extents.x + 0.6f);
        for (var i = 0; i < n; i++) {
            if (!SceneMapCommands.IsOneWay(hits[i].collider) && Mathf.Abs(hits[i].normal.x) > 0.7f) return "wall";
        }

        // Gap: nothing solid below a point ahead (only if the target is further than the gap).
        if (Mathf.Abs(dx) > 1.5f) {
            var ahead = new Vector2(b.center.x + dir * (b.extents.x + 0.8f), b.min.y + 0.2f);
            if (Physics2D.Raycast(ahead, Vector2.down, filter, hits, 2.5f) == 0) return "gap";
        }

        // Target above and close horizontally.
        if (ty.HasValue && ty.Value - b.min.y > 1.5f && Mathf.Abs(dx) < 3f) return "target above";
        return null;
    }

    private IEnumerator GotoGate(CommandRequest req, HeroController hero, string gateName, float deadline) {
        var gates = SceneMapCommands.Gates();
        var gate = gates.FirstOrDefault(g => string.Equals(g.name, gateName, StringComparison.OrdinalIgnoreCase)) ??
                   gates.FirstOrDefault(g => g.name.IndexOf(gateName, StringComparison.OrdinalIgnoreCase) >= 0);
        if (gate == null) {
            throw new HarnessException("not_found", $"No transition '{gateName}' in {SceneMapCommands.ActiveSceneName()}",
                new JObject { ["gates"] = SceneMapCommands.Transitions(null) });
        }

        var startScene = SceneMapCommands.ActiveSceneName();
        var b = SceneMapCommands.BoundsOf(gate);
        var side = gate.GetGatePosition();
        var outcome = new Outcome();
        bool Leaving() {
            var h = HeroController.UnsafeInstance;
            return SceneMapCommands.ActiveSceneName() != startScene || (h != null && h.cState.transitioning);
        }

        switch (side) {
            case GatePosition.left:
                yield return Walk(req, b.min.x - 3f, null, 0.3f, true, deadline, Leaving, outcome);
                break;
            case GatePosition.right:
                yield return Walk(req, b.max.x + 3f, null, 0.3f, true, deadline, Leaving, outcome);
                break;
            case GatePosition.bottom:
                // Walk over the gate's centre; the hero falls in.
                yield return Walk(req, b.center.x, null, Mathf.Max(0.3f, b.extents.x * 0.5f), false, deadline, Leaving, outcome);
                break;
            default:
                // door (press Up when there) / top (jump there; usually needs abilities) / unknown
                yield return Walk(req, b.center.x, b.center.y, Mathf.Max(0.3f, b.extents.x * 0.5f), true, deadline, Leaving, outcome);
                if (!Leaving() && side == GatePosition.door) {
                    InputInjector.Hold("Up", 0.2f);
                    yield return new WaitForSecondsRealtime(0.4f);
                } else if (!Leaving() && side == GatePosition.top) {
                    InputInjector.Hold("Jump", JumpHoldSeconds);
                    yield return new WaitForSecondsRealtime(0.6f);
                }

                break;
        }

        // Wait for the new scene to be entered.
        while (!req.Cancelled && Time.realtimeSinceStartup < deadline) {
            var gm = GameManager.UnsafeInstance;
            var h = HeroController.UnsafeInstance;
            if (SceneMapCommands.ActiveSceneName() != startScene && gm != null && !gm.IsInSceneTransition &&
                h != null && !h.cState.transitioning) {
                break;
            }

            if (!Leaving() && !outcome.Reached && outcome.Reason != "") break; // walk failed, nothing happening
            yield return null;
        }

        var scene = SceneMapCommands.ActiveSceneName();
        var hero2 = HeroController.UnsafeInstance;
        var result = new JObject {
            ["gate"] = gate.name,
            ["side"] = side.ToString(),
            ["fromScene"] = startScene,
            ["scene"] = scene,
            ["sceneChanged"] = scene != startScene,
            ["expectedScene"] = gate.targetScene,
            ["expectedGate"] = gate.entryPoint,
            ["walk"] = outcome.Reason,
            ["jumps"] = outcome.Jumps,
            ["final"] = hero2 != null ? new JArray(Geometry.R(hero2.transform.position.x), Geometry.R(hero2.transform.position.y)) : null
        };
        if (scene == startScene) {
            throw new HarnessException(outcome.Reason == "timeout" ? "timeout" : "stuck",
                $"Did not leave {startScene} through {gate.name}: {outcome.Reason}", result);
        }

        req.Result = result;
    }
}
