using System;
using System.Collections.Generic;
using GlobalEnums;
using InControl;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Game;
using SSMPTestHarness.Shared;
using SSMPTestHarness.Ssmp;
using UnityEngine;
using GM = GameManager;

namespace SSMPTestHarness.Companion;

/// <summary>
/// The AI companion, run from the plugin's Update: senses the game (remote player from SSMP, enemies, incoming attacks, terrain probes),
/// asks the pure <see cref="CompanionBrain"/> what to press and injects exactly those buttons through <see cref="InputInjector"/>
/// (real walking, jumping, dashing, nail attacks, binding). Damage therefore comes from real hits and SSMP's normal sync runs.
/// Scans (scene-wide searches) run at intervals; the per-frame path allocates nothing. Every held input is released on stop,
/// exception, death, pause, menu or loss of control (the brain releases on the latter; Stop clears all).
/// </summary>
internal sealed class CompanionController : ISpotPicker {
    private readonly HarnessPlugin _plugin;

    // options / run state
    private bool _active;
    private CompanionParams _params = new();
    private string? _playerName;
    private bool _godOwned;
    private CompanionBrain? _brain;
    private HostTrail _trail = new();
    private TrailFollower? _follower;
    private readonly CompanionIntent _intent = new();
    private CObs _obs;
    private float _startedAt;
    private string _statusLine = "";
    private string? _stopReason;

    // cached actions
    private PlayerAction? _aLeft, _aRight, _aUp, _aDown, _aJump, _aDash, _aAttack, _aCast;

    // scene / hero
    private string? _scene;
    private Collider2D? _heroCol;
    private float _feetOff = 1.3f;
    private ContactFilter2D _filter;
    private readonly RaycastHit2D[] _hits = new RaycastHit2D[8];
    private JumpPhysics _jp;
    private float _jpAt = -100f;

    // host
    private SsmpBridge.RemoteInfo _remote;
    private bool _haveRemote;
    private bool _hostPresent, _prevHostPresent;
    private Vector2 _hostPos, _lastHostPos;
    private float _remoteAt = -100f;
    private bool _directClear;
    private float _directAt = -100f;
    private bool _exitKnown;
    private float _exitX, _exitY;
    private string? _exitScene, _exitGate;
    private readonly List<Bounds> _gateBounds = new();
    private float _gateAt = -100f;

    // enemies / threats
    private Dictionary<GameObject, (ushort id, string role, string type)> _entityMap = new();
    private float _entityAt = -100f, _targetAt = -100f, _threatAt = -100f, _interactAt = -100f;
    private HealthManager? _target;
    private Collider2D? _targetCol;
    private bool _targetBoss;
    private bool _threat;
    private float _threatDx, _threatDy;
    private bool _interactNear;
    private bool _sceneHost;

    // guards / events
    private float _guardAt = -100f, _statsAt, _lineAt;
    private bool _ssmpConnected;
    private readonly EventGate<JObject> _stateGate = new() { MinInterval = 0.5f };
    private readonly EventGate<JObject> _tpGate = new() { MinInterval = 1f };
    private readonly EventGate<JObject> _weakGate = new() { MinInterval = 1f };
    private readonly EventGate<JObject> _stuckGate = new() { MinInterval = 1f };
    public int WeakSpots, TeleportNoSpot, TpCommands;
    private readonly List<JObject> _weakList = new();

    public CompanionController(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public bool Active => _active;
    public string StatusLine => _active ? _statusLine : "";

    // Start / stop ---------------------------------------------------------------------------------------------------

    public JObject Start(JObject opts) {
        if (_active) throw new HarnessException("already_running", "The companion is already running (companion/stop first)");
        var s = _plugin.Settings;
        if (InputInjector.PatchError != null) throw new HarnessException("input_unavailable", "Input patch failed: " + InputInjector.PatchError);
        if (!_plugin.Ssmp.Present) throw new HarnessException("no_ssmp", "SSMP is not present");
        if (HeroController.UnsafeInstance == null) throw new HarnessException("not_in_game", "No hero (load a multiplayer save and join a session first)");
        var info = _plugin.Ssmp.SaveInfo();
        if (!SaveGuard.IsMultiplayerActive(info)) {
            throw new HarnessException(SaveGuard.Code, "The companion needs SSMP's multiplayer save folder (it never plays on single-player saves)", info);
        }

        if (!_plugin.Ssmp.IsConnected()) throw new HarnessException("not_connected", "Not connected to an SSMP session");
        var agg = opts["aggressiveness"] is { } a ? ParseAggressiveness(a) : s.CompanionAggressiveness.Value;
        _params = new CompanionParams {
            Aggressiveness = Mathf.Clamp01(agg),
            Teleport = (bool?) opts["teleport"] ?? s.CompanionTeleport.Value,
            Wander = (bool?) opts["wander"] ?? s.CompanionWander.Value,
            WanderRadius = Mathf.Clamp((float?) opts["wanderRadius"] ?? s.CompanionWanderRadius.Value, 3f, 30f),
            Leash = Mathf.Max(0f, (float?) opts["leash"] ?? s.CompanionLeash.Value)
        };
        if (_params.Teleport && !s.AllowCheats.Value) _params.Teleport = false; // teleporting is a cheat-type command
        _playerName = (string?) opts["player"] ?? (string.IsNullOrWhiteSpace(s.CompanionPlayer.Value) ? null : s.CompanionPlayer.Value);
        var invuln = (bool?) opts["invulnerable"] ?? s.CompanionInvulnerable.Value;

        _aLeft = InputInjector.Resolve("Left"); _aRight = InputInjector.Resolve("Right"); _aUp = InputInjector.Resolve("Up"); _aDown = InputInjector.Resolve("Down");
        _aJump = InputInjector.Resolve("Jump"); _aDash = InputInjector.Resolve("Dash"); _aAttack = InputInjector.Resolve("Attack"); _aCast = InputInjector.Resolve("Cast");
        _filter = SceneMapCommands.SolidFilter();

        _trail = new HostTrail();
        _follower = new TrailFollower(_trail, (x, y) => WalkableFromHero(x, y));
        _follower.SegmentFailed += OnSegmentFailed;
        _brain = new CompanionBrain(_params, _follower, new System.Random(), this);
        _brain.StateChanged += OnStateChanged;
        _scene = null;
        _target = null;
        _hostPresent = _prevHostPresent = false;
        _exitKnown = false;
        _heroCol = null;
        WeakSpots = TeleportNoSpot = TpCommands = 0;
        _weakList.Clear();
        _stopReason = null;
        _startedAt = Time.realtimeSinceStartup;
        _statsAt = _startedAt + 10f;
        if (invuln && !GodMode.On) { GodMode.Set(true); _godOwned = true; }
        _active = true;
        _statusLine = "Companion: starting";
        _plugin.Overlay?.Touch();
        _plugin.Events.AddState("companion.started", new JObject {
            ["player"] = _playerName, ["aggressiveness"] = _params.Aggressiveness, ["teleport"] = _params.Teleport, ["wander"] = _params.Wander,
            ["wanderRadius"] = _params.WanderRadius, ["leash"] = _params.FightLeash, ["invulnerable"] = invuln
        });
        _plugin.Log.LogInfo($"Companion started (player={_playerName ?? "auto"}, aggressiveness={_params.Aggressiveness:0.00}, teleport={_params.Teleport}, wander={_params.Wander})");
        return Status();
    }

    private static float ParseAggressiveness(JToken t) {
        if (t.Type == JTokenType.String) {
            switch (t.ToString().ToLowerInvariant()) {
                case "low": case "careful": return 0.2f;
                case "mid": case "medium": case "normal": return 0.5f;
                case "high": case "reckless": return 0.9f;
            }
        }

        return t.Value<float>();
    }

    public JObject Stop(string reason) {
        var was = _active;
        _active = false;
        if (_gateBlockOwned) { try { TransitionPoint.IsTransitionBlocked = false; } catch { /* best effort */ } _gateBlockOwned = false; }
        try {
            InputInjector.ClearOwned();
        } catch (Exception e) {
            _plugin.Log.LogWarning("Companion: clearing inputs failed: " + e.Message);
        }

        if (_godOwned) {
            try { GodMode.Set(false); } catch { /* best effort */ }
            _godOwned = false;
        }

        _stopReason = reason;
        if (was) {
            FlushGates(true);
            _plugin.Events.AddState("companion.stopped", Counters(new JObject { ["reason"] = reason }));
            _plugin.Log.LogInfo("Companion stopped: " + reason);
            _plugin.Overlay?.Touch();
        }

        return Status();
    }

    public JObject Counters(JObject? into = null) {
        var o = into ?? new JObject();
        if (_brain == null) return o;
        o["hitsTaken"] = _brain.HitsTaken;
        o["hitsDealt"] = _brain.HitsDealt;
        o["swings"] = _brain.Swings;
        o["deaths"] = _brain.Deaths;
        o["teleports"] = _brain.Teleports;
        o["trailTeleports"] = _brain.TrailTeleports;
        o["teleportNoSpot"] = TeleportNoSpot;
        o["tpCommands"] = TpCommands;
        o["stuckRecoveries"] = _brain.StuckRecoveries;
        o["exitsTaken"] = _brain.ExitsTaken;
        o["exitLoads"] = _brain.ExitLoads;
        o["weakSpots"] = WeakSpots;
        return o;
    }

    public JObject Status() {
        var o = new JObject {
            ["active"] = _active, ["state"] = _brain?.State.ToString(), ["reason"] = _brain?.StateReason, ["stoppedBecause"] = _stopReason,
            ["player"] = _haveRemote ? _remote.Name : _playerName, ["hostPresent"] = _hostPresent,
            ["target"] = _target != null ? _target.gameObject.name : null, ["hostTravelling"] = _brain?.Motion.Travelling,
            ["hostIdleSeconds"] = _brain != null ? Math.Round(_brain.Motion.IdleSeconds, 1) : null,
            ["awaitPresses"] = _brain?.Await.Presses, ["awaitBlockedBy"] = _brain?.AwaitBlockedBy, ["dead"] = _obs.Dead, ["locked"] = _obs.Locked, ["interactNear"] = _obs.InteractNear, ["lockedSeconds"] = _brain != null ? Math.Round(_brain.Await.LockedFor(Time.realtimeSinceStartup), 1) : null,
            ["gameState"] = GM.UnsafeInstance?.GameState.ToString(), ["fader"] = GameCommands.FaderInfo(), ["blackFixes"] = _black.Fixes, ["trailPoints"] = _trail.Count, ["line"] = _statusLine,
            ["uptimeSeconds"] = _active ? Math.Round(Time.realtimeSinceStartup - _startedAt, 1) : null,
            ["options"] = new JObject {
                ["aggressiveness"] = _params.Aggressiveness, ["teleport"] = _params.Teleport, ["wander"] = _params.Wander,
                ["wanderRadius"] = _params.WanderRadius, ["leash"] = _params.FightLeash
            }
        };
        Counters(o);
        o["weakSpotList"] = new JArray(_weakList);
        return o;
    }

    // Events ---------------------------------------------------------------------------------------------------------------

    private void OnStateChanged(CState from, CState to, string reason) {
        var o = new JObject { ["from"] = from.ToString(), ["to"] = to.ToString(), ["reason"] = reason, ["scene"] = _scene };
        if (_stateGate.Offer(Time.realtimeSinceStartup, o, out var emit) && emit != null) _plugin.Events.AddState("companion.state", emit);
        _lineAt = 0f;
    }

    private void OnSegmentFailed(long seg, float x, float y, string reason) {
        WeakSpots++;
        var o = new JObject { ["scene"] = _scene, ["x"] = Math.Round(x, 2), ["y"] = Math.Round(y, 2), ["reason"] = reason };
        if (_weakList.Count < 30) _weakList.Add(o);
        if (_weakGate.Offer(Time.realtimeSinceStartup, o, out var emit) && emit != null) _plugin.Events.AddState("companion.weak_spot", emit);
    }

    private void FlushGates(bool force) {
        var now = Time.realtimeSinceStartup;
        void Poll(EventGate<JObject> g, string name) {
            if (g.Poll(force ? now + 10f : now, out var e) && e != null) _plugin.Events.AddState(name, e);
        }

        Poll(_stateGate, "companion.state");
        Poll(_tpGate, "companion.teleport");
        Poll(_weakGate, "companion.weak_spot");
        Poll(_stuckGate, "companion.stuck");
    }

    // Per-frame tick ---------------------------------------------------------------------------------------------------------

    public void Tick() {
        if (!_active) return;
        try {
            TickInner();
        } catch (Exception e) {
            _plugin.Log.LogError("Companion error, stopping: " + e);
            Stop("exception: " + e.Message);
        }
    }

    private void TickInner() {
        var now = Time.realtimeSinceStartup;
        var gm = GM.UnsafeInstance;
        var hc = HeroController.UnsafeInstance;
        var pd = PlayerData.instance;
        if (gm == null || hc == null || pd == null || hc.cState == null) {
            InputInjector.ClearOwned();
            return;
        }

        // guards: never on single-player saves, SSMP connection
        if (now - _guardAt > 1f) {
            _guardAt = now;
            if (!SaveGuard.IsMultiplayerActive(_plugin.Ssmp.SaveInfo())) { Stop("single-player save folder active"); return; }
            try { _ssmpConnected = _plugin.Ssmp.IsConnected(); } catch (HarnessException) { _ssmpConnected = false; }
            try { _sceneHost = _plugin.Ssmp.IsSceneHost() == true; } catch (HarnessException) { _sceneHost = false; }
        }

        var scene = GameCommands.CurrentScene();
        if (scene != _scene) OnSceneChanged(scene, now);

        var transitioning = gm.IsInSceneTransition || hc.cState.transitioning || hc.cState.hazardRespawning || !gm.HasFinishedEnteringScene ||
                            hc.transitionState != HeroTransitionState.WAITING_TO_TRANSITION;
        var paused = gm.isPaused || gm.GameState == GameState.PAUSED;
        var playing = gm.GameState == GameState.PLAYING && _ssmpConnected;

        if (_heroCol == null) {
            _heroCol = hc.GetComponent<Collider2D>();
            if (_heroCol != null) _feetOff = hc.transform.position.y - _heroCol.bounds.min.y;
        }

        if (now - _jpAt > 2f) { _jpAt = now; _jp = NavigationCommands.Physics(hc); }

        // host ----------------------------------------------------------------------------------------------------------
        if (now - _remoteAt >= 0.2f) {
            _remoteAt = now;
            try {
                _haveRemote = _plugin.Ssmp.TryFindRemote(_playerName, out _remote);
            } catch (HarnessException) {
                _haveRemote = false;
            }
        }

        var hostObj = _haveRemote ? _remote.Obj : null;
        _hostPresent = _haveRemote && _remote.InScene && hostObj != null && hostObj.activeInHierarchy;
        var heroPos = (Vector2) hc.transform.position;
        if (_hostPresent) {
            _hostPos = hostObj!.transform.position;
            _lastHostPos = _hostPos;
            _exitKnown = false;
            if (!transitioning) {
                if (!_trail.Add(now, _hostPos.x, _hostPos.y)) {
                    _follower!.Reset();
                    _brain!.Motion.Reset();
                }
            }
        } else if (_prevHostPresent && !transitioning && playing) {
            DetermineExit(hc);
        }

        _prevHostPresent = _hostPresent;

        // scans at intervals ----------------------------------------------------------------------------------------------
        if (playing && !transitioning) {
            if (now - _directAt >= 0.2f) {
                _directAt = now;
                _directClear = (_hostPresent || _exitKnown) && WalkableFromHero(_hostPos.x, _hostPos.y);
            }

            if (now - _targetAt >= 0.4f) { _targetAt = now; ScanTargets(hc, heroPos); }
            if (now - _threatAt >= 0.2f) { _threatAt = now; ScanThreats(heroPos); }
            if (now - _interactAt >= 0.5f) { _interactAt = now; ScanInteract(heroPos); }
        }

        FillObs(gm, hc, pd, now, playing, paused, transitioning, heroPos);
        UpdateGateGuard(now, hc, transitioning);
        CheckBlackScreen(now, gm, playing && !paused && !transitioning && _obs.Controllable && !_obs.Dead);
        _brain!.Tick(_obs, _intent);
        ApplyIntent(hc, gm);
        FlushGates(false);

        if (now >= _lineAt) {
            _lineAt = now + 1f;
            var b = _brain;
            _statusLine = $"Companion: {b.State}{(string.IsNullOrEmpty(b.StateReason) ? "" : " (" + b.StateReason + ")")}  hits {b.HitsDealt}/{b.HitsTaken}  deaths {b.Deaths}  tp {b.Teleports}";
            _plugin.Overlay?.Touch();
        }

        if (now >= _statsAt) {
            _statsAt = now + 10f;
            _plugin.Events.AddState("companion.stats", Counters(new JObject { ["state"] = _brain.State.ToString(), ["scene"] = _scene }));
        }
    }

    /// <summary>A fader left at black while the hero plays and is controllable: fade in and bring the HUD back (the companion's window must be watchable). Evidence in companion.black_screen events.</summary>
    private void CheckBlackScreen(float now, GM gm, bool shouldSee) {
        if (now - _blackAt < 0.5f) return;
        _blackAt = now;
        if (!_black.Update(now, shouldSee && GameCommands.FaderBlack(), shouldSee)) return;
        try {
            var info = GameCommands.FaderInfo();
            ScreenFaderUtils.Fade(Color.black, new Color(0f, 0f, 0f, 0f), 0.4f);
            GameCameras.SilentInstance?.HUDIn();
            _plugin.Events.AddState("companion.black_screen", new JObject { ["scene"] = _scene, ["before"] = info, ["fixes"] = _black.Fixes });
            _plugin.Log.LogWarning($"Companion: the screen stayed black while playing ({info}); faded in and asked for the HUD");
        } catch (Exception e) {
            _plugin.Log.LogWarning("Companion: black screen fix failed: " + e.Message);
        }
    }

    // Gate zones: after a /tp the hero stands where the host stood, which may be inside the trigger of the gate the host just came through; the game then takes the gate back at once.
    private int _gateEscape;
    private float _crossTpAt = -100f, _guardUntil = -1f;
    private bool _gateBlockOwned;
    private (float, float, float, float)[] _gateRects = new (float, float, float, float)[16];
    private int _gateRectCount;

    private void RefreshGateRects(bool force) {
        var now = Time.realtimeSinceStartup;
        if (!force && now - _gateAt < 3f) return;
        RefreshGates(force);
        _gateRectCount = 0;
        foreach (var b in _gateBounds) {
            if (_gateRectCount >= _gateRects.Length) break;
            _gateRects[_gateRectCount++] = (b.min.x, b.min.y, b.max.x, b.max.y);
        }
    }

    private bool InGateZone(float x, float y, float margin = 2.5f) {
        RefreshGateRects(false);
        return GateZone.EscapeDir(x, y, _gateRects, _gateRectCount, margin) != 0;
    }

    private void UpdateGateGuard(float now, HeroController hc, bool transitioning) {
        _gateEscape = 0;
        var arrival = now < _guardUntil;
        // from the /tp until the arrival in the new scene: the arrival spot can be inside the gate the host came through, and the game takes it on the first frame
        var pending = now - _crossTpAt < 20f && _tpScene == _scene;
        if (arrival && !transitioning) {
            RefreshGateRects(false);
            var p = hc.transform.position;
            _gateEscape = GateZone.EscapeDir(p.x, p.y, _gateRects, _gateRectCount, 1.5f);
            // walking out did not work in the s30 re-check (43 guard events at the same x): put the hero out of the zone, after a moment to settle
            if (_gateEscape != 0 && now - _guardStartedAt > 0.6f && !_gateMoved) {
                _gateMoved = true;
                MoveOutOfGate(hc, _gateEscape);
            }
        }

        // only this game process: while arriving inside a gate zone the game must not take the gate
        var want = pending || (arrival && _gateEscape != 0);
        if (want != _gateBlockOwned) {
            TransitionPoint.IsTransitionBlocked = want;
            _gateBlockOwned = want;
            if (want && !_gateLogged) {
                _gateLogged = true;
                _plugin.Events.AddState("companion.gate_guard", new JObject { ["scene"] = _scene, ["x"] = Math.Round(hc.transform.position.x, 2), ["y"] = Math.Round(hc.transform.position.y, 2), ["escapeDir"] = _gateEscape, ["pending"] = pending });
            }
        }
    }

    /// <summary>
    /// Walking into a gate trigger takes the gate. Only the state that follows the host out may do that; wandering, fighting, evading or
    /// following inside the room must stop at the edge of the zone (s30 re-check: it wandered back through the gate it had arrived by).
    /// </summary>
    private void KeepOutOfGates(HeroController hc, CompanionIntent i) {
        if (_brain == null || _brain.State == CState.ChangeScene || i.LoadExit || (!i.Left && !i.Right)) return;
        var p = hc.transform.position;
        RefreshGateRects(false);
        var escape = GateZone.EscapeDir(p.x, p.y, _gateRects, _gateRectCount, 2.5f);
        if (escape == 0) return;
        // escape = the direction away from the gate; input the other way walks into it
        if (escape > 0 && i.Left) i.Left = false;
        if (escape < 0 && i.Right) i.Right = false;
        if (i.Dash) i.Dash = false;
    }

    private string? _tpScene;
    private float _guardStartedAt;
    private bool _gateMoved, _gateLogged;

    private void MoveOutOfGate(HeroController hc, int dir) {
        var p = hc.transform.position;
        foreach (var d in new[] { 3f, 4.5f, 6f, 8f, 10f }) {
            var x = p.x + dir * d;
            var floor = SceneMapCommands.NearestFloor(x, p.y, 3f, 6f);
            if (floor == null) continue;
            var y = floor.Value + _feetOff + 0.05f;
            if (InGateZone(x, y) || GameCommands.HeroSpotProblem(hc, x, y) != null) continue;
            if (SceneMapCommands.Hazards(new Bounds(new Vector3(x, floor.Value + 1.2f, 0f), new Vector3(2.5f, 3.5f, 100f))).Count > 0) continue;
            GameCommands.SetHeroPosition(hc, x, y, true);
            _plugin.Events.AddState("companion.gate_moved_out", new JObject { ["scene"] = _scene, ["from"] = Math.Round(p.x, 2), ["to"] = Math.Round(x, 2) });
            return;
        }

        _plugin.Events.AddState("companion.gate_moved_out", new JObject { ["scene"] = _scene, ["from"] = Math.Round(p.x, 2), ["failed"] = "no safe spot" });
    }

    private float _blackAt;
    private readonly ScreenBlackWatch _black = new();

    private float _deadSince = -1f, _sceneChangedAt = -100f;

    private void OnSceneChanged(string scene, float now) {
        _scene = scene;
        _sceneChangedAt = now;
        _trail.Clear();
        _follower?.Reset();
        _brain?.NotifySceneChanged(now);
        _target = null;
        _targetCol = null;
        _exitKnown = false;
        _hostPresent = _prevHostPresent = false;
        _gateAt = -100f;
        if (now - _crossTpAt < 25f) { _guardUntil = now + 8f; _guardStartedAt = now; _gateMoved = false; _gateLogged = false; }
        _directClear = false;
        _entityAt = -100f;
    }

    private void FillObs(GM gm, HeroController hc, PlayerData pd, float now, bool playing, bool paused, bool transitioning, Vector2 heroPos) {
        ref var o = ref _obs;
        o.Now = now;
        o.InGame = playing;
        o.Paused = paused;
        o.Transitioning = transitioning;
        // The tutorial's locked respawn keeps cState.dead true until Bind is pressed (s30 re-check: 'Dead' for 52 s, Bind freed it). A death plus the
        // respawn transition takes a few seconds; dead for longer than that, settled in a scene and not transitioning = the game waits for input.
        if (!hc.cState.dead) _deadSince = -1f;
        else if (_deadSince < 0f) _deadSince = now;
        var waitsAfterDeath = hc.cState.dead && _deadSince >= 0f && now - _deadSince > 8f && now - _sceneChangedAt > 3f && !transitioning && !paused;
        o.Dead = hc.cState.dead && !waitsAfterDeath;
        o.AtBench = pd.atBench;
        var gs = gm.GameState;
        o.GateEscapeDir = _gateEscape;
        o.Locked = _ssmpConnected && (gs == GameState.PLAYING || gs == GameState.CUTSCENE) && !paused && !transitioning &&
                   (waitsAfterDeath || (!hc.cState.dead && (hc.controlReqlinquished || !hc.acceptingInput)));
        o.SilkForBind = pd.silk >= BindCost();
        o.StartScene = _scene == "Tut_01";
        o.Controllable = hc.acceptingInput && !hc.controlReqlinquished && !hc.cState.dead && !transitioning;
        o.X = heroPos.x; o.Y = heroPos.y;
        o.Vy = hc.Body != null ? hc.Body.linearVelocity.y : 0f;
        o.OnGround = hc.cState.onGround;
        o.OnWall = !hc.cState.onGround && (hc.cState.wallSliding || hc.cState.wallClinging || hc.cState.touchingWall);
        o.FacingRight = hc.cState.facingRight;
        o.Health = pd.health;
        o.MaxHealth = Math.Max(1, pd.CurrentMaxHealth);
        o.Silk = pd.silk;
        o.CanBind = pd.silk >= BindCost() && SafeCanBind(hc);
        o.HasDash = pd.hasDash; o.HasDouble = pd.hasDoubleJump; o.HasWall = pd.hasWalljump;
        o.JumpHold = _jp.Valid ? _jp.HoldSeconds : 0.35f;
        o.MaxJump = _jp.Valid ? _jp.MaxHeight : 4f;
        o.HostPresent = _hostPresent;
        o.HostX = _hostPos.x; o.HostY = _hostPos.y;
        o.HostDirectClear = _directClear;
        o.InteractNear = _interactNear;
        o.ThreatNear = _threat; o.ThreatDx = _threatDx; o.ThreatDy = _threatDy;
        o.ExitKnown = _exitKnown; o.ExitX = _exitX; o.ExitY = _exitY;
        ProbeAhead(ref o);
        FillTarget(ref o, heroPos);
    }

    private static float BindCost() {
        try { return SilkSpool.BindCost; } catch { return 9f; }
    }

    private static bool SafeCanBind(HeroController hc) {
        try { return hc.CanBind(); } catch { return false; }
    }

    private void FillTarget(ref CObs o, Vector2 heroPos) {
        o.HasTarget = false;
        if (_target == null || _targetCol == null) return;
        var hm = _target;
        if (hm.isDead || hm.hp <= 0 || !hm.gameObject.activeInHierarchy || !_targetCol.enabled) { _target = null; _targetCol = null; _targetAt = 0f; return; }
        var b = _targetCol.bounds;
        o.HasTarget = true;
        o.TargetIsBoss = _targetBoss;
        o.TX = b.center.x; o.TY = b.center.y;
        o.TGapX = Mathf.Max(0f, Mathf.Abs(b.center.x - heroPos.x) - b.extents.x);
        o.TGapY = Mathf.Max(0f, Mathf.Abs(b.center.y - heroPos.y) - b.extents.y);
        o.THp = hm.hp;
    }

    // Probes ---------------------------------------------------------------------------------------------------------------------

    private void ProbeAhead(ref CObs o) {
        o.WallLeft = o.WallRight = o.GapLeft = o.GapRight = false;
        if (_heroCol == null || !o.OnGround) return;
        var b = _heroCol.bounds;
        var feet = b.min.y;
        o.WallLeft = WallAt(b.center.x, feet + 0.4f, -1, b.extents.x + 0.5f);
        o.WallRight = WallAt(b.center.x, feet + 0.4f, 1, b.extents.x + 0.5f);
        o.GapLeft = Physics2D.Raycast(new Vector2(b.center.x - b.extents.x - 0.8f, feet + 0.2f), Vector2.down, _filter, _hits, 2.5f) == 0;
        o.GapRight = Physics2D.Raycast(new Vector2(b.center.x + b.extents.x + 0.8f, feet + 0.2f), Vector2.down, _filter, _hits, 2.5f) == 0;
    }

    private bool WallAt(float x, float y, int dir, float dist) {
        var n = Physics2D.Raycast(new Vector2(x, y), new Vector2(dir, 0), _filter, _hits, dist);
        for (var i = 0; i < n; i++) {
            if (_hits[i].collider != null && !SceneMapCommands.IsOneWay(_hits[i].collider) && Mathf.Abs(_hits[i].normal.x) > 0.7f) return true;
        }

        return false;
    }

    private bool WalkableFromHero(float x, float y) {
        var hc = HeroController.UnsafeInstance;
        if (hc == null) return false;
        var p = hc.transform.position;
        return Walkable(p.x, p.y, x, y);
    }

    /// <summary>A straight walk between two hero-centre positions on about the same level: no wall in the way, floor under every 1.5 units.</summary>
    private bool Walkable(float ax, float ay, float bx, float by) {
        if (Mathf.Abs(by - ay) > 1.6f) return false;
        var dx = bx - ax;
        var dist = Mathf.Abs(dx);
        if (dist > 45f) return false;
        var dir = dx >= 0 ? 1 : -1;
        var rayY = ay - _feetOff + 0.5f;
        if (dist > 0.2f && WallAt(ax, rayY, dir, dist)) return false;
        for (var d = 0f; d <= dist; d += 1.5f) {
            var sx = ax + dir * d;
            var n = Physics2D.Raycast(new Vector2(sx, rayY), Vector2.down, _filter, _hits, 2.5f);
            var floor = false;
            for (var i = 0; i < n; i++) if (_hits[i].collider != null && _hits[i].normal.y > 0.5f) { floor = true; break; }
            if (!floor) return false;
        }

        return true;
    }

    // Scans (intervals) -------------------------------------------------------------------------------------------------------------

    private static bool Denied(string name) {
        var n = name.ToLowerInvariant();
        return n.Contains("npc") || n.Contains("bench") || n.Contains("dummy") || n.Contains("shop") || n.Contains("merchant");
    }

    private void ScanTargets(HeroController hc, Vector2 heroPos) {
        var now = Time.realtimeSinceStartup;
        if (now - _entityAt >= 1f) {
            _entityAt = now;
            _entityMap = _plugin.Ssmp.EntityMap();
        }

        if (_entityMap.Count == 0) { _target = null; _targetCol = null; return; }
        var liveRole = EntityLive.LiveRole(_sceneHost);
        var leash = _params.FightLeash;
        var hostPos = _hostPos;
        HealthManager? best = null;
        Collider2D? bestCol = null;
        var bestScore = float.MaxValue;
        var bestBoss = false;
        foreach (var hm in UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None)) {
            if (hm == null || hm.isDead || hm.hp <= 0 || hm.IsInvincible) continue;
            var go = hm.gameObject;
            if (!go.activeInHierarchy || Denied(go.name)) continue;
            // synced entity (or its client copy): the object or an ancestor is in SSMP's entity map, in the role live on this player
            var t = go.transform;
            var synced = false;
            while (t != null) {
                if (_entityMap.TryGetValue(t.gameObject, out var info)) { synced = info.role == liveRole; break; }
                t = t.parent;
            }

            if (!synced) continue;
            var col = go.GetComponent<Collider2D>() ?? go.GetComponentInChildren<Collider2D>();
            if (col == null || !col.enabled) continue;
            var c = (Vector2) col.bounds.center;
            var dHero = Vector2.Distance(c, heroPos);
            var boss = go.name.IndexOf("boss", StringComparison.OrdinalIgnoreCase) >= 0 || go.GetComponentInParent<BossSceneController>() != null;
            var dHost = _hostPresent ? Vector2.Distance(c, hostPos) : float.MaxValue;
            // near the host or near itself; beyond the leash only bosses (the arena is their limit)
            if (!(dHero <= 14f || dHost <= 16f)) continue;
            if (!boss && _hostPresent && dHost > leash) continue;
            var score = dHero * (hm == _target ? 0.6f : 1f);
            if (score < bestScore) { bestScore = score; best = hm; bestCol = col; bestBoss = boss; }
        }

        if (best != _target) { _target = best; _targetCol = bestCol; _targetBoss = bestBoss; }
    }

    private void ScanThreats(Vector2 heroPos) {
        _threat = false;
        var bodyR = 0.9f + (1f - _params.Aggressiveness) * 0.9f;
        var best = float.MaxValue;
        foreach (var dh in UnityEngine.Object.FindObjectsByType<DamageHero>(FindObjectsSortMode.None)) {
            if (dh == null || !dh.isActiveAndEnabled || dh.hazardType != HazardType.ENEMY) continue;
            var tp = dh.transform.position;
            if (Mathf.Abs(tp.x - heroPos.x) > 9f || Mathf.Abs(tp.y - heroPos.y) > 9f) continue;
            var col = dh.GetComponent<Collider2D>();
            if (col == null || !col.enabled) continue;
            var sq = col.bounds.SqrDistance(new Vector3(heroPos.x, heroPos.y, col.bounds.center.z));
            var own = _target != null && (dh.transform.IsChildOf(_target.transform) || _target.transform.IsChildOf(dh.transform));
            var r = own ? bodyR : 2.6f + (1f - _params.Aggressiveness);
            if (sq <= r * r && sq < best) {
                best = sq;
                _threat = true;
                _threatDx = col.bounds.center.x - heroPos.x;
                _threatDy = col.bounds.center.y - heroPos.y;
            }
        }
    }

    private void ScanInteract(Vector2 heroPos) {
        _interactNear = SceneMapCommands.Interactables(new Bounds(heroPos, new Vector3(7f, 7f, 100f))).Count > 0;
    }

    private void RefreshGates(bool force = false) {
        var now = Time.realtimeSinceStartup;
        if (!force && now - _gateAt < 3f) return;
        _gateAt = now;
        _gateBounds.Clear();
        foreach (var g in SceneMapCommands.Gates()) _gateBounds.Add(SceneMapCommands.BoundsOf(g));
    }

    // Exit of the host --------------------------------------------------------------------------------------------------------------

    /// <summary>The host just left our scene: the gate nearest to where it was last seen (within 12 units, walk-through gates only; doors are never used: pressing Up could talk to someone).</summary>
    private void DetermineExit(HeroController hc) {
        _exitKnown = false;
        TransitionPoint? best = null;
        var bestD = 12f * 12f;
        var last = new Vector3(_lastHostPos.x, _lastHostPos.y, 0f);
        foreach (var g in SceneMapCommands.Gates()) {
            var b = SceneMapCommands.BoundsOf(g);
            b.center = new Vector3(b.center.x, b.center.y, 0f);
            b.size = new Vector3(b.size.x, b.size.y, 100f);
            var d = b.SqrDistance(last);
            if (d < bestD) { bestD = d; best = g; }
        }

        if (best == null) return;
        var side = best.GetGatePosition();
        var bb = SceneMapCommands.BoundsOf(best);
        switch (side) {
            case GatePosition.left: _exitX = bb.min.x - 3f; _exitY = bb.center.y; break;
            case GatePosition.right: _exitX = bb.max.x + 3f; _exitY = bb.center.y; break;
            case GatePosition.bottom: _exitX = bb.center.x; _exitY = bb.center.y; break;
            default: return;
        }

        _exitScene = best.targetScene;
        _exitGate = best.entryPoint;
        _exitKnown = true;
        _plugin.Events.AddState("companion.exit", new JObject { ["scene"] = _scene, ["gate"] = best.name, ["side"] = side.ToString(), ["target"] = _exitScene });
    }

    // Applying the intent -----------------------------------------------------------------------------------------------------------

    private void ApplyIntent(HeroController hc, GM gm) {
        var i = _intent;
        KeepOutOfGates(hc, i);
        InputInjector.SetOwned(_aLeft!, i.Left);
        InputInjector.SetOwned(_aRight!, i.Right);
        InputInjector.SetOwned(_aUp!, i.Up);
        InputInjector.SetOwned(_aDown!, i.Down);
        InputInjector.SetOwned(_aJump!, i.Jump);
        InputInjector.SetOwned(_aDash!, i.Dash);
        InputInjector.SetOwned(_aAttack!, i.Attack);
        InputInjector.SetOwned(_aCast!, i.Cast);

        if (i.Teleport != TeleportKind.None) DoTeleport(hc, i.Teleport, i.Reason);
        if (i.LoadExit) DoLoadExit(gm, i.Reason);
    }

    private void DoTeleport(HeroController hc, TeleportKind kind, string? reason) {
        var now = Time.realtimeSinceStartup;
        var data = new JObject { ["kind"] = kind.ToString(), ["reason"] = reason, ["scene"] = _scene };
        try {
            if (kind == TeleportKind.CrossScene) {
                if (!_haveRemote || string.IsNullOrEmpty(_remote.Name) || TransitionGuard.Check() != null) return;
                _plugin.Ssmp.SubmitChat("/tp " + _remote.Name);
                _crossTpAt = now;
                _tpScene = _scene;
                TpCommands++;
                data["player"] = _remote.Name;
            } else {
                if (!_hostPresent || !TryTeleportNextToHost(hc, out var x, out var y)) {
                    TeleportNoSpot++;
                    data["failed"] = "no safe spot next to the host";
                } else {
                    data["x"] = Math.Round(x, 2);
                    data["y"] = Math.Round(y, 2);
                    InputInjector.ClearOwned();
                    _brain!.NotifyTeleported(now);
                }
            }
        } catch (Exception e) {
            data["failed"] = e.Message;
        }

        _plugin.Log.LogInfo($"Companion teleport ({kind}): {reason} {data["failed"]}");
        if (_tpGate.Offer(now, data, out var emit) && emit != null) _plugin.Events.AddState("companion.teleport", emit);
    }

    private bool TryTeleportNextToHost(HeroController hc, out float px, out float py) {
        px = py = 0;
        Physics2D.SyncTransforms();
        foreach (var off in new[] { 2.5f, -2.5f, 4f, -4f, 1.5f, -1.5f }) {
            var x = _hostPos.x + off;
            var floor = SceneMapCommands.NearestFloor(x, _hostPos.y, 3f, 6f);
            if (floor == null || Mathf.Abs(floor.Value + _feetOff - _hostPos.y) > 2.5f) continue;
            var y = floor.Value + _feetOff + 0.05f;
            if (GameCommands.HeroSpotProblem(hc, x, y) != null) continue;
            if (InGateZone(x, y)) continue; // a gate trigger there would take the companion out of the room
            if (SceneMapCommands.Hazards(new Bounds(new Vector3(x, floor.Value + 1.2f, 0f), new Vector3(2.5f, 3.5f, 100f))).Count > 0) continue;
            GameCommands.SetHeroPosition(hc, x, y, true);
            px = x; py = y;
            return true;
        }

        return false;
    }

    private void DoLoadExit(GM gm, string? reason) {
        if (!_plugin.Settings.AllowCheats.Value || TransitionGuard.Check() != null || string.IsNullOrEmpty(_exitScene)) return; // never during a death/respawn
        try {
            SceneListCommands.RequireLoadable(_exitScene!);
            _plugin.Log.LogInfo($"Companion: walking out failed ({reason}); loading {_exitScene} via {_exitGate}");
            gm.BeginSceneTransition(new GM.SceneLoadInfo {
                SceneName = _exitScene, EntryGateName = _exitGate ?? "", EntryDelay = 0f, Visualization = GM.SceneLoadVisualizations.Default,
                PreventCameraFadeOut = false, WaitForSceneTransitionCameraFade = true, AlwaysUnloadUnusedAssets = false, IsFirstLevelForPlayer = false
            });
        } catch (Exception e) {
            _plugin.Log.LogWarning("Companion exit load failed: " + e.Message);
        }
    }

    // ISpotPicker: wander spots ---------------------------------------------------------------------------------------------------------

    public bool TryPick(float hostX, float hostY, float radius, System.Random rng, out float x, out float y) {
        x = y = 0;
        RefreshGates();
        for (var tries = 0; tries < 6; tries++) {
            var sx = hostX + ((float) rng.NextDouble() * 2f - 1f) * radius;
            if (Mathf.Abs(sx - hostX) < 2f) continue;
            var floor = SceneMapCommands.NearestFloor(sx, hostY, 3.5f, 5f);
            if (floor == null) continue;
            var cy = floor.Value + _feetOff;
            var dyH = cy - hostY;
            var maxUp = (_jp.Valid ? _jp.MaxHeight : 3f) * 0.8f;
            if (dyH > maxUp || dyH < -1.5f) continue;
            // a way back: walkable to the host, or a ledge we can jump down from
            if (Mathf.Abs(dyH) < 1.2f && !Walkable(sx, cy, hostX, hostY)) continue;
            var spot = new Bounds(new Vector3(sx, cy, 0f), new Vector3(2.5f, 3.5f, 100f));
            if (SceneMapCommands.Hazards(spot).Count > 0) continue;
            var nearGate = false;
            foreach (var gb in _gateBounds) {
                var g = gb;
                g.center = new Vector3(g.center.x, g.center.y, 0f);
                g.size = new Vector3(g.size.x, g.size.y, 100f);
                if (g.SqrDistance(new Vector3(sx, cy, 0f)) < 16f) { nearGate = true; break; }
            }

            if (nearGate) continue;
            if (SceneMapCommands.Interactables(new Bounds(new Vector3(sx, cy, 0f), new Vector3(6f, 6f, 100f))).Count > 0) continue;
            x = sx;
            y = cy;
            return true;
        }

        return false;
    }
}
