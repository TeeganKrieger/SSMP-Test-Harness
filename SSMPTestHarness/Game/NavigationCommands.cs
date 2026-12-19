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
    /// <summary>Jump physics of the current hero (see <see cref="JumpPhysics"/>): fields set on the hero prefab.</summary>
    internal static JumpPhysics Physics(HeroController hero) {
        try {
            var rb = hero.GetComponent<Rigidbody2D>();
            var scale = hero.DEFAULT_GRAVITY > 0 ? hero.DEFAULT_GRAVITY : rb != null ? rb.gravityScale : 0f;
            return new JumpPhysics(hero.JUMP_SPEED, hero.JUMP_STEPS, Time.fixedDeltaTime, Mathf.Abs(Physics2D.gravity.y) * scale);
        } catch (Exception) {
            return default;
        }
    }

    private static (bool? wallJump, bool? doubleJump) Abilities() {
        var pd = PlayerData.instance;
        return pd == null ? (null, null) : (pd.hasWalljump, pd.hasDoubleJump);
    }

    internal static JObject PhysicsInfo(HeroController hero) {
        var jp = Physics(hero);
        var (wj, dj) = Abilities();
        return new JObject {
            ["maxJumpHeight"] = jp.Valid ? Geometry.R(jp.MaxHeight) : null,
            ["jumpHoldSeconds"] = Geometry.R(jp.HoldSeconds),
            ["jumpSpeed"] = jp.JumpSpeed, ["jumpSteps"] = jp.JumpSteps, ["gravity"] = Geometry.R(jp.Gravity),
            ["fixedDeltaTime"] = jp.FixedDt, ["hasWalljump"] = wj, ["hasDoubleJump"] = dj
        };
    }

    private sealed class Outcome {
        public bool Reached;
        public string Reason = "";
        public int Jumps;
        public int WallJumps;
        public readonly JArray Climbs = new();
    }

    private readonly HarnessPlugin _plugin;

    public NavigationCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.Register("hero/goto",
            "Walk the hero with injected input. Args: x (or dx relative to the hero), y?, tolerance=0.5, allowJump=true, " +
            "failIfNotReached=true, stuckAction=drop|none (drop: release input and let the hero fall/stand before " +
            "returning) (timeoutMs is the call's). Or gate=NAME (e.g. right1): walk out through that transition and " +
            "wait for the scene change. Greedy: full-height jumps (Jump held to the computed apex); a jumpable wall/ledge " +
            "ahead is climbed by the ClimbPlanner (run-up jump from the right distance, double jump near the apex, " +
            "wall jump + double jump when clinging); result 'climbs' says which strategy cleared it. Reports " +
            "stuck/timeout with the final position, the reason and the max jump height. No pathfinding or dashes.",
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
        JObject? settled = null;
        if (!outcome.Reached && (req.Str("stuckAction") ?? "drop") == "drop") {
            settled = new JObject();
            yield return Settle(req, settled);
        }

        var end = Pos(SceneMapCommands.RequireHero());
        var result = new JObject {
            ["reached"] = outcome.Reached,
            ["reason"] = outcome.Reason,
            ["start"] = new JArray(Geometry.R(start.x), Geometry.R(start.y)),
            ["final"] = new JArray(Geometry.R(end.x), Geometry.R(end.y)),
            ["target"] = new JArray(tx, ty.HasValue ? ty.Value : null),
            ["distanceX"] = Geometry.R(Mathf.Abs(tx - end.x)),
            ["jumps"] = outcome.Jumps,
            ["wallJumps"] = outcome.WallJumps,
            ["climbs"] = outcome.Climbs,
            ["settled"] = settled,
            ["physics"] = PhysicsInfo(SceneMapCommands.RequireHero()),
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
        var physics = HeroController.UnsafeInstance != null ? Physics(HeroController.UnsafeInstance) : default;
        var hold = physics.HoldSeconds;
        // No new jump while the previous one is still held (a held button gives no new press edge).
        progress.JumpCooldown = hold + 0.1f;
        var jumpHeldUntil = 0f;
        var (hasWallJump, hasDoubleJump) = Abilities();
        ClimbPlanner? climb = null;
        float climbWallX = 0f, climbWallTop = 0f;
        var pendingPress = 0f; // a Jump press waiting one frame after the release (new press edge)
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
                    if (climb != null) outcome.Climbs.Add(ClimbReport(climb));
                    outcome.Reason = "timeout; " + Hint(hero, dir, progress.IdleSeconds(now), startY, physics, outcome.WallJumps);
                    yield break;
                }

                // Ledge/wall ahead that a jump can clear: the climb planner drives (see ClimbPlanner).
                if (climb == null && allowJump && dist > 1f && hero.GetComponent<Collider2D>() is { } hcol &&
                    ProbeWall(hero, dir, 3f) is { } wall && Mathf.Abs(wall.x - tx) > 0.3f && dir * (tx - wall.x) > 0) {
                    var heroPhysics = physics;
                    var dj = hasDoubleJump == true;
                    var gain = dj ? heroPhysics.DoubleJumpGain(hero.DOUBLE_JUMP_RISE_STEPS, hero.DOUBLE_JUMP_FALL_STEPS) : 0f;
                    var top = hcol.bounds.min.y + wall.height;
                    if (wall.height <= heroPhysics.MaxHeight + gain && heroPhysics.Valid &&
                        (Mathf.Abs(climbWallX - wall.x) > 0.5f || Mathf.Abs(climbWallTop - top) > 0.5f || outcome.Climbs.Count == 0)) {
                        climb = new ClimbPlanner(heroPhysics, SafeRunSpeed(hero), dir, wall.x, top, dj, hasWallJump != false, gain);
                        climbWallX = wall.x;
                        climbWallTop = top;
                    }
                }

                if (climb != null) {
                    var b = hero.GetComponent<Collider2D>()!.bounds;
                    var rb = hero.GetComponent<Rigidbody2D>();
                    var act = climb.Step(new ClimbPlanner.Obs {
                        T = now, FrontX = b.center.x + dir * b.extents.x, FeetY = b.min.y,
                        Vy = rb != null ? rb.linearVelocity.y : 0f, OnGround = hero.cState.onGround,
                        OnWall = !hero.cState.onGround && (hero.cState.wallSliding || hero.cState.wallClinging || hero.cState.touchingWall)
                    });
                    if (!climb.Active) {
                        outcome.Climbs.Add(ClimbReport(climb));
                        if (climb.State == ClimbPlanner.Phase.GaveUp) {
                            outcome.Reason = Hint(hero, dir, progress.IdleSeconds(now), startY, physics, outcome.WallJumps) +
                                             "; climb: " + climb.GiveUpReason;
                            yield break;
                        }

                        climb = null; // cleared: back to walking
                    } else {
                        if (act.Move >= 0) InputInjector.Release("Left");
                        if (act.Move <= 0) InputInjector.Release("Right");
                        if (act.Move != 0) InputInjector.Hold(act.Move > 0 ? "Right" : "Left", 0.2f);
                        if (pendingPress > 0) {
                            InputInjector.Hold("Jump", pendingPress);
                            jumpHeldUntil = now + pendingPress;
                            pendingPress = 0;
                        }

                        if (act.Press) {
                            InputInjector.Release("Jump");
                            pendingPress = Mathf.Max(0.1f, act.Hold);
                        }

                        outcome.WallJumps = Math.Max(outcome.WallJumps, climb.WallJumps);
                        // Progress bookkeeping continues (distance), but the planner decides when to give up.
                        progress.Update(now, dist, hero.cState.onGround, false);
                        yield return null;
                        continue;
                    }
                }

                if (pendingPress > 0) {
                    InputInjector.Hold("Jump", pendingPress);
                    jumpHeldUntil = now + pendingPress;
                    pendingPress = 0;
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
                    outcome.Reason = Hint(hero, dir, progress.IdleSeconds(now), startY, physics, outcome.WallJumps);
                    yield break;
                }

                var jump = decision == GotoProgress.Decision.Jump;
                var released = now > jumpHeldUntil + 0.05f;
                if (!jump && allowJump && hero.cState.onGround && progress.JumpReady(now) && released &&
                    progress.JumpsSinceProgress < 4 && JumpReason(hero, dir, dx, ty) != null) {
                    progress.NoteJump(now);
                    jump = true;
                }

                // Wall jump: on a wall in the air (sliding/clinging/touching) while the way on is up: a wall ahead
                // in the walking direction or a target above. Walking stays held toward the wall, so after the
                // kick-off (WJ lock) the hero comes back to it, higher.
                var onWall = !hero.cState.onGround &&
                             (hero.cState.wallSliding || hero.cState.wallClinging || hero.cState.touchingWall);
                if (!jump && allowJump && onWall && hasWallJump != false && released && progress.JumpReady(now) &&
                    progress.JumpsSinceProgress < 6 &&
                    (WallAhead(hero, dir) || (ty.HasValue && ty.Value - pos.y > 1f))) {
                    progress.NoteJump(now);
                    outcome.WallJumps++;
                    jump = true;
                }

                if (jump && released) {
                    InputInjector.Hold("Jump", hold);
                    jumpHeldUntil = now + hold;
                }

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
    private static string Hint(HeroController hero, int dir, float idle, float startY, JumpPhysics physics, int wallJumps) {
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
            hero.cState.touchingWall || hero.cState.wallClinging || hero.cState.wallSliding,
            physics.Valid ? physics.MaxHeight : (float?) null, Abilities().wallJump, wallJumps);
    }

    private static RaycastHit2D? FirstSolid(int count, RaycastHit2D[] hits) {
        for (var i = 0; i < count; i++) {
            if (hits[i].collider != null && !SceneMapCommands.IsOneWay(hits[i].collider)) return hits[i];
        }

        return null;
    }

    /// <summary>
    /// stuckAction "drop" (default): after a failed walk, leave the hero in a clean state for the next command: all
    /// injected input released, wait until it stands on the ground; if it still hangs on a wall, push away from the
    /// wall briefly to let go, and wait again. Bounded by the call's timeout (max ~3 s).
    /// </summary>
    private static IEnumerator Settle(CommandRequest req, JObject report) {
        InputInjector.Release("Right");
        InputInjector.Release("Left");
        InputInjector.Release("Jump");
        var start = Time.realtimeSinceStartup;
        var end = Mathf.Min(start + 3f, req.StartedRealtime + req.TimeoutSeconds - 0.3f);
        var pushed = false;
        while (Time.realtimeSinceStartup < end && !req.Cancelled) {
            var h = HeroController.UnsafeInstance;
            if (h == null) break;
            if (h.cState.onGround) break;
            var onWall = h.cState.wallSliding || h.cState.wallClinging || h.cState.touchingWall;
            if (onWall && !pushed && Time.realtimeSinceStartup - start > 0.6f) {
                // Push away from the wall (wall on the right when touchingWallR).
                InputInjector.Hold(h.touchingWallR ? "Left" : "Right", 0.15f);
                pushed = true;
            }

            yield return null;
        }

        var hero = HeroController.UnsafeInstance;
        report["onGround"] = hero != null && hero.cState.onGround;
        report["onWall"] = hero != null && (hero.cState.wallSliding || hero.cState.wallClinging || hero.cState.touchingWall);
        report["pushedOffWall"] = pushed;
        report["waitedMs"] = (int) ((Time.realtimeSinceStartup - start) * 1000);
    }

    private static float SafeRunSpeed(HeroController hero) {
        try {
            return hero.GetRunSpeed();
        } catch (Exception) {
            return hero.RUN_SPEED;
        }
    }

    private static JObject ClimbReport(ClimbPlanner c) => new() {
        ["result"] = c.State == ClimbPlanner.Phase.Done ? "cleared" : "gave up",
        ["strategy"] = c.Succeeded, ["attempts"] = c.Attempts, ["wallJumps"] = c.WallJumps,
        ["reason"] = c.GiveUpReason, ["reach"] = Geometry.R(c.Reach), ["log"] = new JArray(c.Log)
    };

    /// <summary>Solid wall ahead within <paramref name="reach"/> units of the body: its face x and its height above
    /// the feet (first 0.25-unit probe level that passes over it; up to 14 units, else null height → not returned).</summary>
    internal static (float x, float height)? ProbeWall(HeroController hero, int dir, float reach) {
        var col = hero.GetComponent<Collider2D>();
        if (col == null) return null;
        var b = col.bounds;
        var filter = SceneMapCommands.SolidFilter();
        var hits = new RaycastHit2D[4];
        var feet = b.min.y;
        var n = Physics2D.Raycast(new Vector2(b.center.x, feet + 0.4f), new Vector2(dir, 0), filter, hits, b.extents.x + reach);
        RaycastHit2D? wall = null;
        for (var i = 0; i < n; i++) {
            if (!SceneMapCommands.IsOneWay(hits[i].collider) && Mathf.Abs(hits[i].normal.x) > 0.7f) {
                wall = hits[i];
                break;
            }
        }

        if (wall == null) return null;
        var wx = wall.Value.point.x;
        for (var h = 0.65f; h <= 14f; h += 0.25f) {
            if (FirstSolid(Physics2D.Raycast(new Vector2(b.center.x, feet + h), new Vector2(dir, 0), filter, hits,
                    Mathf.Abs(wx - b.center.x) + 0.3f), hits) == null) {
                return (wx, h);
            }
        }

        return null;
    }

    /// <summary>A solid (not one-way) wall within <paramref name="reach"/> units ahead of the body, near the feet.</summary>
    private static bool WallAhead(HeroController hero, int dir, float reach = 0.6f) {
        var col = hero.GetComponent<Collider2D>();
        if (col == null) return false;
        var b = col.bounds;
        var hits = new RaycastHit2D[4];
        var origin = new Vector2(b.center.x, b.min.y + 0.4f);
        var n = Physics2D.Raycast(origin, new Vector2(dir, 0), SceneMapCommands.SolidFilter(), hits, b.extents.x + reach);
        for (var i = 0; i < n; i++) {
            if (!SceneMapCommands.IsOneWay(hits[i].collider) && Mathf.Abs(hits[i].normal.x) > 0.7f) return true;
        }

        return false;
    }

    /// <summary>Why to jump now, or null: terrain ahead at body height, a gap ahead, or the target is above.</summary>
    private static string? JumpReason(HeroController hero, int dir, float dx, float? ty) {
        var col = hero.GetComponent<Collider2D>();
        if (col == null) return null;
        var b = col.bounds;
        var filter = SceneMapCommands.SolidFilter();
        var hits = new RaycastHit2D[4];

        // Wall: take off close to it (within ~0.5 units of the body) so the full rise happens at the wall, not
        // before it; the run speed carries the hero forward during the rise.
        if (WallAhead(hero, dir, 0.5f)) return "wall";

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
                    InputInjector.Hold("Jump", Physics(HeroController.UnsafeInstance ?? hero).HoldSeconds);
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

        JObject? settled = null;
        if (SceneMapCommands.ActiveSceneName() == startScene && !Leaving() && (req.Str("stuckAction") ?? "drop") == "drop") {
            settled = new JObject();
            yield return Settle(req, settled);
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
            ["climbs"] = outcome.Climbs,
            ["settled"] = settled,
            ["final"] = hero2 != null ? new JArray(Geometry.R(hero2.transform.position.x), Geometry.R(hero2.transform.position.y)) : null
        };
        if (scene == startScene) {
            throw new HarnessException(outcome.Reason == "timeout" ? "timeout" : "stuck",
                $"Did not leave {startScene} through {gate.name}: {outcome.Reason}", result);
        }

        req.Result = result;
    }
}
