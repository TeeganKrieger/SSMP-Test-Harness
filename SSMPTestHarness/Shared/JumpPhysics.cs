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

    /// <summary>Seconds from take-off until the feet are <paramref name="h"/> above it, NaN if a full jump does not get
    /// there.</summary>
    public float TimeToHeight(float h) {
        if (!Valid) return float.NaN;
        if (h <= 0) return 0;
        var h1 = JumpSpeed * RiseSeconds;
        if (h <= h1) return h / JumpSpeed;
        var h2 = h - h1;
        var disc = JumpSpeed * JumpSpeed - 2f * Gravity * h2;
        if (disc < 0) return float.NaN;
        return RiseSeconds + (JumpSpeed - (float) Math.Sqrt(disc)) / Gravity;
    }

    /// <summary>Extra height of a double jump started at the apex (HeroController.DoubleJump: after
    /// DOUBLE_JUMP_FALL_STEPS, velocity.y = JUMP_SPEED*1.1 for DOUBLE_JUMP_RISE_STEPS, then ballistic). Rough.</summary>
    public float DoubleJumpGain(int riseSteps, int fallSteps) {
        if (!Valid || riseSteps <= 0) return 0;
        var v = JumpSpeed * 1.1f;
        var fallT = fallSteps * FixedDt;
        return v * riseSteps * FixedDt + v * v / (2f * Gravity) - Gravity * fallT * fallT / 2f;
    }

    public override string ToString() =>
        Valid
            ? $"max jump ≈ {MaxHeight:0.0} units (JUMP_SPEED {JumpSpeed:0.##}, JUMP_STEPS {JumpSteps}, g {Gravity:0.##}, hold {HoldSeconds:0.00}s)"
            : "jump physics unknown";
}
