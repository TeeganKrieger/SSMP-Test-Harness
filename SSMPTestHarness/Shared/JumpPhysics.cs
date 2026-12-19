using System;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Full-jump estimate from HeroController's jump fields (pure logic; `harness selftest` checks it).
/// From the game (HeroController.Jump/FixedUpdate, build 1.1.33404): while Jump is held, every FixedUpdate sets
/// velocity.y = JUMP_SPEED for JUMP_STEPS+1 steps (jump_steps 0..JUMP_STEPS); then the hero rises ballistically
/// under gravity |Physics2D.gravity.y| * DEFAULT_GRAVITY (gravityScale). Releasing Jump while still rising (after
/// JUMP_STEPS_MIN) halves velocity.y (JumpReleased), so the button must stay down until the apex for full height.
/// Air hang (AIR_HANG_GRAVITY) only starts once falling and does not change the apex.
/// </summary>
internal readonly struct JumpPhysics {
    public readonly float JumpSpeed;
    public readonly int JumpSteps;
    public readonly float FixedDt;
    public readonly float Gravity;

    public JumpPhysics(float jumpSpeed, int jumpSteps, float fixedDt, float gravity) {
        JumpSpeed = jumpSpeed;
        JumpSteps = jumpSteps;
        FixedDt = fixedDt;
        Gravity = gravity;
    }

    public bool Valid => JumpSpeed > 0 && JumpSteps >= 0 && FixedDt > 0 && Gravity > 0;

    /// <summary>Seconds of constant-speed rise (JUMP_STEPS+1 fixed steps).</summary>
    public float RiseSeconds => (JumpSteps + 1) * FixedDt;

    /// <summary>Seconds from the press to the apex.</summary>
    public float ApexSeconds => RiseSeconds + JumpSpeed / Gravity;

    /// <summary>How long to hold Jump for a full jump: until the apex plus a little margin, clamped to 0.2..1.2 s.</summary>
    public float HoldSeconds => Valid ? Math.Clamp(ApexSeconds + 0.05f, 0.2f, 1.2f) : 0.5f;

    /// <summary>Apex height of a full jump above the take-off point (world units).</summary>
    public float MaxHeight => Valid ? JumpSpeed * RiseSeconds + JumpSpeed * JumpSpeed / (2f * Gravity) : float.NaN;

    public override string ToString() =>
        Valid
            ? $"max jump ≈ {MaxHeight:0.0} units (JUMP_SPEED {JumpSpeed:0.##}, JUMP_STEPS {JumpSteps}, g {Gravity:0.##}, hold {HoldSeconds:0.00}s)"
            : "jump physics unknown";
}
