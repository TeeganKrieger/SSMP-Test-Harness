using System;
using System.Collections.Generic;

namespace SSMPTestHarness.Shared;

/// <summary>How the host moved at a trail sample (derived from position over time; no game types).</summary>
internal enum MoveKind : byte { Ground, JumpStart, Apex, Landing, Dash, Wall, Drop, Air }

/// <summary>Optional animation hint for a sample (where the remote player's animation clip is known).</summary>
internal enum AnimHint : byte { None, Dash, Wall }

internal struct TrailPoint {
    public long Seq;
    public float T, X, Y;
    public MoveKind Kind;
    /// <summary>JumpStart only: height reached above the take-off (set when the apex is seen).</summary>
    public float Height;
    public AnimHint Hint;
}

/// <summary>
/// The host's recent path as seen by the companion (pure logic, replayed by `harness selftest`). A fixed-size ring buffer of
/// samples (at most one per <see cref="MinInterval"/>); each gets a <see cref="MoveKind"/> from position changes alone:
/// a fast upward move from the ground is a jump start (the previous sample becomes the take-off spot), the turn of the vertical
/// speed is the apex (giving the jump its height), a stop after a fall is the landing, a fast fall without a jump is a drop,
/// fast horizontal movement is a dash, and slow horizontal movement in the air is wall contact.
/// Cleared by <see cref="Clear"/> (scene change) and automatically when the host teleports (a jump in position).
/// </summary>
internal sealed class HostTrail {
    public const int Capacity = 192;
    public float MinInterval = 0.1f;
    public float TeleportJump = 14f;
    public float DashSpeed = 15f;
    public float JumpVy = 3.5f;
    public float DropVy = -6f;

    private readonly TrailPoint[] _p = new TrailPoint[Capacity];
    private int _count;
    private long _seq;
    private bool _have, _inAir, _apexSeen;
    private float _lt, _lx, _ly, _lvy;
    private long _jumpSeq = -1;
    private float _jumpY;

    public int Count => _count;
    public long NewestSeq => _seq - 1;
    public long OldestSeq => _seq - _count;
    public int Clears { get; private set; }

    public void Clear() {
        _count = 0;
        _have = false;
        _inAir = false;
        _apexSeen = false;
        _jumpSeq = -1;
        _lvy = 0;
        Clears++;
    }

    public bool TryGet(long seq, out TrailPoint p) {
        if (seq < OldestSeq || seq > NewestSeq) { p = default; return false; }
        p = _p[seq % Capacity];
        return true;
    }

    private void Set(long seq, TrailPoint p) => _p[seq % Capacity] = p;

    private void Push(float t, float x, float y, MoveKind k, AnimHint h) {
        var p = new TrailPoint { Seq = _seq, T = t, X = x, Y = y, Kind = k, Hint = h };
        _p[_seq % Capacity] = p;
        _seq++;
        if (_count < Capacity) _count++;
    }

    /// <summary>Adds a sample. Returns false when the sample was a host teleport (the trail was cleared and restarted).</summary>
    public bool Add(float t, float x, float y, AnimHint hint = AnimHint.None) {
        if (!_have) {
            Push(t, x, y, MoveKind.Ground, hint);
            (_lt, _lx, _ly, _have, _lvy) = (t, x, y, true, 0f);
            return true;
        }

        var dt = t - _lt;
        if (dt < MinInterval) return true;
        var dist = (float) Math.Sqrt((x - _lx) * (x - _lx) + (y - _ly) * (y - _ly));
        if (dist > TeleportJump && dt < 0.6f) {
            Clear();
            Push(t, x, y, MoveKind.Ground, hint);
            (_lt, _lx, _ly, _have) = (t, x, y, true);
            return false;
        }

        var vx = (x - _lx) / dt;
        var vy = (y - _ly) / dt;
        var kind = MoveKind.Ground;
        if (hint == AnimHint.Dash || Math.Abs(vx) >= DashSpeed) {
            kind = MoveKind.Dash;
        } else if (_inAir && (hint == AnimHint.Wall || (Math.Abs(vx) < 0.3f && (vy > 1f || (vy < 0f && vy > -5f))))) {
            kind = MoveKind.Wall;
        } else if (!_inAir && vy > JumpVy) {
            kind = MoveKind.Air;
            _inAir = true;
            _apexSeen = false;
            _jumpY = _ly;
            // The previous sample is the take-off spot.
            if (TryGet(NewestSeq, out var prev)) {
                prev.Kind = MoveKind.JumpStart;
                Set(prev.Seq, prev);
                _jumpSeq = prev.Seq;
            }
        } else if (!_inAir && vy < DropVy) {
            kind = MoveKind.Drop;
            _inAir = true;
            _jumpSeq = -1;
            _apexSeen = true;
        } else if (_inAir) {
            if (!_apexSeen && vy <= 0f && _lvy > 0f) {
                kind = MoveKind.Apex;
                _apexSeen = true;
                if (_jumpSeq >= 0 && TryGet(_jumpSeq, out var js)) {
                    js.Height = Math.Max(0f, y - _jumpY);
                    Set(js.Seq, js);
                }
            } else if ((_lvy < -3f && vy > -1.5f) || (Math.Abs(vy) < 0.2f && Math.Abs(_lvy) < 0.2f && _apexSeen)) {
                kind = MoveKind.Landing;
                _inAir = false;
            } else {
                kind = MoveKind.Air;
            }
        }

        Push(t, x, y, kind, hint);
        (_lt, _lx, _ly, _lvy) = (t, x, y, vy);
        return true;
    }
}

internal struct FollowObs {
    public float Now, X, Y, Vy;
    public bool OnGround, OnWall;
    public float HostX, HostY;
    public float MaxJump, JumpHold;
    public bool HasDouble, HasWall, HasDash;
    /// <summary>Open ground with a clear direct line to the host.</summary>
    public bool DirectClear;
}

internal struct Waypoint {
    public bool Valid;
    public float X, Y;
    public MoveKind Kind;
    public bool Direct;
    public bool JumpNow;
    public float JumpHold;
    /// <summary>In the air: steer towards X (a landing point).</summary>
    public bool AirSteer;
    /// <summary>On a wall in the air with the landing above: press jump again.</summary>
    public bool WallJump;
    public bool Teleport;
    public string? Reason;
    public long Seg;
}

/// <summary>"Give me the next waypoint": the seam where a path finder can replace or extend the trail follower.</summary>
internal interface IWaypointProvider {
    Waypoint Next(in FollowObs o);
    void Reset();
    /// <summary>The caller saw no progress towards the last waypoint.</summary>
    void ReportStuck(float now);
    /// <summary>Increases whenever the provider advanced along its route (jump done, trail point reached).</summary>
    long ProgressCount { get; }
}

/// <summary>Direct line only: walk straight to the host (the simple follow; the trail follower falls back to it).</summary>
internal sealed class DirectWaypoints : IWaypointProvider {
    public long ProgressCount => 0;
    public Waypoint Next(in FollowObs o) => new() { Valid = true, X = o.HostX, Y = o.HostY, Direct = true, Kind = MoveKind.Ground };
    public void Reset() { }
    public void ReportStuck(float now) { }
}

/// <summary>
/// Follows the host's trail: walk straight to the host on open ground, else join the trail at the latest point directly
/// reachable and follow it. Jumps where the host jumped (hold time from the height reached) and steers to the recorded landing
/// point in the air. Loops are skipped (the latest directly reachable point wins). A segment that fails twice (landing off target,
/// timeout, stuck, or an ability this save lacks) requests the teleport fallback and is reported through <see cref="SegmentFailed"/>.
/// </summary>
internal sealed class TrailFollower : IWaypointProvider {
    private enum Phase { Walk, Jump }

    private readonly HostTrail _trail;
    private readonly Func<float, float, bool> _reachable;
    private readonly Dictionary<long, int> _fails = new();
    private Phase _phase;
    private long _cur = -1, _jumpSeq;
    private float _jumpT, _lastWallJump = -10f;
    private bool _teleportRequested;
    private string? _teleportReason;
    private long _teleportSeg;
    private float _tpX, _tpY, _lastX, _lastY;

    public long ProgressCount { get; private set; }
    public int FailedSegments { get; private set; }
    public int Failures(long seg) => _fails.TryGetValue(seg, out var n) ? n : 0;
    /// <summary>Segment seq, position, reason.</summary>
    public event Action<long, float, float, string>? SegmentFailed;

    public TrailFollower(HostTrail trail, Func<float, float, bool> reachableFromHero) {
        _trail = trail;
        _reachable = reachableFromHero;
    }

    public void Reset() {
        _phase = Phase.Walk;
        _cur = -1;
        _teleportRequested = false;
        _fails.Clear();
    }

    private void Fail(long seg, float x, float y, string reason, bool hard) {
        var n = Failures(seg) + (hard ? 2 : 1);
        _fails[seg] = n;
        FailedSegments++;
        SegmentFailed?.Invoke(seg, x, y, reason);
        if (n >= 2) {
            _teleportRequested = true;
            _teleportReason = reason;
            _teleportSeg = seg;
            _tpX = x;
            _tpY = y;
        }
    }

    public void ReportStuck(float now) {
        if (_phase != Phase.Walk) return;
        var seg = _cur + 1;
        if (_trail.TryGet(seg, out var p)) Fail(seg, p.X, p.Y, "stuck walking to trail point", false);
        else Fail(_cur, _lastX, _lastY, "stuck (no trail point, direct walk)", false); // the hero's own position: where it is stuck
        _cur = -1;
    }

    private static Waypoint Direct(in FollowObs o) => new() { Valid = true, X = o.HostX, Y = o.HostY, Direct = true, Kind = MoveKind.Ground };

    private Waypoint TeleportWp() {
        _teleportRequested = false;
        return new Waypoint { Valid = true, Teleport = true, Reason = _teleportReason, Seg = _teleportSeg, X = _tpX, Y = _tpY };
    }

    public Waypoint Next(in FollowObs o) {
        _lastX = o.X; _lastY = o.Y;
        if (_teleportRequested) return TeleportWp();
        if (_phase == Phase.Walk && o.DirectClear && Math.Abs(o.HostY - o.Y) < 2f) {
            _cur = -1;
            return Direct(o);
        }

        if (_trail.Count == 0) return Direct(o);
        if (_phase == Phase.Jump) {
            var w = JumpStep(o);
            if (_teleportRequested) return TeleportWp();
            if (_phase == Phase.Jump) return w;
        }

        return WalkStep(o);
    }

    private void Join(in FollowObs o) {
        _cur = -1;
        for (var s = _trail.NewestSeq; s >= _trail.OldestSeq; s--) {
            if (_trail.TryGet(s, out var p) && p.Kind != MoveKind.Air && _reachable(p.X, p.Y)) {
                // joining at a take-off spot: stay one before it so it is found as the next jump
                _cur = p.Kind == MoveKind.JumpStart && s > _trail.OldestSeq ? s - 1 : s;
                return;
            }
        }

        var best = float.MaxValue;
        for (var s = _trail.OldestSeq; s <= _trail.NewestSeq; s++) {
            if (!_trail.TryGet(s, out var p)) continue;
            var d = (p.X - o.X) * (p.X - o.X) + (p.Y - o.Y) * (p.Y - o.Y);
            if (d < best) { best = d; _cur = s; }
        }
    }

    private static bool At(in FollowObs o, in TrailPoint p, float tx = 0.8f, float ty = 1.5f) =>
        Math.Abs(p.X - o.X) < tx && Math.Abs(p.Y - o.Y) < ty;

    private Waypoint WalkStep(in FollowObs o) {
        if (_cur < _trail.OldestSeq || _cur > _trail.NewestSeq) Join(o);
        if (_cur < 0) return Direct(o);
        // Nothing newer than the point we are at: walk to the host.
        if (_cur >= _trail.NewestSeq) return Direct(o);

        // First special (jump start) after the current point; plain points before it are walked.
        long special = -1;
        for (var s = _cur + 1; s <= _trail.NewestSeq; s++) {
            if (_trail.TryGet(s, out var p) && p.Kind == MoveKind.JumpStart) { special = s; break; }
        }

        var last = special >= 0 ? special : _trail.NewestSeq;
        long target = -1;
        for (var s = last; s > _cur; s--) {
            if (!_trail.TryGet(s, out var p)) continue;
            if (p.Kind == MoveKind.Air || p.Kind == MoveKind.Apex) continue;
            if (_reachable(p.X, p.Y)) { target = s; break; }
        }

        if (target < 0) target = _cur + 1; // step along (a drop, or a point we cannot test)
        _trail.TryGet(target, out var tp);
        if (At(o, tp) || (tp.Kind == MoveKind.Drop && o.Y < tp.Y + 1f && Math.Abs(tp.X - o.X) < 1.5f)) {
            _cur = target;
            ProgressCount++;
            if (target == special) return StartJump(o, tp);
            return Next(o);
        }

        if (target == special && o.OnGround && Math.Abs(tp.X - o.X) < 0.7f) return StartJump(o, tp);
        return new Waypoint { Valid = true, X = tp.X, Y = tp.Y, Kind = tp.Kind, Seg = target };
    }

    private Waypoint StartJump(in FollowObs o, in TrailPoint js) {
        // Abilities the recorded segment needs.
        bool needDash = false, needWall = false;
        long landing = -1;
        for (var s = js.Seq + 1; s <= _trail.NewestSeq; s++) {
            if (!_trail.TryGet(s, out var p)) continue;
            if (p.Kind == MoveKind.Dash) needDash = true;
            if (p.Kind == MoveKind.Wall) needWall = true;
            if (p.Kind == MoveKind.Landing) { landing = s; break; }
        }

        var needDouble = o.MaxJump > 0 && js.Height > o.MaxJump * 1.05f;
        string? missing = needDouble && !o.HasDouble ? "double jump" : needWall && !o.HasWall ? "wall jump" : needDash && !o.HasDash ? "dash" : null;
        if (missing != null) {
            Fail(js.Seq, js.X, js.Y, "missing ability: " + missing, true);
            _cur = -1;
            return _teleportRequested ? TeleportWp() : Direct(o);
        }

        _phase = Phase.Jump;
        _jumpSeq = js.Seq;
        _jumpT = o.Now;
        var frac = o.MaxJump > 0 ? Math.Min(1f, Math.Max(0.35f, js.Height / o.MaxJump)) : 1f;
        var hold = o.JumpHold * frac;
        if (needDouble || needWall || js.Height <= 0f) hold = o.JumpHold;
        return new Waypoint { Valid = true, X = js.X, Y = js.Y, Kind = MoveKind.JumpStart, JumpNow = true, JumpHold = hold, Seg = js.Seq };
    }

    private bool LandingOf(long jumpSeq, out TrailPoint landing) {
        for (var s = jumpSeq + 1; s <= _trail.NewestSeq; s++) {
            if (_trail.TryGet(s, out var p) && p.Kind == MoveKind.Landing) { landing = p; return true; }
        }

        _trail.TryGet(_trail.NewestSeq, out landing);
        return false;
    }

    private Waypoint JumpStep(in FollowObs o) {
        var el = o.Now - _jumpT;
        var haveLanding = LandingOf(_jumpSeq, out var land);
        if (o.OnGround && el > 0.3f) {
            if (haveLanding && Math.Abs(o.X - land.X) < 3f && Math.Abs(o.Y - land.Y) < 2.5f) {
                _cur = land.Seq;
                _fails.Remove(_jumpSeq);
                ProgressCount++;
            } else {
                _trail.TryGet(_jumpSeq, out var js);
                Fail(_jumpSeq, js.X, js.Y, haveLanding ? "landed off target" : "landed, no recorded landing", false);
                _cur = -1;
            }

            _phase = Phase.Walk;
            return default;
        }

        if (el > 3.5f) {
            _trail.TryGet(_jumpSeq, out var js);
            Fail(_jumpSeq, js.X, js.Y, "jump timeout", false);
            _phase = Phase.Walk;
            _cur = -1;
            return default;
        }

        var wallJump = o.OnWall && o.HasWall && !o.OnGround && land.Y > o.Y + 1f && o.Now - _lastWallJump > 0.5f;
        if (wallJump) _lastWallJump = o.Now;
        return new Waypoint { Valid = true, X = land.X, Y = land.Y, Kind = MoveKind.Air, AirSteer = true, WallJump = wallJump, Seg = _jumpSeq };
    }
}
