using System;
using System.Collections.Generic;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Gets the hero over a wall/ledge ahead that a jump can clear (pure logic; `harness selftest` runs it against a
/// small simulation). Why: running into the wall first makes the hero touch/cling to it, and Jump then becomes a wall
/// jump AWAY from the wall. So:
///   1. run-up jump: stand off at the distance the hero covers while rising to the ledge height (run speed x time to
///      height), backing off if closer; then run toward the wall and jump with Jump held to the apex, holding the
///      direction; double jump near the apex if still below the ledge (if the save has it);
///   2. if it ends up on the wall anyway: release the direction, press Jump (wall jump off), hold toward the wall
///      again after the wall-jump lock and double jump; on the wall again, repeat (chained wall jumps).
/// A landing below the ledge counts as a failed attempt; after <see cref="MaxAttempts"/> it gives up.
/// </summary>
internal sealed class ClimbPlanner {
    public enum Phase { Approach, BackOff, Rising, WallJump, Done, GaveUp }

    public struct Obs {
        public float T;
        public float FrontX; // leading edge of the hero's body in the walking direction
        public float FeetY;
        public float Vy;
        public bool OnGround;
        public bool OnWall; // touching / sliding / clinging, in the air
    }

    public struct Act {
        public int Move; // -1, 0, +1
        public bool Press; // a new Jump press (release first if held)
        public float Hold; // seconds to hold that press
    }

    private readonly JumpPhysics _p;
    private readonly float _runSpeed;
    private readonly int _dir;
    private readonly float _wallX;
    private readonly float _wallTop;
    private readonly bool _doubleJump;
    private readonly bool _wallJump;
    private readonly float _doubleGain;
    public int MaxAttempts = 3;
    public float WallJumpLockSeconds = 0.12f;

    public Phase State { get; private set; } = Phase.Approach;
    public int Attempts { get; private set; }
    public int WallJumps { get; private set; }
    public string? Succeeded { get; private set; }
    public string? GiveUpReason { get; private set; }
    public readonly List<string> Log = new();

    private string _strategy = "";
    private float _phaseT;
    private bool _doubleUsed;
    private bool _leftGround;

    public ClimbPlanner(JumpPhysics p, float runSpeed, int dir, float wallX, float wallTop, bool doubleJump, bool wallJump,
        float doubleJumpGain) {
        _p = p;
        _runSpeed = runSpeed > 0.5f ? runSpeed : 8f;
        _dir = dir >= 0 ? 1 : -1;
        _wallX = wallX;
        _wallTop = wallTop;
        _doubleJump = doubleJump;
        _wallJump = wallJump;
        _doubleGain = doubleJump ? Math.Max(0, doubleJumpGain) : 0;
    }

    /// <summary>Highest ledge (above the take-off feet) this planner tries.</summary>
    public float Reach => _p.MaxHeight + _doubleGain;

    public bool Active => State is not (Phase.Done or Phase.GaveUp);

    /// <summary>Run-up distance for a ledge <paramref name="need"/> above the feet (clamped 0.4..3.5).</summary>
    public float TakeoffDistance(float need) {
        var t = _p.TimeToHeight(Math.Min(need, _p.MaxHeight - 0.05f));
        if (float.IsNaN(t)) t = _p.ApexSeconds;
        return Math.Clamp(_runSpeed * t + 0.2f, 0.4f, 3.5f);
    }

    private bool Cleared(Obs o) => _dir * (o.FrontX - _wallX) > 0.3f && o.FeetY >= _wallTop - 0.5f;

    private Act Fail(Obs o, string why) {
        Log.Add($"attempt {Attempts} ({_strategy}): {why}");
        _doubleUsed = false;
        _leftGround = false;
        if (Attempts >= MaxAttempts) {
            State = Phase.GaveUp;
            GiveUpReason = $"{Attempts} climb attempts failed (last: {_strategy}, {why})";
            return new Act();
        }

        State = Phase.Approach;
        _phaseT = o.T;
        return new Act();
    }

    public Act Step(Obs o) {
        if (!Active) return new Act();
        if (Cleared(o) && (o.OnGround || o.FeetY > _wallTop + 0.2f)) {
            State = Phase.Done;
            Succeeded = _strategy.Length > 0 ? _strategy : "walked";
            Log.Add($"cleared the ledge at x≈{_wallX:0.#} (top {_wallTop:0.#}) by {Succeeded}");
            return new Act { Move = _dir };
        }

        var need = _wallTop - o.FeetY + 0.3f;
        switch (State) {
            case Phase.Approach:
            case Phase.BackOff: {
                if (!o.OnGround) {
                    // Still airborne from before (or knocked back): handle a wall contact, else wait.
                    if (o.OnWall && _wallJump) return StartWallJump(o, "wall jump");
                    return new Act { Move = _dir };
                }

                if (need > Reach + 0.1f) {
                    State = Phase.GaveUp;
                    GiveUpReason = $"ledge {need - 0.3f:0.#} units above the feet, reach ≈ {Reach:0.#}";
                    return new Act();
                }

                var dist = _dir * (_wallX - o.FrontX);
                var takeoff = TakeoffDistance(need);
                if (State == Phase.BackOff) {
                    if (dist < takeoff + 0.2f) return new Act { Move = -_dir };
                    State = Phase.Approach;
                    return new Act(); // stop, turn next frame
                }

                if (dist < takeoff - 0.25f) {
                    State = Phase.BackOff;
                    return new Act { Move = -_dir };
                }

                if (dist > takeoff + 0.25f) return new Act { Move = _dir };
                Attempts++;
                _strategy = "run-up jump";
                State = Phase.Rising;
                _phaseT = o.T;
                _doubleUsed = false;
                _leftGround = false;
                return new Act { Move = _dir, Press = true, Hold = _p.HoldSeconds };
            }

            case Phase.Rising: {
                if (!o.OnGround) _leftGround = true;
                if (o.OnWall && o.FeetY < _wallTop - 0.1f) {
                    if (_wallJump) return StartWallJump(o, "wall jump");
                    return Fail(o, "hit the wall below the ledge (no wall jump)");
                }

                if (_doubleJump && !_doubleUsed && !o.OnGround && o.Vy <= 0.5f && o.FeetY < _wallTop + 0.2f &&
                    o.T - _phaseT > 0.15f) {
                    _doubleUsed = true;
                    _strategy += " + double jump";
                    return new Act { Move = _dir, Press = true, Hold = 0.4f };
                }

                if ((o.OnGround && _leftGround) || o.T - _phaseT > 3f) return Fail(o, "landed below the ledge");
                return new Act { Move = _dir };
            }

            case Phase.WallJump: {
                if (!o.OnGround) _leftGround = true;
                var dt = o.T - _phaseT;
                if (o.OnWall && dt > 0.3f && o.FeetY < _wallTop - 0.1f && WallJumps < 6) {
                    return StartWallJump(o, _strategy.StartsWith("wall jump", StringComparison.Ordinal) ? "chained wall jumps" : "wall jump");
                }

                if (_doubleJump && !_doubleUsed && dt > WallJumpLockSeconds + 0.1f && !o.OnWall && o.FeetY < _wallTop + 0.2f &&
                    o.Vy <= 2f) {
                    _doubleUsed = true;
                    if (!_strategy.Contains("double jump")) _strategy += " + double jump";
                    return new Act { Move = _dir, Press = true, Hold = 0.4f };
                }

                if ((o.OnGround && _leftGround) || dt > 3f) return Fail(o, "landed below the ledge");
                // After the wall-jump lock, steer back toward the wall (higher than before).
                return new Act { Move = dt < WallJumpLockSeconds ? 0 : _dir };
            }
        }

        return new Act();
    }

    private Act StartWallJump(Obs o, string strategy) {
        if (State != Phase.Rising && State != Phase.WallJump) Attempts++;
        State = Phase.WallJump;
        _strategy = strategy;
        _phaseT = o.T;
        _doubleUsed = false; // a wall jump restores the double jump (HeroController.DoWallJump: doubleJumped = false)
        _leftGround = true;
        WallJumps++;
        // Release the direction and press Jump: on the wall that is a wall jump away from it.
        return new Act { Move = 0, Press = true, Hold = _p.HoldSeconds };
    }
}
