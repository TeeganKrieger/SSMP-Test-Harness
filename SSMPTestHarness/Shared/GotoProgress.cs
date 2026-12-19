using System;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Progress/stuck bookkeeping of hero/goto (pure logic, no Unity; replayed by `harness selftest`).
/// Progress = the distance to the target shrinking by at least <see cref="ProgressStep"/>. Without progress the
/// walker first tries jumps (when it can jump), then gives up: after <see cref="StuckSeconds"/> once the jumps are
/// used up, and after <see cref="HardStuckSeconds"/> in any case (e.g. clinging to a wall or stuck mid-air, where
/// no jump is possible and the hero is never "on ground").
/// </summary>
internal sealed class GotoProgress {
    public enum Decision { Continue, Jump, Stuck }

    public float ProgressStep = 0.3f;
    public float StuckSeconds = 3f;
    public float HardStuckSeconds = 5f;
    public float JumpCooldown = 0.5f;
    public int MaxJumpsWithoutProgress = 2;

    private float _best = float.MaxValue;
    private float _lastProgress = float.NaN;
    private float _lastJump = -100f;
    public int JumpsSinceProgress { get; private set; }
    public int Jumps { get; private set; }

    public float IdleSeconds(float now) => float.IsNaN(_lastProgress) ? 0 : now - _lastProgress;

    /// <summary>Record a jump made for another reason (wall/gap ahead, target above).</summary>
    public void NoteJump(float now) {
        _lastJump = now;
        JumpsSinceProgress++;
        Jumps++;
    }

    public bool JumpReady(float now) => now - _lastJump > JumpCooldown;

    /// <param name="now">Seconds.</param>
    /// <param name="distance">Remaining horizontal distance to the target.</param>
    /// <param name="canJump">Hero on the ground (jumps possible).</param>
    /// <param name="allowJump">Jumping allowed at all.</param>
    public Decision Update(float now, float distance, bool canJump, bool allowJump) {
        if (float.IsNaN(_lastProgress) || distance < _best - ProgressStep) {
            _best = Math.Min(_best, distance);
            _lastProgress = now;
            JumpsSinceProgress = 0;
        }

        var idle = now - _lastProgress;
        if (idle > HardStuckSeconds) return Decision.Stuck;
        var jumpsLeft = allowJump && JumpsSinceProgress < MaxJumpsWithoutProgress;
        if (idle > StuckSeconds && !jumpsLeft) return Decision.Stuck;
        if (jumpsLeft && canJump && idle > StuckSeconds / 2f && JumpReady(now)) {
            NoteJump(now);
            return Decision.Jump;
        }

        return Decision.Continue;
    }

    /// <summary>Human-readable reason for a stuck result from what the terrain probes found.</summary>
    /// <param name="maxJumpHeight">Computed full-jump height (see <see cref="JumpPhysics"/>), if known.</param>
    /// <param name="wallJump">Whether the hero has the wall jump (PlayerData.hasWalljump), if known.</param>
    public static string StuckHint(float idleSeconds, float? wallX, float? wallHeight, bool gapAhead, float startY, float y,
        bool onGround, bool touchingWall, float? maxJumpHeight = null, bool? wallJump = null, int wallJumps = 0) {
        var parts = new System.Collections.Generic.List<string>();
        var jumpInfo = maxJumpHeight is { } mj && !float.IsNaN(mj) ? $"max jump ≈ {mj:0.0} units" : null;
        if (wallX.HasValue) {
            var wall = wallHeight.HasValue
                ? $"blocked by a wall at x≈{wallX.Value:0.#} about {wallHeight.Value:0.#} units high"
                : $"blocked by a wall at x≈{wallX.Value:0.#} more than 10 units high";
            if (jumpInfo != null) {
                var verdict = wallHeight.HasValue && wallHeight.Value <= maxJumpHeight!.Value - 0.3f
                    ? "should be jumpable (take-off/ledge problem?)"
                    : "too high for a single jump";
                wall += $" ({jumpInfo}: {verdict})";
            }

            parts.Add(wall);
        } else if (gapAhead) {
            parts.Add("no ground ahead (gap or drop)");
        } else {
            parts.Add("no visible obstacle (slope, moving object, enemy or input not applied?)");
            if (jumpInfo != null) parts.Add(jumpInfo);
        }

        if (y < startY - 1.5f) parts.Add($"on a lower level than the start (y {y:0.#} vs {startY:0.#})");
        else if (y > startY + 1.5f) parts.Add($"on a higher level than the start (y {y:0.#} vs {startY:0.#})");
        if (!onGround) parts.Add(touchingWall ? "hanging on a wall" : "not on the ground");
        if (wallJump == false && (touchingWall || wallX.HasValue)) parts.Add("no wall jump ability");
        else if (wallJumps > 0) parts.Add($"{wallJumps} wall jump(s) tried");
        return $"stuck: no progress for {idleSeconds:0.#}s; " + string.Join("; ", parts);
    }
}
