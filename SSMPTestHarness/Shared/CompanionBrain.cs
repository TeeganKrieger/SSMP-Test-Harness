using System;

namespace SSMPTestHarness.Shared;

internal enum CState : byte { Idle, Follow, Wander, Engage, Attack, Evade, Heal, Recover, ChangeScene, Dead, AwaitInput }

internal enum TeleportKind : byte { None, SameScene, CrossScene }

/// <summary>Options and tuning of the companion (distances in world units, times in seconds).</summary>
internal sealed class CompanionParams {
    /// <summary>0 = careful (keeps back, heals early, slower swings) .. 1 = reckless.</summary>
    public float Aggressiveness = 0.5f;
    /// <summary>Teleport fallback (same scene next to the host, or /tp across scenes) when stuck or too far.</summary>
    public bool Teleport = true;
    public bool Wander = true;
    public float WanderRadius = 9f;
    /// <summary>Fight leash (distance from the host); 0 = derived from aggressiveness.</summary>
    public float Leash = 0f;

    public float FollowStartMin = 6f, FollowStartMax = 8.5f;
    public float FollowStopMin = 2.2f, FollowStopMax = 5f;
    public float DashDist = 14f;
    public float TeleportDist = 38f, TeleportAfter = 6f, StuckSeconds = 2.2f;
    public float ReactMin = 0.12f, ReactMax = 0.32f;
    public float NailReachX = 3.0f, NailReachY = 3.0f, SideReachY = 1.3f;
    public float ExitDelay = 2.0f, UnknownExitSeconds = 9f, ExitWalkTimeout = 18f;
    public float MinDwell = 1.0f;
    public float LeashSeconds = 4f;
    /// <summary>An enemy that could not be reached (no progress) is ignored for this long; a fight that was just given up is not restarted sooner.</summary>
    public float UnreachableIgnore = 8f;

    public float FightLeash => Leash > 0 ? Leash : 14f + 16f * Aggressiveness;
}

/// <summary>Everything the companion senses in one frame (filled by the plugin; the brain never touches Unity).</summary>
internal struct CObs {
    public float Now;
    public bool InGame, Paused, Dead, Transitioning, Controllable, AtBench;
    public float X, Y, Vy;
    public bool OnGround, OnWall, FacingRight;
    public int Health, MaxHealth, Silk;
    public bool CanBind, HasDash, HasDouble, HasWall;
    public float JumpHold, MaxJump;
    public bool HostPresent, HostDirectClear;
    public float HostX, HostY;
    public bool WallLeft, WallRight, GapLeft, GapRight;
    public bool InteractNear;
    // the game waits for a player input: hero in a locked state (control relinquished / not accepting input) while the game runs (PLAYING or CUTSCENE),
    // not paused, not transitioning, not dead. SilkForBind = enough silk for a bind; StartScene = the first level of a new game.
    public bool Locked, SilkForBind, StartScene;
    // direction (-1/+1) that leaves the zone of a gate the hero stands in, 0 = not near a gate
    public int GateEscapeDir;
    // target (a living enemy) ---------------------------------------------------------------------------
    public bool HasTarget, TargetIsBoss;
    public float TX, TY, TGapX, TGapY;
    public int THp;
    // nearest incoming attack -------------------------------------------------------------------------------
    public bool ThreatNear;
    public float ThreatDx, ThreatDy;
    // the exit the host left through (known = a gate close to where the host was last seen) ----------------
    public bool ExitKnown;
    public float ExitX, ExitY;
}

/// <summary>What the companion wants pressed this frame (held states; taps are shaped by the brain).</summary>
internal sealed class CompanionIntent {
    public bool Left, Right, Up, Down, Jump, Dash, Attack, Cast;
    public TeleportKind Teleport;
    public bool LoadExit;
    public string? Reason;

    public void Reset() {
        Left = Right = Up = Down = Jump = Dash = Attack = Cast = false;
        Teleport = TeleportKind.None;
        LoadExit = false;
        Reason = null;
    }
}

internal sealed class TapButton {
    private float _until, _lockUntil;
    public bool Held(float now) => now < _until;
    public bool Tap(float now, float hold, float gap) {
        if (now < _lockUntil) return false;
        _until = now + hold;
        _lockUntil = now + hold + gap;
        return true;
    }

    public void Release() { _until = 0f; }
    public bool Ready(float now) => now >= _lockUntil;
}

/// <summary>
/// Waiting for a specific player input after a lock: after a death + respawn (or at the start of a new game) the tutorial scene holds the hero (control relinquished) until
/// Bind is pressed. Returns true once per attempt when the lock has lasted a human-like 2..4 s; retries after a pause, at most <see cref="MaxAttempts"/> per lock.
/// It only ever asks for Bind (Cast): never Submit/Jump, so no dialog, shop or menu is confirmed.
/// </summary>
internal sealed class AwaitInputGate {
    public const int MaxAttempts = 6;
    public const float HoldSeconds = 1.5f;
    private float _lockedSince = -1f, _nextAt;
    private int _attempts;
    public int Presses;
    public float LockedFor(float now) => _lockedSince < 0 ? 0f : now - _lockedSince;
    public void Reset() { _lockedSince = -1f; _attempts = 0; }

    /// <param name="wantsBind">the situation is one where Bind is the way out (low health, silk for a bind, after a respawn or on the start scene, nothing to interact with)</param>
    public bool Update(float now, bool locked, bool wantsBind, Random rng) {
        if (!locked) { Reset(); return false; }
        if (_lockedSince < 0) { _lockedSince = now; _nextAt = now + 2f + (float) rng.NextDouble() * 2f; }
        if (!wantsBind || _attempts >= MaxAttempts || now < _nextAt) return false;
        _attempts++;
        Presses++;
        _nextAt = now + HoldSeconds + 3f + (float) rng.NextDouble() * 2f;
        return true;
    }
}

/// <summary>Picks a random safe spot near the host for wandering (the plugin checks floor, hazards, exits, interactables).</summary>
internal interface ISpotPicker {
    bool TryPick(float hostX, float hostY, float radius, Random rng, out float x, out float y);
}

/// <summary>
/// Is the host travelling, or idle? Samples every 0.25 s into a 10 s ring. Travelling starts when the host got more than
/// <see cref="StartDist"/> away from where it was within the last 3 s and ends below <see cref="StopDist"/> (hysteresis), so
/// small movements do nothing. <see cref="IdleSeconds"/> = how long the host stayed within <see cref="IdleRadius"/>.
/// </summary>
internal sealed class HostMotion {
    public float StartDist = 6f, StopDist = 2.5f, IdleRadius = 2.0f;
    private const int N = 40;
    private readonly float[] _t = new float[N], _x = new float[N], _y = new float[N];
    private int _head, _count;
    private float _lastAdd = -100f;
    public bool Travelling { get; private set; }
    public float IdleSeconds { get; private set; }

    public void Reset() { _count = 0; _head = 0; Travelling = false; IdleSeconds = 0; _lastAdd = -100f; }

    public void Add(float now, float x, float y) {
        if (now - _lastAdd < 0.25f) return;
        _lastAdd = now;
        _t[_head] = now; _x[_head] = x; _y[_head] = y;
        _head = (_head + 1) % N;
        if (_count < N) _count++;
        float maxD = 0f;
        var idle = 0f;
        var stillIdle = true;
        for (var k = 1; k < _count; k++) {
            var i = (_head - 1 - k + N * 2) % N;
            var d = Dist(x, y, _x[i], _y[i]);
            if (now - _t[i] <= 3f && d > maxD) maxD = d;
            if (stillIdle) {
                if (d <= IdleRadius) idle = now - _t[i];
                else stillIdle = false;
            }
        }

        IdleSeconds = idle;
        if (!Travelling && maxD > StartDist) Travelling = true;
        else if (Travelling && maxD < StopDist) Travelling = false;
    }

    private static float Dist(float ax, float ay, float bx, float by) => (float) Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
}

/// <summary>Coalescing event gate: at most one emission per <see cref="MinInterval"/>; the newest suppressed value is emitted later by <see cref="Poll"/>.</summary>
internal sealed class EventGate<T> {
    public float MinInterval = 0.5f;
    private float _last = -1000f;
    private bool _has;
    private T? _pending;
    public int Suppressed { get; private set; }

    public bool Offer(float now, T value, out T? emit) {
        if (now - _last >= MinInterval) { _last = now; _has = false; emit = value; return true; }
        _pending = value; _has = true; Suppressed++; emit = default; return false;
    }

    public bool Poll(float now, out T? emit) {
        if (_has && now - _last >= MinInterval) { _last = now; _has = false; emit = _pending; return true; }
        emit = default;
        return false;
    }
}

/// <summary>
/// The companion's decision logic: observations in, held buttons out. No Unity, no clock: time comes from <see cref="CObs.Now"/>.
/// States: Idle, Follow, Wander, Engage, Attack, Evade, Heal, Recover (stuck), ChangeScene, Dead. Non-urgent changes go through a human
/// reaction delay with random variation and a minimum dwell time; hysteresis on every distance.
/// </summary>
internal sealed class CompanionBrain {
    private readonly CompanionParams _p;
    private readonly IWaypointProvider _wp;
    private readonly ISpotPicker? _spots;
    private readonly Random _rng;
    public readonly HostMotion Motion = new();

    public CState State { get; private set; } = CState.Idle;

    /// <summary>Why the companion does not press Bind while the hero is locked (status), or null.</summary>
    public string? AwaitBlockedBy { get; private set; }
    public string StateReason { get; private set; } = "";
    public event Action<CState, CState, string>? StateChanged;

    // counters
    public int HitsTaken, HitsDealt, Swings, Deaths, Teleports, TrailTeleports, StuckRecoveries, ExitsTaken, ExitLoads;

    private CState _pending = CState.Idle;
    private float _pendingAt = -1f, _since, _settleUntil;
    private readonly TapButton _jump = new(), _dash = new(), _attack = new(), _getUp = new(), _bind = new();
    public readonly AwaitInputGate Await = new();
    private bool _afterDeath;
    private float _controllableSince = -1f, _benchSince = -1f, _benchDelay;
    private int _moveDir;
    private float _followStart, _followStop;
    // hit tracking
    private int _lastHealth = -1, _lastTHp = -1;
    private float _lastHit = -100f, _backoffUntil, _healUntil, _healCool, _healStartHealth;
    // threat / evade
    private float _threatSince = -1f, _evadeUntil, _evadeCool, _lastIgnoreAt = -100f;
    private int _ignoreStreak;
    public int Ignores;
    // combat
    private float _nextSwing, _reposUntil, _targetIgnoreUntil, _firstSwingAt = -1f, _leashOutSince = -1f;
    private int _swingsSinceRepos, _swingsBeforeRepos = 3, _reposDir;
    // follow / waypoint
    private float _wpAt = -1f;
    private Waypoint _wpCur;
    private float _bestMeasure = float.MaxValue, _lastProgress;
    private long _lastProgressCount;
    private int _recoverStreak;
    private float _recoverUntil, _recoverStart;
    private float _farSince = -1f, _hardLeashSince = -1f;
    // wander
    private float _pauseUntil, _spotX, _spotY, _nextWanderPick;
    private bool _haveSpot;
    // exit / host gone
    private float _hostGoneAt = -1f, _exitWalkStart = -1f, _tpCool = -100f;
    // air
    private float _airSince = -1f;
    private bool _doubleUsed;
    private float _lastDash = -100f;

    public CompanionBrain(CompanionParams p, IWaypointProvider wp, Random rng, ISpotPicker? spots = null) {
        _p = p; _wp = wp; _rng = rng; _spots = spots;
        _followStart = Rand(p.FollowStartMin, p.FollowStartMax);
        _followStop = Rand(p.FollowStopMin, p.FollowStopMax);
    }

    private float Rand(float a, float b) => a + (float) _rng.NextDouble() * (b - a);
    private float React(float scale = 1f) => Rand(_p.ReactMin, _p.ReactMax) * scale;

    private void Enter(CState s, string reason, float now) {
        if (s == State) return;
        var old = State;
        State = s;
        StateReason = reason;
        _since = now;
        _pending = s;
        _pendingAt = -1f;
        _bestMeasure = float.MaxValue;
        _lastProgress = now;
        _haveSpot = false;
        if (s == CState.Wander) _wanderDelay = -1f;
        if (s == CState.Heal) { _healUntil = now + 3.2f; _healStartHealth = _lastHealth; }
        if (s == CState.Follow) {
            _followStart = Rand(_p.FollowStartMin, _p.FollowStartMax);
            _followStop = Rand(_p.FollowStopMin, _p.FollowStopMax);
        }

        StateChanged?.Invoke(old, s, reason);
    }

    /// <summary>The plugin moved the hero (teleport): forget routes and settle for a moment.</summary>
    public void NotifyTeleported(float now) {
        _arrivalUntil = now + 8f;
        _wp.Reset();
        _settleUntil = now + Rand(0.6f, 1.2f);
        _farSince = -1f;
        _recoverStreak = 0;
        _bestMeasure = float.MaxValue;
        _lastProgress = now;
    }

    /// <summary>The scene changed (loaded): everything about the old room is void.</summary>
    public void NotifySceneChanged(float now) {
        _arrivalUntil = now + 8f;
        _wp.Reset();
        Motion.Reset();
        _hostGoneAt = -1f;
        _exitWalkStart = -1f;
        _haveSpot = false;
        _wpAt = -1f;
        _targetIgnoreUntil = 0f;
    }

    public void Tick(in CObs o, CompanionIntent i) {
        i.Reset();
        var now = o.Now;
        _now = now;
        TrackHealth(o, now);
        if (o.Dead) {
            if (State != CState.Dead) { Deaths++; Enter(CState.Dead, "hero died", now); }
            _afterDeath = true;
            Await.Reset();
            ReleaseAll();
            return;
        }

        if (!o.AtBench) _benchSince = -1f;
        if (o.Controllable) {
            if (_controllableSince < 0) _controllableSince = now;
            if (now - _controllableSince > 1.5f) _afterDeath = false;
        } else _controllableSince = -1f;

        if (o.Locked && !o.AtBench && !o.Transitioning && !o.Paused) {
            // the game waits for Bind (death respawn in the tutorial, start of a new game): press it after a human-like pause
            // no silk check: the tutorial's locked respawn waits for Bind even with an empty spool (s30 re-check: silk 0/9, Bind released it)
            // Bind is Cast, not the interact button, and a locked hero can't interact: after a death the nearby needle of the tutorial (an interactable) must
            // not hold it back (s30 re-check: stuck 'Dead' next to it). Before any death, near an interactable, it still waits for the person.
            var wants = (_afterDeath || o.StartScene) && o.Health < o.MaxHealth && (_afterDeath || !o.InteractNear);
            AwaitBlockedBy = wants ? null : !(_afterDeath || o.StartScene) ? "no death, not the start scene" : o.Health >= o.MaxHealth ? "full health" : "interactable near";
            ReleaseAll(keepBind: true);
            if (Await.Update(now, true, wants, _rng)) _bind.Tap(now, AwaitInputGate.HoldSeconds, 0f);
            i.Cast = _bind.Held(now);
            if (wants) {
                Enter(CState.AwaitInput, "waiting for Bind (hero locked)", now);
                return;
            }
        } else {
            Await.Reset();
            _bind.Release();
            if (State == CState.AwaitInput) { _settleUntil = now + Rand(0.5f, 1.0f); Enter(CState.Idle, "input accepted", now); }
        }

        if (State == CState.Dead) {
            if (o.Transitioning || !o.Controllable) { ReleaseAll(keepBind: i.Cast); return; }
            _settleUntil = now + Rand(0.8f, 1.6f);
            Enter(CState.Idle, "respawned", now);
        }

        if (!o.InGame || o.Paused) {
            ReleaseAll();
            Enter(CState.Idle, o.Paused ? "paused" : "not in gameplay", now);
            return;
        }

        if (o.Transitioning) {
            ReleaseAll();
            Enter(CState.ChangeScene, "scene transition", now);
            _settleUntil = now + Rand(1.0f, 1.8f);
            return;
        }

        if (o.AtBench) {
            ReleaseAll();
            if (_benchSince < 0) { _benchSince = now; _benchDelay = Rand(0.7f, 1.8f); }
            if (now - _benchSince < _benchDelay) { i.Reason = "sitting on a bench"; return; }
            if (_getUp.Tap(now, 0.25f, 1f)) _moveDir = _rng.Next(2) == 0 ? -1 : 1;
            if (_getUp.Held(now)) { if (_moveDir < 0) i.Left = true; else i.Right = true; }
            i.Reason = "standing up from a bench";
            return;
        }

        if (!o.Controllable) {
            ReleaseAll();
            Enter(CState.Idle, "no control", now);
            return;
        }

        if (o.GateEscapeDir != 0 && now < _arrivalUntil && o.OnGround) {
            // arrived (teleport, scene change) inside a gate's trigger: walk out of it before the game takes the gate back to the previous room
            ReleaseAll();
            if (o.GateEscapeDir > 0) i.Right = true; else i.Left = true;
            i.Reason = "leaving a gate zone";
            return;
        }

        if (now < _settleUntil) {
            ReleaseAll();
            return;
        }

        if (State == CState.ChangeScene && o.HostPresent) Enter(CState.Idle, "settled", now);

        // air bookkeeping
        if (o.OnGround) { _airSince = -1f; _doubleUsed = false; }
        else if (_airSince < 0) _airSince = now;

        if (!o.HostPresent) {
            HostGone(o, i);
            Apply(i);
            return;
        }

        _hostGoneAt = -1f;
        _exitWalkStart = -1f;
        Motion.Add(now, o.HostX, o.HostY);
        var dx = o.HostX - o.X;
        var dy = o.HostY - o.Y;
        var dist = (float) Math.Sqrt(dx * dx + dy * dy);

        var desired = Decide(o, dist, now);
        var urgent = desired is CState.Evade or CState.Recover;
        var calm = State is CState.Idle or CState.Follow or CState.Wander && desired is CState.Idle or CState.Follow or CState.Wander;
        if (desired != State) {
            if (desired != _pending) {
                _pending = desired;
                _pendingAt = now + React(urgent ? 0.5f : 1f);
                if (calm) _pendingAt = Math.Max(_pendingAt, _since + _p.MinDwell);
            }

            if (now >= _pendingAt) Enter(desired, DesireReason, now);
        } else {
            _pending = State;
            _pendingAt = -1f;
        }

        Act(o, i, dist, now);
        Apply(i);
    }

    private string DesireReason = "";

    private float Leash(in CObs o) => o.TargetIsBoss ? float.MaxValue : _p.FightLeash;

    private CState Decide(in CObs o, float dist, float now) {
        DesireReason = "";
        // Recover runs for a fixed time
        if (State == CState.Recover && now < _recoverUntil) { DesireReason = "recovering"; return CState.Recover; }
        if (State == CState.Recover) { DesireReason = "recover done"; }

        // threat
        if (o.ThreatNear) {
            if (_threatSince < 0) _threatSince = now;
        } else _threatSince = -1f;
        if (State == CState.Evade && now >= _evadeUntil && _evadeCool < _evadeUntil) _evadeCool = now + Rand(1.5f, 2.5f);
        if (State == CState.Evade && now < _evadeUntil) { DesireReason = "evading"; return CState.Evade; }
        // after an evade the next one waits a moment (the boss' body or a long attack is "near" for seconds: flipping Evade/Engage twice a second looked like a twitch), unless the threat is on top of us
        var imminent = Math.Abs(o.ThreatDx) < 1.3f && Math.Abs(o.ThreatDy) < 1.5f;
        if (o.ThreatNear && _threatSince >= 0 && now - _threatSince >= 0.05f && State != CState.Heal && (now >= _evadeCool || imminent)) {
            _evadeUntil = now + Rand(0.35f, 0.6f);
            DesireReason = "incoming attack";
            return CState.Evade;
        }

        // heal
        if (State == CState.Heal) {
            if (now < _healUntil && o.Health <= _healStartHealth && now - _lastHit > 0.3f && !o.ThreatNear) { DesireReason = "healing"; return CState.Heal; }
            _healCool = now + (o.Health > _healStartHealth ? 0.5f : 2.5f);
        }

        if (CanHeal(o, now)) { DesireReason = "low health, safe"; return CState.Heal; }

        // combat
        var combat = o.HasTarget && now >= _targetIgnoreUntil;
        if (combat) {
            var leash = Leash(o);
            var hostFar = dist > leash;
            if (hostFar) { if (_leashOutSince < 0) _leashOutSince = now; } else _leashOutSince = -1f;
            var hostLeaving = !o.TargetIsBoss && Motion.Travelling && dist > _followStart;
            if (_leashOutSince >= 0 && now - _leashOutSince > _p.LeashSeconds) {
                _targetIgnoreUntil = now + 6f; _leashOutSince = -1f; combat = false; DesireReason = "leash passed";
            } else if (hostLeaving) {
                _targetIgnoreUntil = now + 4f; combat = false; DesireReason = "host travels on";
            } else if (hostFar && State is not (CState.Engage or CState.Attack)) {
                combat = false; // do not start a fight beyond the leash
            }
        } else _leashOutSince = -1f;

        if (combat) {
            var inReach = InReach(o, State == CState.Attack ? 1.3f : 1f);
            DesireReason = inReach ? "enemy in reach" : "enemy near";
            if (State == CState.Attack && !inReach) { DesireReason = "enemy out of reach"; }
            return inReach ? CState.Attack : CState.Engage;
        }

        // travel
        var dwellOk = true;
        if (State == CState.Follow) {
            if (dist > _followStop) { DesireReason = "following"; return CState.Follow; }
            DesireReason = "reached host";
        } else {
            var start = Motion.Travelling && dist > _followStart;
            var hard = dist > HardLeash();
            if (hard) { if (_hardLeashSince < 0) _hardLeashSince = now; } else _hardLeashSince = -1f;
            if (start) { DesireReason = "host travelling"; return CState.Follow; }
            if (hard && now - _hardLeashSince > 2f) { DesireReason = "too far from host"; return CState.Follow; }
        }

        _ = dwellOk;
        // wander
        if (_p.Wander && Motion.IdleSeconds >= WanderDelay() && !Motion.Travelling && dist <= HardLeash()) {
            DesireReason = "host idle";
            return CState.Wander;
        }

        if (State == CState.Wander && _p.Wander && !Motion.Travelling && dist <= HardLeash() && Motion.IdleSeconds >= 1f) return CState.Wander;
        DesireReason = "settled";
        return CState.Idle;
    }

    private float _wanderDelay = -1f;
    private float WanderDelay() {
        if (_wanderDelay < 0) _wanderDelay = Rand(2.5f, 5.5f);
        return _wanderDelay;
    }

    private float HardLeash() => _p.WanderRadius * 1.5f + 3f;

    private bool InReach(in CObs o, float slack) {
        if (!o.HasTarget) return false;
        var above = o.TY - o.Y > 0.8f;
        var below = o.TY - o.Y < -0.8f;
        if (above && o.TGapX <= 1.2f * slack && o.TGapY <= _p.NailReachY * slack && !o.InteractNear) return true;
        if (below && !o.OnGround && o.TGapX <= 1.2f * slack && o.TGapY <= _p.NailReachY * slack) return true;
        return o.TGapX <= _p.NailReachX * slack && o.TGapY <= _p.SideReachY * slack;
    }

    private bool CanHeal(in CObs o, float now) {
        if (o.Health <= 0 || o.Health >= o.MaxHealth || !o.CanBind || !o.OnGround || o.ThreatNear) return false;
        if (now < _healCool || now - _lastHit < 1.0f) return false;
        if (o.HasTarget && o.TGapX < 5f) return false;
        if (o.HasTarget) {
            var frac = 0.7f - 0.4f * _p.Aggressiveness;
            if (o.Health > Math.Max(1, (int) Math.Ceiling(o.MaxHealth * frac))) return false;
        }

        return true;
    }

    private void TrackHealth(in CObs o, float now) {
        if (_lastHealth >= 0 && o.Health < _lastHealth && !o.Dead) {
            HitsTaken++;
            _lastHit = now;
            _backoffUntil = now + Rand(0.35f, 0.7f);
        }

        _lastHealth = o.Health;
        if (o.HasTarget) {
            if (_lastTHp >= 0 && o.THp < _lastTHp && o.THp >= 0) HitsDealt++;
            _lastTHp = o.THp;
        } else _lastTHp = -1;
    }

    // Host gone: take its exit, wait, or teleport ---------------------------------------------------------------

    private void HostGone(in CObs o, CompanionIntent i) {
        var now = o.Now;
        if (_hostGoneAt < 0) { _hostGoneAt = now; _exitWalkStart = -1f; }
        var gone = now - _hostGoneAt;
        if (o.ExitKnown && gone >= _p.ExitDelay) {
            if (State == CState.Recover && now < _recoverUntil) { ActRecover(o, i, now); return; }
            Enter(CState.ChangeScene, "host left, taking its exit", now);
            if (_exitWalkStart < 0) { _exitWalkStart = now; ExitsTaken++; _bestMeasure = float.MaxValue; _lastProgress = now; }
            // first follow the host's recorded path to where it vanished (ledges, jumps), then walk straight through the gate
            var hdx = o.HostX - o.X;
            var hdy = o.HostY - o.Y;
            var atGate = Math.Abs(o.ExitX - o.X) < 5f && Math.Abs(o.ExitY - o.Y) < 3.5f;
            if (!atGate && (Math.Abs(hdx) > 2.5f || Math.Abs(hdy) > 2.5f)) ActFollow(o, i, (float) Math.Sqrt(hdx * hdx + hdy * hdy), now);
            else WalkTo(o, i, o.ExitX, o.ExitY, 0.5f, true, true);
            if (now - _exitWalkStart > _p.ExitWalkTimeout) {
                i.LoadExit = true;
                ExitLoads++;
                _exitWalkStart = now + 20f; // do not ask again soon
                i.Reason = "exit walk failed: scene load with the gate";
            }

            return;
        }

        var wait = o.ExitKnown ? _p.ExitDelay + 12f : _p.UnknownExitSeconds;
        if (gone >= wait && _p.Teleport && now - _tpCool > 12f) {
            _tpCool = now;
            Teleports++;
            i.Teleport = TeleportKind.CrossScene;
            i.Reason = "host in another scene";
        }

        Enter(CState.Idle, o.ExitKnown ? "waiting before leaving" : "waiting for host", now);
        ReleaseAll();
    }

    // Per-state action ---------------------------------------------------------------------------------------------

    private void Act(in CObs o, CompanionIntent i, float dist, float now) {
        switch (State) {
            case CState.Idle:
                ReleaseAll();
                _farSince = -1f;
                break;
            case CState.Follow:
                ActFollow(o, i, dist, now);
                break;
            case CState.Wander:
                ActWander(o, i, now);
                break;
            case CState.Engage:
                ActEngage(o, i, now);
                break;
            case CState.Attack:
                ActAttack(o, i, now);
                break;
            case CState.Evade:
                ActEvade(o, i, now);
                break;
            case CState.Heal:
                _moveDir = 0;
                i.Cast = true;
                break;
            case CState.Recover:
                ActRecover(o, i, now);
                break;
        }
    }

    private void Progress(in CObs o, float measure, float now, bool counting = true) {
        if (!counting) { _lastProgress = now; return; }
        var pc = _wp.ProgressCount;
        if (measure < _bestMeasure - 0.3f || pc != _lastProgressCount) { _bestMeasure = Math.Min(_bestMeasure, measure); _lastProgress = now; }
        _lastProgressCount = pc;
    }

    private void ActFollow(in CObs o, CompanionIntent i, float dist, float now) {
        // far away for long: teleport fallback (only here: wandering / fighting inside the leash never gets here)
        if (dist > _p.TeleportDist) { if (_farSince < 0) _farSince = now; } else _farSince = -1f;
        if (_farSince >= 0 && now - _farSince > _p.TeleportAfter) { TryTeleport(i, now, "too far from host", false); return; }

        if (now >= _wpAt) {
            _wpAt = now + 0.15f;
            var fo = new FollowObs {
                Now = now, X = o.X, Y = o.Y, Vy = o.Vy, OnGround = o.OnGround, OnWall = o.OnWall, HostX = o.HostX, HostY = o.HostY,
                MaxJump = o.MaxJump, JumpHold = o.JumpHold, HasDouble = o.HasDouble, HasWall = o.HasWall, HasDash = o.HasDash, DirectClear = o.HostDirectClear
            };
            _wpCur = _wp.Next(fo);
        }

        var w = _wpCur;
        if (w.Teleport) { _wpCur = default; TryTeleport(i, now, "trail segment failed: " + w.Reason, true); return; }
        var tx = w.Valid ? w.X : o.HostX;
        var ty = w.Valid ? w.Y : o.HostY;
        if (w.JumpNow && o.OnGround) {
            _wpCur.JumpNow = false;
            _jump.Tap(now, Math.Max(0.08f, w.JumpHold), 0.08f);
        }

        if (w.AirSteer) {
            SteerAir(o, tx, i);
            if (w.WallJump) { _wpCur.WallJump = false; _jump.Tap(now, o.JumpHold, 0.08f); }
        } else {
            WalkTo(o, i, tx, ty, w.Direct ? Math.Max(0.6f, _followStop * 0.6f) : 0.6f, w.Direct, true);
        }

        if (!o.OnGround && w.AirSteer) _lastProgress = now;
        Progress(o, dist, now);
        if (now - _lastProgress > _p.StuckSeconds && o.OnGround) EnterRecover(o, now);
    }

    private void EnterRecover(in CObs o, float now) {
        _wp.ReportStuck(now);
        StuckRecoveries++;
        _recoverStreak++;
        _recoverStart = now;
        _recoverUntil = now + Rand(0.9f, 1.4f);
        _wpAt = -1f;
        Enter(CState.Recover, "stuck", now);
    }

    private void ActRecover(in CObs o, CompanionIntent i, float now) {
        var dx = o.HostX - o.X;
        var t = now - _recoverStart;
        // alternate: jump toward the host, then back off, then dash if possible
        var dir = t < 0.45f ? Math.Sign(dx) : -Math.Sign(dx);
        if (dir == 0) dir = 1;
        if (dir > 0) i.Right = true; else i.Left = true;
        if (o.OnGround && _jump.Ready(now)) _jump.Tap(now, o.JumpHold, 0.1f);
        if (_recoverStreak >= 3 && _p.Teleport) {
            _recoverStreak = 0;
            TryTeleport(i, now, "stuck repeatedly", false);
        }
    }

    private void TryTeleport(CompanionIntent i, float now, string reason, bool trail) {
        if (!_p.Teleport || now - _tpCool < 5f) { _lastProgress = now; return; }
        _tpCool = now;
        Teleports++;
        if (trail) TrailTeleports++;
        i.Teleport = TeleportKind.SameScene;
        i.Reason = reason;
        _farSince = -1f;
        _recoverStreak = 0;
    }

    private void ActWander(in CObs o, CompanionIntent i, float now) {
        if (_pauseUntil > now) { _moveDir = 0; return; }
        if (!_haveSpot) {
            if (now < _nextWanderPick) return;
            if (_spots != null && _spots.TryPick(o.HostX, o.HostY, _p.WanderRadius, _rng, out _spotX, out _spotY)) {
                _haveSpot = true;
                _bestMeasure = float.MaxValue;
                _lastProgress = now;
                // sometimes look around first
                if (_rng.NextDouble() < 0.3) { _pauseUntil = now + Rand(0.6f, 1.5f); return; }
            } else { _nextWanderPick = now + 1.5f; return; }
        }

        var dx = _spotX - o.X;
        if (Math.Abs(dx) < 0.7f && Math.Abs(_spotY - o.Y) < 2f) {
            _haveSpot = false;
            _pauseUntil = now + Rand(1.2f, 4.5f);
            _nextWanderPick = _pauseUntil;
            // turn around now and then
            if (_rng.NextDouble() < 0.4) { if (dx > 0) i.Left = true; else i.Right = true; }
            _moveDir = 0;
            return;
        }

        var dir = Math.Sign(dx);
        var gap = dir > 0 ? o.GapRight : o.GapLeft;
        if (o.OnGround && gap) { _haveSpot = false; _pauseUntil = now + 0.8f; _moveDir = 0; return; } // never step into gaps while strolling
        WalkTo(o, i, _spotX, _spotY, 0.6f, false, false);
        Progress(o, Math.Abs(dx), now);
        if (now - _lastProgress > 2.5f) { _haveSpot = false; _pauseUntil = now + 1f; _lastProgress = now; }
    }

    private void ActEngage(in CObs o, CompanionIntent i, float now) {
        if (!o.HasTarget) return;
        if (now < _backoffUntil) { BackOff(o, i); return; }
        if (now < _reposUntil) {
            // step to the other side / away between attacks
            if (_reposDir > 0) i.Right = true; else i.Left = true;
            return;
        }

        // the side of the enemy the host is not on
        var hostSide = Math.Sign(o.HostX - o.TX);
        var side = hostSide == 0 ? 1 : -hostSide;
        var stand = o.TX + side * Math.Max(1.6f, _p.NailReachX * 0.7f + (o.TGapX > 0 ? 0 : 0));
        // targets above: get under them
        var tx = o.TY - o.Y > 2f ? o.TX : stand;
        WalkTo(o, i, tx, o.TY, 0.7f, true, true);
        Progress(o, Math.Abs(tx - o.X) + Math.Abs(o.TY - o.Y), now);
        if (now - _lastProgress > _p.StuckSeconds + 1f) {
            // no way to the enemy (ledge, wall, other floor): ignore it for a while, longer each time, so Engage/Wander do not flip every few seconds
            IgnoreTarget(now);
            _lastProgress = now;
        }
    }

    private void IgnoreTarget(float now) {
        if (now - _lastIgnoreAt > 40f) _ignoreStreak = 0;
        _targetIgnoreUntil = now + _p.UnreachableIgnore * (1f + Math.Min(_ignoreStreak, 2));
        _ignoreStreak++;
        _lastIgnoreAt = now;
        Ignores++;
    }

    private void BackOff(in CObs o, CompanionIntent i) {
        var away = o.X >= o.TX ? 1 : -1;
        if (away > 0) i.Right = true; else i.Left = true;
    }

    private void ActAttack(in CObs o, CompanionIntent i, float now) {
        if (!o.HasTarget) return;
        if (now < _backoffUntil) { BackOff(o, i); _firstSwingAt = -1f; return; }
        if (now < _reposUntil) { if (_reposDir > 0) i.Right = true; else i.Left = true; return; }
        var dir = o.TX >= o.X ? 1 : -1;
        var above = o.TY - o.Y > 0.8f && o.TGapX <= 1.2f;
        var below = o.TY - o.Y < -0.8f && !o.OnGround && o.TGapX <= 1.2f;
        var facingOk = (dir > 0) == o.FacingRight;
        if (!facingOk && !above && !below) {
            // turn towards the enemy with a short step
            if (dir > 0) i.Right = true; else i.Left = true;
            return;
        }

        if (_firstSwingAt < 0) { _firstSwingAt = now + React(); _nextSwing = Math.Max(_nextSwing, _firstSwingAt); }
        if (above) i.Up = true;
        if (below) i.Down = true;
        var interval = (0.62f - 0.28f * _p.Aggressiveness) * Rand(0.85f, 1.3f);
        if (now >= _nextSwing && _attack.Tap(now, 0.07f, 0.05f)) {
            Swings++;
            _nextSwing = now + interval;
            _swingsSinceRepos++;
            if (_swingsSinceRepos >= _swingsBeforeRepos) {
                _swingsSinceRepos = 0;
                _swingsBeforeRepos = _rng.Next(2, 5);
                if (_rng.NextDouble() < 0.5) {
                    _reposUntil = now + Rand(0.35f, 0.8f) + interval;
                    _reposDir = _rng.NextDouble() < 0.5 ? -dir : dir; // away from or past the enemy
                    if (_reposDir == dir && o.TGapX < 1.5f) _reposDir = -dir;
                }
            }
        }
    }

    private void ActEvade(in CObs o, CompanionIntent i, float now) {
        var away = o.ThreatDx > 0 ? -1 : 1;
        if (Math.Abs(o.ThreatDx) < 0.1f) away = o.FacingRight ? -1 : 1;
        if (away > 0) i.Right = true; else i.Left = true;
        if (o.OnGround && Math.Abs(o.ThreatDx) < 2.2f && _jump.Ready(now) && o.ThreatDy < 0.5f) _jump.Tap(now, o.JumpHold * 0.7f, 0.1f);
        if (o.HasDash && Math.Abs(o.ThreatDx) < 3.5f && now - _lastDash > 1.2f && _dash.Tap(now, 0.06f, 0.2f)) _lastDash = now;
    }

    // Walking ------------------------------------------------------------------------------------------------------------

    private void WalkTo(in CObs o, CompanionIntent i, float tx, float ty, float tol, bool jumpGaps, bool dashOk) {
        var now = o.Now;
        var dx = tx - o.X;
        var adx = Math.Abs(dx);
        if (_moveDir != 0 && adx < tol * 0.7f) _moveDir = 0;
        else if (_moveDir == 0 && adx > tol) _moveDir = Math.Sign(dx);
        else if (_moveDir != 0 && Math.Sign(dx) != _moveDir && adx > tol) _moveDir = Math.Sign(dx);
        if (_moveDir > 0) i.Right = true;
        else if (_moveDir < 0) i.Left = true;
        if (_moveDir != 0 && o.OnGround) {
            var wall = _moveDir > 0 ? o.WallRight : o.WallLeft;
            var gap = _moveDir > 0 ? o.GapRight : o.GapLeft;
            var above = ty - o.Y > 1.6f && adx < 3f;
            if ((wall || (gap && jumpGaps && adx > 1.5f) || above) && _jump.Ready(now)) _jump.Tap(now, o.JumpHold > 0 ? o.JumpHold : 0.35f, 0.08f);
        } else if (!o.OnGround && o.HasDouble && !_doubleUsed && _airSince >= 0 && now - _airSince > 0.3f && o.Vy < 0.5f && ty - o.Y > 0.8f && _jump.Ready(now)) {
            _doubleUsed = true;
            _jump.Tap(now, 0.2f, 0.1f);
        }

        if (dashOk && o.HasDash && _moveDir != 0 && o.OnGround && adx > _p.DashDist && now - _lastDash > Rand(1.1f, 1.6f) && _dash.Tap(now, 0.06f, 0.1f)) _lastDash = now;
    }

    private void SteerAir(in CObs o, float tx, CompanionIntent i) {
        var dx = tx - o.X;
        if (dx > 0.4f) i.Right = true;
        else if (dx < -0.4f) i.Left = true;
    }

    private void ReleaseAll(bool keepBind = false) {
        _jump.Release(); _dash.Release(); _attack.Release();
        if (!keepBind) _bind.Release();
        _moveDir = 0;
    }

    /// <summary>Merge the button timers into the held states.</summary>
    private void Apply(CompanionIntent i) {
        // timers are evaluated against the clock of the last observation
        i.Jump = _jump.Held(_now);
        i.Dash = _dash.Held(_now);
        i.Attack = _attack.Held(_now);
        // never hold both directions
        if (i.Left && i.Right) i.Left = i.Right = false;
    }

    private float _now;
    private float _arrivalUntil;
}
