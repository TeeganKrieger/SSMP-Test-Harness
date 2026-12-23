using System;
using System.Collections;
using System.Linq;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.SceneManagement;
using GM = GameManager;

namespace SSMPTestHarness.Game;

/// <summary>Commands that observe and control the game itself (no SSMP required).</summary>
internal sealed class GameCommands {
    private readonly HarnessPlugin _plugin;
    private GameObject? _damageSource;

    public GameCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("status", "Game, scene, hero, SSMP and harness state.", _ => Status());
        d.Register("scene/load",
            "Transition to a scene. Args: scene, gate?, x?, y?, wait=true, method=transition|changeToScene. An empty gate defaults to left1 (the game falls back to the first " +
            "available transition point when it is missing): with NO entry gate the game never runs the hero's EnterScene and the hero stays uncontrollable (acceptingInput false) forever. " +
            "After arriving, a hero that still does not accept input (and is not on a bench / in a cutscene) is given control back (hero/regain-control logic).",
            SceneLoad);
        d.RegisterSync("hero/regain-control",
            "Give a stuck hero control back (acceptingInput false although in gameplay: no entry gate, interrupted interaction). Does nothing while dead, transitioning, " +
            "on a bench, paused or in a cutscene. Calls HeroController.RegainControl + AcceptInput, resets a stale WAITING_TO_ENTER_LEVEL/ENTERING state to WAITING_TO_TRANSITION " +
            "when no scene transition is running. Refuses while control is deliberately relinquished (cutscene/dialogue) unless force=true. Returns before/after hero status and the steps taken.",
            r => RegainControl(r.Bool("force") ?? false, r.Bool("allowOpening") ?? false));
        d.RegisterSync("hero/position", "Get the hero position; with x,y set it. Args: x?, y?, snapCamera=true.",
            HeroPosition);
        d.Register("hero/set",
            "Test setup. Args: health?, silk?, invincible?, infiniteAirJump?, refillHealth?, refillSilk?, x?, y?, " +
            "snapToFloor=false (feet onto the standable floor nearest to y: up to 6 above, 60 below; floor=below: the first floor at " +
            "or below y+0.5; see scene/map full:true 'standable'), floorWaitMs=10000 (a floor that is not found yet is searched again every 0.25 s for this long: right after a " +
            "scene load the colliders may not be in the physics world yet), fallbackToY=false (with an explicit y: when no floor shows up in time, place the hero at exactly that y " +
            "with a warning, but only if the hero's collider there is free of terrain and inside the scene bounds; otherwise not_found).",
            HeroSet);
        d.RegisterSync("hero/damage",
            "Damage the hero through HeroController.TakeDamage (SSMP's difficulty hook point). Args: amount=1, hazard=ENEMY, side=other, " +
            "source=harness|enemy (enemy: the nearest active enemy hitbox (DamageHero) is the damage source, amount defaults to its " +
            "damageDealt). Returns likelyBlockedBy (god mode, i-frames, ...).",
            HeroDamage);
        d.Register("input",
            "Inject inputs. Args: timeline=[{action, atMs=0, pressMs=100}], wait=true, clear=false.", Input);
        d.RegisterSync("input/clear", "Release all injected inputs.", _ => {
            InputInjector.Clear();
            return new JObject { ["cleared"] = true };
        });
        d.RegisterSync("input/actions", "List injectable action names.",
            _ => new JArray(InputInjector.ActionNames.Cast<object>().ToArray()));
        d.Register("save/load",
            "Load a save slot from the main menu. Args: slot (1-4; hidden test slots 5..8 while SSMP's multiplayer folder is active), via=ui|gm, wait=true, skipIfInGame=false, ensureMultiplayer=true " +
            "(opens SSMP's multiplayer menu to swap to the multiplayer save folder first), allowDefaultSaves=false (refused with " +
            "default_saves_protected unless the multiplayer folder is active).", SaveLoad);
        d.Register("menu/main", "Return to the main menu. Args: save=true, wait=true. Never saves while the default save folder is active (save forced false, default_save_loaded logged).", MainMenu);
        d.Register("game/force-menu",
            "Recovery: back to the main menu even mid-transition (e.g. stuck in EXITING_LEVEL after a hung teleport). Stage 1: " +
            "allow fetch+activation of the pending GameManager.sceneLoad (a fetched scene waiting with allowSceneActivation=false " +
            "stalls Unity's async scene queue, so Quit_To_Menu never loads), end pending ScenePreloader operations, start " +
            "GameManager.ReturnToMainMenu(save, forceMainMenu: true). Stage 2 (0.4*escalateMs): StopAllCoroutines on the GameManager, " +
            "drop sceneLoad (release its handle), clear isLoading/IsInSceneTransition/didEmergencyQuit, hero transition state, start " +
            "ReturnToMainMenu again. Stage 3 (escalateMs): DoEmergencyQuit. Past 2.5*escalateMs, or without a GameManager for 8 s: gives up with restartNeeded=true (no direct scene loads, nothing destroyed). reload=true: also when already at a broken main menu (no buttons), reload Menu_Title ONCE; if the menu is still broken or UIManager.GoToMainMenu throws an NRE: restartNeeded=true. Duplicate EventSystems are only disabled; UIManagers are never destroyed. " +
            "Result: before (diagnostics), steps, stage reached. Args: save=false, escalateMs=20000. Set timeoutMs on the call (e.g. 60000).",
            ForceMenu);
        d.RegisterSync("game/quit",
            "Quit the game (Application.Quit) after this result is delivered; the session is then closed (goodbye).",
            _ => {
                _plugin.QuitSoon();
                return new JObject { ["quitting"] = true };
            });
        d.RegisterSync("time/release", "Release leaked TimeManager time controls when Time.timeScale is stalled (< 0.01, not paused, cheat menu closed): a frozen clock keeps a scene transition's camera-fade timer from ever finishing (SceneLoad.WaitForFade). No-op otherwise. Args: force? (skip the stall check).", TimeRelease);
        d.RegisterSync("time", "Get/set the debug time scale (TimeManager.DebugTimeScale). Args: scale?.", TimeScale);
    }

    // Helpers ---------------------------------------------------------------------------------------------------------

    private void RequireCheats() {
        if (!_plugin.Settings.AllowCheats.Value) {
            throw new HarnessException("cheats_disabled", "AllowCheats is disabled in the harness config");
        }
    }

    private static GM RequireGm() {
        var gm = GM.UnsafeInstance;
        if (gm == null) throw new HarnessException("not_ready", "GameManager not available");
        return gm;
    }

    private static HeroController RequireHero() {
        var hc = HeroController.UnsafeInstance;
        if (hc == null || hc.gameObject == null) {
            throw new HarnessException("not_in_game", "No hero (not in gameplay)");
        }

        return hc;
    }

    public static JObject Vec(Vector3 v) => new() { ["x"] = Math.Round(v.x, 3), ["y"] = Math.Round(v.y, 3) };

    /// <summary>The screen fader (colour/alpha), the HUD and the main camera, so a black window can be told apart from a black render. Null on error.</summary>
    internal static JObject? FaderInfo() {
        try {
            var o = new JObject();
            if (GameManager.UnsafeInstance != null) {
                var c = ScreenFaderUtils.GetColour();
                o["r"] = Math.Round(c.r, 2); o["g"] = Math.Round(c.g, 2); o["b"] = Math.Round(c.b, 2); o["alpha"] = Math.Round(c.a, 3);
            }

            var gc = GameCameras.SilentInstance;
            if (gc != null) {
                o["hudVisible"] = gc.IsHudVisible;
                o["hudCameraActive"] = gc.hudCamera != null && gc.hudCamera.gameObject.activeSelf;
                var cam = gc.mainCamera;
                o["mainCameraEnabled"] = cam != null && cam.enabled && cam.gameObject.activeInHierarchy;
                o["inCinematic"] = gc.IsInCinematic;
            }

            return o;
        } catch (Exception e) {
            return new JObject { ["error"] = e.Message };
        }
    }

    internal static bool FaderBlack() {
        try { return GameManager.UnsafeInstance != null && ScreenFaderUtils.IsInBlack; } catch (Exception) { return false; }
    }

    public static string CurrentScene() {
        var gm = GM.UnsafeInstance;
        if (gm != null && !string.IsNullOrEmpty(gm.sceneName)) return gm.sceneName;
        return SceneManager.GetActiveScene().name;
    }

    private static T? Try<T>(Func<T> f) {
        try {
            return f();
        } catch {
            return default;
        }
    }

    // Status ------------------------------------------------------------------------------------------------------------

    public JObject Status() {
        var gm = GM.UnsafeInstance;
        var status = new JObject {
            ["harness"] = new JObject {
                ["version"] = HarnessPlugin.Version,
                ["instance"] = _plugin.Link?.InstanceName,
                ["processId"] = _plugin.Link?.ProcessId,
                ["transport"] = _plugin.Link?.TransportName,
                ["inputPatchError"] = InputInjector.PatchError,
                ["injectedInputs"] = InputInjector.Describe(),
                ["lastEventSeq"] = _plugin.Events.LastSeq,
                ["god"] = GodMode.On,
                ["perf"] = PerfBrief(),
                ["eventsForwarded"] = _plugin.Link?.Limiter.Passed,
                ["eventsSuppressed"] = _plugin.Link?.Limiter.SuppressedTotal,
                ["eventsDropped"] = _plugin.Link?.DroppedEvents,
                ["suppressingNow"] = _plugin.Link == null ? null
                    : new JArray(_plugin.Link.Limiter.Active().OrderByDescending(x => x.suppressed).Take(3)
                        .Select(x => $"{(x.sample.Length > 80 ? x.sample.Substring(0, 80) : x.sample)} ×{x.suppressed}"))
            },
            ["game"] = new JObject {
                ["version"] = Application.version,
                ["unityVersion"] = Application.unityVersion,
                ["gameState"] = gm != null ? gm.GameState.ToString() : null,
                ["scene"] = CurrentScene(),
                ["menuState"] = UIManager._instance != null ? UIManager._instance.menuState.ToString() : null,
                ["uiState"] = UIManager._instance != null ? UIManager._instance.uiState.ToString() : null,
                ["mainMenuButtons"] = gm != null && gm.GameState == GameState.MAIN_MENU ? MainMenuButtonCount() : null,
                ["mainMenuBroken"] = gm != null && gm.GameState == GameState.MAIN_MENU ? MenuBroken() : null,
                ["menuReturn"] = MenuReturnStatus(gm),
                ["eventSystems"] = EventSystemCount(),
                ["uiManagers"] = UiManagerCount(),
                ["activeScene"] = SceneManager.GetActiveScene().name,
                ["isInSceneTransition"] = gm != null && Try(() => gm.IsInSceneTransition),
                ["hasFinishedEnteringScene"] = gm != null && Try(() => gm.HasFinishedEnteringScene),
                ["isGameplayScene"] = gm != null && Try(() => gm.IsGameplayScene()),
                ["paused"] = gm != null && Try(() => gm.IsGamePaused()),
                ["timeScale"] = Time.timeScale,
                ["debugTimeScale"] = Try(() => TimeManager.DebugTimeScale),
                ["focused"] = Application.isFocused,
                ["fader"] = FaderInfo(),
                ["frame"] = Time.frameCount,
                ["realtime"] = Math.Round(Time.realtimeSinceStartup, 3)
            },
            ["hero"] = HeroStatus(),
            ["ssmp"] = _plugin.Ssmp.Status()
        };
        return status;
    }

    /// <summary>
    /// True while a return to the main menu is in flight (SSMP's own ReturnToMainMenu, or one started by menu/main / game/force-menu of this plugin) and the game is not at the
    /// menu yet. The mark is cleared when Menu_Title is reached or a new game session starts (see MenuReturnTracker), so a finished return never blocks the next menu/main.
    /// </summary>
    private bool MenuReturnInFlight(GM? gm) => MenuReturnInFlight(gm, out _, out _);

    private bool MenuReturnInFlight(GM? gm, out string? stage, out double ageSec) {
        var settled = gm != null && (gm.GameState is GameState.PLAYING or GameState.PAUSED or GameState.CUTSCENE) && !Try(() => gm.IsInSceneTransition) && !Try(() => gm.isLoading);
        var inFlight = _plugin.Events.MenuReturn.InFlight(DateTime.UtcNow, 45, settled, out stage, out ageSec);
        return gm != null && gm.GameState != GameState.MAIN_MENU && inFlight;
    }

    private JObject MenuReturnStatus(GM? gm) {
        var inFlight = MenuReturnInFlight(gm, out var stage, out var age);
        return new JObject { ["lastStage"] = stage, ["ageSec"] = stage == null ? null : Math.Round(age, 1), ["inFlight"] = inFlight, ["clearedBy"] = _plugin.Events.MenuReturn.ClearedBy };
    }

    /// <summary>Waits (up to maxSec) while a return to the menu started by SSMP / the game is in flight; true if the main menu was reached.</summary>
    private IEnumerator WaitInFlightReturn(CommandRequest req, float maxSec, Action<bool> done) {
        var t0 = Time.realtimeSinceStartup;
        while (!req.Cancelled && Time.realtimeSinceStartup - t0 < maxSec) {
            var g = GM.UnsafeInstance;
            if (g != null && g.GameState == GameState.MAIN_MENU) { done(true); yield break; }
            yield return null;
        }

        done(false);
    }

    public static JObject? HeroStatus() {
        var hc = HeroController.UnsafeInstance;
        if (hc == null || hc.gameObject == null) return null;
        var pd = PlayerData.instance;
        var hero = new JObject {
            ["position"] = Vec(hc.transform.position),
            ["velocity"] = hc.Body != null ? Vec(hc.Body.linearVelocity) : null,
            ["facingRight"] = hc.cState?.facingRight,
            ["dead"] = hc.cState?.dead,
            ["transitioning"] = hc.cState?.transitioning,
            ["invulnerable"] = hc.cState?.invulnerable,
            ["onGround"] = hc.cState?.onGround,
            ["hazardRespawning"] = hc.cState?.hazardRespawning,
            ["nearBench"] = hc.cState?.nearBench,
            ["transitionState"] = hc.transitionState.ToString(),
            ["acceptingInput"] = hc.acceptingInput,
            ["controlRelinquished"] = hc.controlReqlinquished
        };
        if (pd != null) {
            hero["health"] = pd.health;
            // Sitting on a bench (PlayerData.atBench): no input accepted until a direction/jump press stands up.
            hero["atBench"] = pd.atBench;
            hero["maxHealth"] = Try(() => pd.CurrentMaxHealth);
            hero["healthBlue"] = pd.healthBlue;
            hero["silk"] = pd.silk;
            hero["silkMax"] = Try(() => pd.CurrentSilkMax);
            hero["invincible"] = pd.isInvincible;
            hero["infiniteAirJump"] = pd.infiniteAirJump;
            hero["geo"] = pd.geo;
            hero["respawnScene"] = pd.respawnScene;
        }

        return hero;
    }

    // Scene -----------------------------------------------------------------------------------------------------------

    private IEnumerator SceneLoad(CommandRequest req) {
        RequireCheats();
        var scene = req.RequireStr("scene");
        var gate = req.Str("gate");
        if (string.IsNullOrEmpty(gate)) gate = "left1";
        var x = req.Float("x");
        var y = req.Float("y");
        var wait = req.Bool("wait") ?? true;
        var method = (req.Str("method") ?? "transition").ToLowerInvariant();

        SceneListCommands.RequireLoadable(scene);
        var gm = RequireGm();
        RequireHero();
        // never on top of a death/respawn or another transition: waits, then fails with hero_dead / busy
        yield return TransitionGuard.Wait(req);
        var from = CurrentScene();
        // A memory is blurred until its own opening clears it: leaving earlier would keep every later room blurred
        var blurred = CameraBlurPlane.Spacing > 0f || CameraBlurPlane.Vibrancy > 0f;
        switch (method) {
            case "transition":
                gm.BeginSceneTransition(new GM.SceneLoadInfo {
                    SceneName = scene,
                    EntryGateName = gate,
                    EntryDelay = 0f,
                    Visualization = GM.SceneLoadVisualizations.Default,
                    PreventCameraFadeOut = false,
                    WaitForSceneTransitionCameraFade = true,
                    AlwaysUnloadUnusedAssets = false,
                    IsFirstLevelForPlayer = false
                });
                break;
            case "changetoscene":
                gm.ChangeToScene(scene, gate, 0f);
                break;
            default:
                throw new HarnessException("bad_args", "method must be 'transition' or 'changeToScene'");
        }

        if (!wait) {
            req.Result = new JObject { ["started"] = true, ["from"] = from, ["to"] = scene };
            yield break;
        }

        // Give the transition a frame to start, then wait for it to finish entering the target scene.
        yield return null;
        // settled in another room (the entry led straight on): no reason to wait until the command times out
        var moved = false;
        var elsewhereSince = -1f;
        var elsewhere = "";
        while (!req.Cancelled) {
            if (blurred && CurrentScene() == scene && from != scene) {
                blurred = false;
                CameraBlurPlane.Spacing = 0f;
                CameraBlurPlane.Vibrancy = 0f;
                CameraBlurPlane.MaskLerp = 0f;
            }

            if (CurrentScene() == scene && !gm.IsInSceneTransition && gm.HasFinishedEnteringScene &&
                HeroController.UnsafeInstance != null) {
                break;
            }

            var now = CurrentScene();
            moved |= now != from;
            if (moved && now != scene && gm.GameState == GameState.PLAYING && !gm.IsInSceneTransition && gm.HasFinishedEnteringScene) {
                if (now != elsewhere) (elsewhere, elsewhereSince) = (now, Time.realtimeSinceStartup);
                if (Time.realtimeSinceStartup - elsewhereSince >= 5f) throw new HarnessException("wrong_room", $"arrived in {now} instead of {scene}");
            } else elsewhere = "";

            yield return null;
        }

        if (x.HasValue && y.HasValue) {
            // Let the hero settle at the entry gate first.
            yield return new WaitForSecondsRealtime(0.2f);
            SetHeroPosition(RequireHero(), x.Value, y.Value, true);
        }

        // Entering through a gate normally ends with control; if the hero still does not accept input, hand it back (see hero/regain-control).
        JObject? regained = null;
        var gameplay = gm.IsGameplayScene();
        if (gameplay) {
            var until = Time.realtimeSinceStartup + 6f;
            var hc0 = HeroController.UnsafeInstance;
            while (!req.Cancelled && hc0 != null && !hc0.acceptingInput && Time.realtimeSinceStartup < until) yield return null;
            if (hc0 != null && !hc0.acceptingInput) regained = RegainControl(false);
        }

        req.Result = new JObject { ["from"] = from, ["scene"] = CurrentScene(), ["hero"] = HeroStatus(), ["regainedControl"] = regained };
    }

    /// <summary>Gives a stuck hero control back. Safe to call anywhere: it refuses (reports why) while the hero is dead, in a transition, sitting, paused or in a cutscene.</summary>
    private JObject RegainControl(bool force, bool allowOpening = false) {
        var gm = GM.UnsafeInstance;
        var hc = HeroController.UnsafeInstance;
        var result = new JObject { ["before"] = HeroStatus() };
        var steps = new JArray();
        result["steps"] = steps;
        string? refused = null;
        if (gm == null || hc == null) refused = "no game manager / hero";
        else if (hc.cState != null && hc.cState.dead) refused = "hero is dead";
        else if (gm.IsInSceneTransition) refused = "scene transition running";
        else if (gm.GameState != GameState.PLAYING) refused = "game state " + gm.GameState;
        else if (gm.IsGamePaused()) refused = "paused";
        else if (PlayerData.instance != null && PlayerData.instance.atBench) refused = "sitting on a bench (press a direction to stand up)";
        else if (!allowOpening && OpeningLock.Holds(CurrentScene(), hc!.controlReqlinquished, hc.acceptingInput)) refused = "the opening lock of Tut_01 waits for Bind (input bind); taking control breaks the intro (allowOpening=true overrides)";
        else if (!force && hc!.controlReqlinquished) refused = "control is relinquished (cutscene/dialogue); force=true overrides";
        if (refused != null) {
            result["refused"] = refused;
            return result;
        }

        var h = hc!;
        try {
            if (h.acceptingInput) { steps.Add("already accepting input"); result["after"] = HeroStatus(); return result; }
            if (h.transitionState != HeroTransitionState.WAITING_TO_TRANSITION) {
                h.transitionState = HeroTransitionState.WAITING_TO_TRANSITION;
                steps.Add("transitionState -> WAITING_TO_TRANSITION");
            }

            if (h.cState != null && h.cState.transitioning) { h.cState.transitioning = false; steps.Add("cState.transitioning -> false"); }
            if (!h.isHeroInPosition) { h.isHeroInPosition = true; steps.Add("isHeroInPosition -> true"); }
            h.RegainControl();
            steps.Add("RegainControl()");
            if (!h.acceptingInput) { h.AcceptInput(); steps.Add("AcceptInput()"); }
        } catch (Exception e) {
            steps.Add("failed: " + e.GetType().Name + ": " + e.Message);
        }

        result["after"] = HeroStatus();
        result["regained"] = h.acceptingInput;
        return result;
    }

    // Hero ------------------------------------------------------------------------------------------------------------

    internal static void SetHeroPosition(HeroController hc, float x, float y, bool snapCamera) {
        var pos = new Vector3(x, y, hc.transform.position.z);
        try {
            hc.ResetMotion();
        } catch {
            // ignore
        }

        hc.transform.position = pos;
        if (hc.Body != null) {
            hc.Body.position = pos;
            hc.Body.linearVelocity = Vector2.zero;
        }

        if (snapCamera) {
            try {
                GM.UnsafeInstance?.cameraCtrl?.PositionToHero(true);
            } catch {
                // camera snapping is cosmetic
            }
        }
    }

    private JToken HeroPosition(CommandRequest req) {
        var hc = RequireHero();
        var x = req.Float("x");
        var y = req.Float("y");
        if (x.HasValue != y.HasValue) throw new HarnessException("bad_args", "Provide both x and y, or neither");
        if (x.HasValue) {
            RequireCheats();
            SetHeroPosition(hc, x.Value, y!.Value, req.Bool("snapCamera") ?? true);
        }

        var result = Vec(hc.transform.position);
        result["scene"] = CurrentScene();
        return result;
    }

    private static JObject PerfBrief() {
        var p = Perf.Snapshot();
        return new JObject { ["fpsAvg"] = p["fpsAvg"], ["fpsMin"] = p["fpsMin"], ["frameMsP95"] = p["frameMsP95"], ["fpsCap"] = p["fpsCap"], ["net"] = p["net"] };
    }

    private IEnumerator HeroSet(CommandRequest req) {
        RequireCheats();
        var hc = RequireHero();
        var pd = PlayerData.instance ?? throw new HarnessException("not_in_game", "PlayerData not available");
        var applied = new JObject();
        if (req.Bool("refillHealth") == true || req.Int("health").HasValue) GodMode.AllowHealthChange();

        if (req.Bool("refillHealth") == true) {
            hc.RefillHealthToMax();
            applied["refillHealth"] = true;
        }

        if (req.Bool("refillSilk") == true) {
            hc.RefillSilkToMax();
            applied["refillSilk"] = true;
        }

        var health = req.Int("health");
        if (health.HasValue) {
            var target = Mathf.Clamp(health.Value, 1, Math.Max(1, pd.CurrentMaxHealth));
            var diff = target - pd.health;
            // Use the hero's own methods so the HUD and listeners stay in sync.
            if (diff > 0) hc.AddHealth(diff);
            else if (diff < 0) hc.TakeHealth(-diff);
            applied["health"] = pd.health;
        }

        var silk = req.Int("silk");
        if (silk.HasValue) {
            var target = Mathf.Clamp(silk.Value, 0, Math.Max(0, pd.CurrentSilkMax));
            var diff = target - pd.silk;
            if (diff > 0) hc.AddSilk(diff, false);
            else if (diff < 0) hc.TakeSilk(-diff);
            applied["silk"] = pd.silk;
        }

        var invincible = req.Bool("invincible");
        if (invincible.HasValue) {
            pd.isInvincible = invincible.Value;
            applied["invincible"] = pd.isInvincible;
        }

        var airJump = req.Bool("infiniteAirJump");
        if (airJump.HasValue) {
            pd.infiniteAirJump = airJump.Value;
            applied["infiniteAirJump"] = pd.infiniteAirJump;
        }

        var x = req.Float("x");
        var y = req.Float("y");
        var explicitY = y.HasValue;
        var snap = req.Bool("snapToFloor") == true;
        // x with snapToFloor but no y: search for the floor around the CURRENT height (recipes cannot compute a y).
        if (x.HasValue && !y.HasValue && snap) y = hc.transform.position.y;
        if (x.HasValue && y.HasValue) {
            var ty = y.Value;
            if (snap) {
                // Put the feet on the standable floor nearest to y (up to 6 above, 60 below; floor=below: the first
                // surface at or below y+0.5 as before): the hero transform is offset from the collider's bottom.
                // A floor that is not there yet (scene just loaded: colliders not in the physics world / not enabled yet) is searched again for floorWaitMs.
                var below = (req.Str("floor") ?? "nearest") == "below";
                var waitMs = Math.Max(0, req.Int("floorWaitMs") ?? 10000);
                var started = Time.realtimeSinceStartup;
                float? floor;
                var tries = 0;
                while (true) {
                    tries++;
                    Physics2D.SyncTransforms();
                    floor = below ? SceneMapCommands.FloorBelow(x!.Value, y.Value + 0.5f, 60f) : SceneMapCommands.NearestFloor(x!.Value, y.Value);
                    if (floor != null || (Time.realtimeSinceStartup - started) * 1000f >= waitMs || req.Cancelled) break;
                    yield return new WaitForSecondsRealtime(0.25f);
                }

                var waited = Math.Round(Time.realtimeSinceStartup - started, 2);
                if (floor == null) {
                    var diag = FloorDiag(x!.Value, y.Value);
                    if (explicitY && req.Bool("fallbackToY") == true) {
                        var why = HeroSpotProblem(hc, x.Value, y.Value);
                        if (why != null) throw new HarnessException("not_found", $"No floor near ({x.Value}, {y.Value}) after {waited} s ({tries} tries; {diag}); the explicit y was not used: {why}");
                        ty = y.Value;
                        applied["floorFallback"] = true;
                        applied["warning"] = $"no floor near ({x.Value}, {y.Value}) after {waited} s ({tries} tries; {diag}): placed at the given y without snapping";
                        Debug.LogWarning("[SSMP-Test-Harness] hero/set: " + (string?) applied["warning"]);
                    } else {
                        throw new HarnessException("not_found", $"No floor near ({x.Value}, {y.Value}) after {waited} s ({tries} tries; {diag})");
                    }
                } else {
                    var col = hc.GetComponent<Collider2D>();
                    var feetOffset = col != null ? hc.transform.position.y - col.bounds.min.y : 1.3f;
                    ty = floor.Value + feetOffset + 0.05f;
                    applied["floorY"] = Shared.Geometry.R(floor.Value);
                    if (tries > 1) applied["floorFoundAfterS"] = waited;
                }
            }

            SetHeroPosition(hc, x!.Value, ty, true);
            applied["position"] = Vec(hc.transform.position);
        }

        req.Result = new JObject { ["applied"] = applied, ["hero"] = HeroStatus() };
    }

    /// <summary>Null when a hero collider fits at (x, y): inside the scene bounds and not overlapping ground; else the reason.</summary>
    internal static string? HeroSpotProblem(HeroController hc, float x, float y) {
        var gm = GM.UnsafeInstance;
        if (gm != null && gm.sceneWidth > 0 && gm.sceneHeight > 0 && (x < 0 || y < 0 || x > gm.sceneWidth || y > gm.sceneHeight))
            return $"({x}, {y}) is outside the scene bounds 0..{gm.sceneWidth} x 0..{gm.sceneHeight}";
        var col = hc.GetComponent<Collider2D>();
        var size = col != null ? (Vector2) col.bounds.size : new Vector2(1f, 2.5f);
        var centerOffset = col != null ? col.bounds.center.y - hc.transform.position.y : 0f;
        Physics2D.SyncTransforms();
        // Only SOLID colliders are terrain (the same filter as the floor search: no triggers). s27 groal: 'Beastling Teleport Region' on a ground layer made every placement at
        // x 60 'inside terrain' although a manual hero/set at the same spot works (the hero falls to the floor); a trigger region does not block the hero.
        var buf = new Collider2D[8];
        var n = Physics2D.OverlapBox(new Vector2(x, y + centerOffset), size * 0.9f, 0f, SceneMapCommands.SolidFilter(), buf);
        for (var i = 0; i < n; i++) if (buf[i] != null && buf[i].enabled && !buf[i].isTrigger) return $"the hero would be inside terrain ('{buf[i].name}')";
        return null;
    }

    /// <summary>What the floor search saw, for the failure message: ground colliders in a box around the column and the transition state.</summary>
    private static string FloorDiag(float x, float y) {
        try {
            var cols = Physics2D.OverlapBoxAll(new Vector2(x, y), new Vector2(2f, 40f), 0f, SceneMapCommands.GroundMask);
            var scene = CurrentScene();
            var gm = GM.UnsafeInstance;
            // solid (non-trigger, enabled) vs trigger colliders, and the nearest few solid ones (name, bounds): settles WHY no standable floor was found (live check).
            var solid = cols.Where(c => c != null && c.enabled && !c.isTrigger).OrderBy(c => Mathf.Abs(c.bounds.max.y - y)).ToList();
            var near = string.Join("; ", solid.Take(4).Select(c => $"'{c.name}' x {c.bounds.min.x:0.#}..{c.bounds.max.x:0.#} y {c.bounds.min.y:0.#}..{c.bounds.max.y:0.#}"));
            return $"scene {scene}, {cols.Length} ground-layer collider(s) within x+-1, y+-20 ({solid.Count} solid, {cols.Count(c => c != null && c.isTrigger)} trigger), gameState {gm?.GameState}" + (near.Length > 0 ? $"; nearest solid: {near}" : "");
        } catch (Exception e) {
            return "diag failed: " + e.Message;
        }
    }

    private JToken HeroDamage(CommandRequest req) {
        RequireCheats();
        var hc = RequireHero();
        var pd = PlayerData.instance;
        var hazard = ParseEnum<HazardType>(req.Str("hazard") ?? "ENEMY");
        var side = ParseEnum<CollisionSide>(req.Str("side") ?? "other");
        GameObject source;
        JObject? enemy = null;
        int? enemyDamage = null;
        if ((req.Str("source") ?? "harness").Equals("enemy", StringComparison.OrdinalIgnoreCase)) {
            // The nearest active enemy hitbox (DamageHero under a HealthManager), as if its contact damage hit us.
            DamageHero? best = null;
            var bestD = float.MaxValue;
            foreach (var dh in UnityEngine.Object.FindObjectsByType<DamageHero>(FindObjectsSortMode.None)) {
                if (dh == null || !dh.isActiveAndEnabled || dh.GetComponentInParent<HealthManager>() == null) continue;
                var d = Vector2.Distance(dh.transform.position, hc.transform.position);
                if (d < bestD) {
                    bestD = d;
                    best = dh;
                }
            }

            if (best == null) throw new HarnessException("not_found", "No active enemy with a DamageHero hitbox in the scene");
            source = best.gameObject;
            enemyDamage = best.damageDealt;
            var hm = best.GetComponentInParent<HealthManager>();
            enemy = new JObject {
                ["name"] = hm.gameObject.name, ["hitbox"] = best.gameObject.name, ["damageDealt"] = best.damageDealt,
                ["distance"] = Math.Round(bestD, 2), ["position"] = Vec(best.transform.position)
            };
            side = best.transform.position.x < hc.transform.position.x ? CollisionSide.left : CollisionSide.right;
        } else {
            if (_damageSource == null) {
                _damageSource = new GameObject("SSMPTestHarness.DamageSource");
                UnityEngine.Object.DontDestroyOnLoad(_damageSource);
            }

            _damageSource.transform.position = hc.transform.position;
            source = _damageSource;
        }

        var amount = req.Int("amount") ?? enemyDamage ?? 1;
        if (amount <= 0) throw new HarnessException("bad_args", "amount must be > 0");
        var before = pd != null ? pd.health : -1;
        var blockedBy = pd != null && pd.isInvincible ? "PlayerData.isInvincible" :
            hc.cState != null && hc.cState.invulnerable ? "cState.invulnerable (i-frames)" : null;

        if (blockedBy == null && GodMode.On) blockedBy = "hero/godmode";
        if (blockedBy == null && !hc.CanTakeDamage()) blockedBy = "CanTakeDamage() false (i-frames, transition, ...)";
        hc.TakeDamage(source, side, amount, hazard);

        return new JObject {
            ["requested"] = amount,
            ["healthBefore"] = before,
            // Health may be reduced asynchronously (damage pipeline/coroutines); poll status for the final value.
            ["healthAfterCall"] = pd != null ? pd.health : -1,
            ["likelyBlockedBy"] = blockedBy,
            ["source"] = enemy ?? (JToken) "harness"
        };
    }

    private static T ParseEnum<T>(string value) where T : struct {
        if (Enum.TryParse<T>(value, true, out var v)) return v;
        throw new HarnessException("bad_args",
            $"'{value}' is not a valid {typeof(T).Name}. Valid: {string.Join(", ", Enum.GetNames(typeof(T)))}");
    }

    // Input -----------------------------------------------------------------------------------------------------------

    private IEnumerator Input(CommandRequest req) {
        if (InputInjector.PatchError != null) {
            throw new HarnessException("input_unavailable", $"Input patch failed: {InputInjector.PatchError}");
        }

        var timeline = req.Args["timeline"] as JArray;
        if (timeline == null) {
            // Shorthand: {action, pressMs}
            var action = req.Str("action") ?? throw new HarnessException("bad_args", "Provide 'timeline' or 'action'");
            timeline = new JArray { new JObject { ["action"] = action, ["pressMs"] = req.Float("pressMs") ?? 100f } };
        }

        var end = InputInjector.Schedule(timeline, req.Bool("clear") ?? false);
        if (req.Bool("wait") ?? true) {
            while (Time.realtimeSinceStartup < end && !req.Cancelled) yield return null;
            // One more frame so the release edge is processed.
            yield return null;
        }

        req.Result = new JObject { ["scheduled"] = timeline.Count, ["hero"] = HeroStatus() };
    }

    // Save / menu -----------------------------------------------------------------------------------------------------

    private IEnumerator SaveLoad(CommandRequest req) {
        var slot = req.Int("slot") ?? throw new HarnessException("bad_args", "Missing 'slot' (1-4)");
        if (!SSMPTestHarness.Shared.SaveSnapshotPolicy.IsSlotNumber(slot)) throw new HarnessException("bad_args", "slot must be 1-4 (hidden test slots: 5-8)");
        var gm = RequireGm();
        if ((req.Bool("skipIfInGame") ?? false) && gm.GameState != GameState.MAIN_MENU && HeroController.UnsafeInstance != null) {
            req.Result = new JObject { ["alreadyInGame"] = true, ["scene"] = CurrentScene(), ["hero"] = HeroStatus() };
            yield break;
        }

        if (gm.GameState != GameState.MAIN_MENU) {
            throw new HarnessException("wrong_state", $"save/load needs the main menu (state is {gm.GameState})");
        }

        if (!SaveGuard.Allowed(_plugin.Ssmp, req, out _) && (req.Bool("ensureMultiplayer") ?? true)) {
            yield return EnsureMultiplayerFolder(req);
        }

        SaveGuard.Require(_plugin.Ssmp, req, _plugin.Log);
        // SSMP swaps the folder asynchronously (every frame, whenever its multiplayer flow ends): confirm it is still the
        // multiplayer folder after two more frames, and check once more immediately before the load call.
        yield return null;
        yield return null;
        SaveGuard.Require(_plugin.Ssmp, req, _plugin.Log);
        // 5..8: decided now (after the folder swap), also when allowDefaultSaves let the guard pass with the default folder.
        HiddenSlots.RequireSlot(_plugin.Ssmp, slot);
        var via = (req.Str("via") ?? "ui").ToLowerInvariant();
        switch (via) {
            case "ui":
                var ui = UIManager.instance ?? throw new HarnessException("not_ready", "UIManager not available");
                ui.UIContinueGame(slot);
                break;
            case "gm":
                gm.LoadGameFromUI(slot);
                break;
            default:
                throw new HarnessException("bad_args", "via must be 'ui' or 'gm'");
        }

        if (!(req.Bool("wait") ?? true)) {
            req.Result = new JObject { ["started"] = true, ["slot"] = slot };
            yield break;
        }

        while (!req.Cancelled) {
            var g = GM.UnsafeInstance;
            if (g != null && g.GameState == GameState.PLAYING && HeroController.UnsafeInstance != null &&
                !g.IsInSceneTransition && g.HasFinishedEnteringScene) {
                break;
            }

            yield return null;
        }

        req.Result = new JObject { ["slot"] = slot, ["scene"] = CurrentScene(), ["hero"] = HeroStatus() };
    }

    /// <summary>Opens SSMP's multiplayer menu (its handler swaps to the multiplayer save folder) and waits for the swap.</summary>
    private IEnumerator EnsureMultiplayerFolder(CommandRequest req) {
        if (!_plugin.Ssmp.Present) yield break; // Require() then refuses
        if (_plugin.Ssmp.MultiplayerMenuOpen() != true) _plugin.Ssmp.OpenMultiplayerMenu();
        var start = Time.realtimeSinceStartup;
        while (!req.Cancelled && Time.realtimeSinceStartup - start < 15f) {
            if (SaveGuard.IsMultiplayerActive(_plugin.Ssmp.SaveInfo())) {
                yield return new WaitForSecondsRealtime(0.5f);
                yield break;
            }

            yield return null;
        }
        // not swapped: SaveGuard.Require throws default_saves_protected next
    }

    private IEnumerator MainMenu(CommandRequest req) {
        var gm = RequireGm();
        if (gm.GameState == GameState.MAIN_MENU) {
            req.Result = new JObject { ["alreadyInMenu"] = true };
            yield break;
        }

        InputInjector.Clear();
        var wait = req.Bool("wait") ?? true;
        // A return is already running: SSMP's own (host left, disconnect), or the one another menu/main call started a moment ago. A second ReturnToMainMenu loads
        // Quit_To_Menu twice and can hang the game, so this call joins it: it waits for the same return (wait=true) instead of issuing its own.
        if (MenuReturnInFlight(gm, out var inFlightStage, out _)) {
            var reached = false;
            if (wait) yield return WaitInFlightReturn(req, 30f, r => reached = r);
            req.Result = new JObject { ["gameState"] = GM.UnsafeInstance?.GameState.ToString(), ["saved"] = false, ["skippedDuplicate"] = true, ["joinedReturn"] = true, ["joinedStage"] = inFlightStage, ["reachedMenu"] = reached };
            yield break;
        }

        yield return TransitionGuard.Wait(req);
        if (GM.UnsafeInstance == null || GM.UnsafeInstance.GameState == GameState.MAIN_MENU || MenuReturnInFlight(gm)) {
            // someone else (SSMP) left for the menu while we waited: join it instead of starting a second return
            var there = false;
            if (wait) yield return WaitInFlightReturn(req, 30f, r => there = r);
            req.Result = new JObject { ["gameState"] = GM.UnsafeInstance?.GameState.ToString(), ["saved"] = false, ["skippedDuplicate"] = true, ["joinedReturn"] = true, ["reachedMenu"] = there };
            yield break;
        }

        var saveRequested = req.Bool("save") ?? true;
        var save = saveRequested && GuardedSave(req);
        // Marked before the first yield: a concurrent menu/main call (any later frame) sees it and joins this return instead of starting a second one or skipping both.
        _plugin.Events.MenuReturn.OwnStart(DateTime.UtcNow);
        gm.StartCoroutine(gm.ReturnToMainMenu(save));
        if (wait) {
            while (!req.Cancelled && (GM.UnsafeInstance == null || GM.UnsafeInstance.GameState != GameState.MAIN_MENU)) {
                yield return null;
            }
        }

        req.Result = new JObject { ["gameState"] = GM.UnsafeInstance?.GameState.ToString(), ["saved"] = save, ["saveSuppressed"] = saveRequested && !save };
    }

    /// <summary>False (and a loud default_save_loaded log) when a save would go to the default folder.</summary>
    private bool GuardedSave(CommandRequest req) {
        if (SaveGuard.Allowed(_plugin.Ssmp, req, out var info)) return true;
        _plugin.Log.LogError($"default_save_loaded: [{req.Command}] a game is loaded from the DEFAULT save folder (saveFolder={info["saveFolder"] ?? "unknown"}); leaving WITHOUT saving");
        _plugin.Events.AddState("default_save_loaded", new JObject { ["command"] = req.Command, ["saveFolder"] = info["saveFolder"], ["scene"] = CurrentScene() });
        return false;
    }

    private static readonly System.Reflection.BindingFlags AnyInstance =
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

    /// <summary>The transition state that decides whether the menu can be reached (for logs and the result).</summary>
    private static JObject TransitionDiagnostics(GM gm) {
        var o = new JObject {
            ["gameState"] = gm.GameState.ToString(), ["scene"] = CurrentScene(),
            ["isInSceneTransition"] = Try(() => gm.IsInSceneTransition),
            ["isLoadingSceneTransition"] = Try(() => gm.IsLoadingSceneTransition),
            ["scenePreloaderPending"] = Try(() => ScenePreloader.HasPendingOperations),
            ["heroTransitionState"] = Try(() => HeroController.UnsafeInstance?.transitionState.ToString()),
            ["timeScale"] = Time.timeScale,
            ["timeControls"] = Try(() => TimeControls()?.Count)
        };
        try {
            if (typeof(GM).GetField("sceneLoad", AnyInstance)?.GetValue(gm) is SceneLoad sl) {
                var h = sl.OperationHandle;
                o["sceneLoad"] = new JObject {
                    ["target"] = sl.TargetSceneName, ["fetchAllowed"] = sl.IsFetchAllowed, ["activationAllowed"] = sl.IsActivationAllowed,
                    ["finished"] = sl.IsFinished, ["waitForFade"] = sl.WaitForFade,
                    ["handleValid"] = h.IsValid(), ["handleDone"] = h.IsValid() ? h.IsDone : null, ["handleStatus"] = h.IsValid() ? h.Status.ToString() : null
                };
            } else {
                o["sceneLoad"] = null;
            }
        } catch (Exception e) {
            o["sceneLoadError"] = e.Message;
        }

        return o;
    }

    /// <summary>
    /// Gentle un-stick: a GameManager.BeginSceneTransitionRoutine that waits for SceneLoadInfo.IsReadyToActivate (or any
    /// SceneLoad whose IsFetchAllowed/IsActivationAllowed stays false) leaves a fetched scene with allowSceneActivation=false.
    /// Unity runs async scene operations in order, so that pending one stalls Quit_To_Menu's load too (ReturnToMainMenu waits
    /// for it forever). Allowing fetch + activation lets it finish, and pending ScenePreloader operations are ended.
    /// </summary>
    private static void AllowPendingSceneLoad(GM gm, JArray steps) {
        try {
            if (typeof(GM).GetField("sceneLoad", AnyInstance)?.GetValue(gm) is SceneLoad { IsFinished: false } sl) {
                sl.IsFetchAllowed = true;
                sl.IsActivationAllowed = true;
                steps.Add($"allowed fetch+activation of the pending SceneLoad({sl.TargetSceneName})");
            }
        } catch (Exception e) {
            steps.Add("allow SceneLoad failed: " + e.Message);
        }

        try {
            if (ScenePreloader.HasPendingOperations) {
                gm.StartCoroutine(ScenePreloader.ForceEndPendingOperations());
                steps.Add("ScenePreloader.ForceEndPendingOperations");
            }
        } catch (Exception e) {
            steps.Add("ForceEndPendingOperations failed: " + e.Message);
        }
    }

    /// <summary>
    /// Hard un-stick: stop every GameManager coroutine (the stuck BeginSceneTransitionRoutine / SceneLoad.BeginRoutine; only
    /// done here because the next step leaves the level anyway), drop the pending SceneLoad (releasing its Addressables handle),
    /// clear the transition flags (sceneLoad, isLoading, IsInSceneTransition, didEmergencyQuit) and the hero's transition state.
    /// </summary>
    private static void ResetTransitionState(GM gm, JArray steps) {
        try {
            gm.StopAllCoroutines();
            steps.Add("GameManager.StopAllCoroutines");
        } catch (Exception e) {
            steps.Add("StopAllCoroutines failed: " + e.Message);
        }

        try {
            if (typeof(GM).GetField("sceneLoad", AnyInstance)?.GetValue(gm) is SceneLoad sl) {
                var h = sl.OperationHandle;
                if (h.IsValid()) {
                    try { UnityEngine.AddressableAssets.Addressables.Release(h); steps.Add("released the pending scene handle"); } catch (Exception e) { steps.Add("release handle failed: " + e.Message); }
                }
            }

            typeof(GM).GetField("sceneLoad", AnyInstance)?.SetValue(gm, null);
            typeof(GM).GetField("isLoading", AnyInstance)?.SetValue(gm, false);
            typeof(GM).GetField("didEmergencyQuit", AnyInstance)?.SetValue(gm, false);
            typeof(GM).GetProperty("IsInSceneTransition", AnyInstance)?.GetSetMethod(true)?.Invoke(gm, new object[] { false });
            typeof(GM).GetProperty("IsWaitingForSceneReady", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                ?.GetSetMethod(true)?.Invoke(null, new object[] { false });
            steps.Add("cleared sceneLoad/isLoading/IsInSceneTransition/didEmergencyQuit");
        } catch (Exception e) {
            steps.Add("reset flags failed: " + e.Message);
        }

        try {
            if (HeroController.UnsafeInstance is { } hero) {
                hero.transitionState = GlobalEnums.HeroTransitionState.WAITING_TO_ENTER_LEVEL;
                steps.Add("hero.transitionState = WAITING_TO_ENTER_LEVEL");
            }
        } catch (Exception e) {
            steps.Add("hero reset failed: " + e.Message);
        }

        try {
            if (Time.timeScale < SSMPTestHarness.Shared.TimeStallPolicy.Threshold) ReleaseStalledTime(gm, steps);
            Time.timeScale = 1f;
            AudioListener.pause = false;
        } catch {
            // ignore
        }
    }

    /// <summary>Active, interactable Selectables under the main menu screen (0 = black/broken main menu without buttons).</summary>
    internal static int? MainMenuButtons() => MainMenuButtonCount();

    private static int? MainMenuButtonCount() {
        try {
            var ui = UIManager._instance;
            if (ui == null || ui.mainMenuScreen == null) return 0;
            var sel = ui.mainMenuScreen.GetComponentsInChildren<UnityEngine.UI.Selectable>(false);
            return sel.Count(x => x != null && x.isActiveAndEnabled && x.interactable);
        } catch {
            return null;
        }
    }

    /// <summary>Active EventSystems in the loaded scenes: more than one ("There can be only one active Event System") breaks menu navigation.</summary>
    internal static int? EventSystemCount() {
        try {
            return UnityEngine.Object.FindObjectsByType<UnityEngine.EventSystems.EventSystem>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
        } catch {
            return null;
        }
    }

    internal static int? UiManagerCount() {
        try {
            return UnityEngine.Object.FindObjectsByType<UIManager>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length;
        } catch {
            return null;
        }
    }

    /// <summary>Broken main menu: no buttons, or duplicate EventSystems / UIManagers.</summary>
    internal static bool? MenuBroken() {
        var buttons = MainMenuButtonCount();
        if (buttons == null) return null;
        return buttons == 0 || (EventSystemCount() ?? 0) > 1 || (UiManagerCount() ?? 0) > 1;
    }

    /// <summary>
    /// Conservative: duplicate EventSystems are only DISABLED (never destroyed) and UIManagers are never touched (destroying
    /// the persistent one breaks UIManager.GoToMainMenu); extra UIManagers are only reported. Returns what was done.
    /// </summary>
    internal static JArray DedupeUi() {
        var removed = new JArray();
        try {
            var keepUi = UIManager._instance;
            foreach (var ui in UnityEngine.Object.FindObjectsByType<UIManager>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                if (ui == null || ui == keepUi || keepUi == null) continue;
                removed.Add($"NOT touched: extra UIManager {ui.gameObject.name} ({ui.gameObject.scene.name})");
            }

            var all = UnityEngine.Object.FindObjectsByType<UnityEngine.EventSystems.EventSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all.Length > 1) {
                var keep = (keepUi != null ? keepUi.GetComponentInChildren<UnityEngine.EventSystems.EventSystem>(true) : null)
                           ?? UnityEngine.EventSystems.EventSystem.current ?? all[0];
                foreach (var es in all) {
                    if (es == null || es == keep || !es.enabled) continue;
                    removed.Add($"disabled EventSystem {es.gameObject.name} ({es.gameObject.scene.name})");
                    es.enabled = false;
                }
            }
        } catch (Exception e) {
            removed.Add("dedupe failed: " + e.Message);
        }

        return removed;
    }

    /// <summary>Back out of SSMP's menus (slot selection, multiplayer menu) and, if the main menu screen is still empty, UIManager.UIGoToMainMenu. Waits up to 5 s for buttons.</summary>
    private bool _menuNre;

    private IEnumerator RepairMenu(JArray steps) {
        var ui = UIManager._instance;
        if (ui == null) { steps.Add("repair: no UIManager"); yield break; }
        try {
            if (_plugin.Ssmp.Present) {
                if (ui.menuState == GlobalEnums.MainMenuState.SAVE_PROFILES) { _plugin.Ssmp.SaveMenuBack(); steps.Add("repair: SSMP slot selection Back"); }
                if (_plugin.Ssmp.MultiplayerMenuOpen() == true) { _plugin.Ssmp.CloseMultiplayerMenu(); steps.Add("repair: closed SSMP multiplayer menu"); }
            }
        } catch (Exception e) {
            steps.Add("repair: SSMP back failed: " + e.Message);
        }

        var t0 = Time.realtimeSinceStartup;
        while (Time.realtimeSinceStartup - t0 < 1.5f && (MainMenuButtonCount() ?? 0) == 0) yield return null;
        if ((MainMenuButtonCount() ?? 0) == 0) {
            try { ui.UIGoToMainMenu(); steps.Add($"repair: UIGoToMainMenu (menuState was {ui.menuState})"); } catch (Exception e) {
                steps.Add("repair: UIGoToMainMenu failed: " + e.GetType().Name + ": " + e.Message);
                if (e is NullReferenceException) { _menuNre = true; steps.Add("repair: NRE in UIManager (broken UI state, not repairable in place): restart needed"); yield break; }
            }
            t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < 5f && (MainMenuButtonCount() ?? 0) == 0) yield return null;
        }

        steps.Add($"repair: mainMenuButtons {MainMenuButtonCount()}, menuState {ui.menuState}");
    }

    private IEnumerator ForceMenu(CommandRequest req) {
        var gm = RequireGm();
        var skippedDuplicate = false;
        if (MenuReturnInFlight(gm)) {
            // Do not issue another ReturnToMainMenu while one is running (double Quit_To_Menu hang): wait for it first.
            skippedDuplicate = true;
            var reached = false;
            yield return WaitInFlightReturn(req, 30f, r => reached = r);
            gm = RequireGm();
            _plugin.Log.LogWarning($"[game/force-menu] SSMP return already in flight: waited, reachedMenu={reached}");
        }

        var before = TransitionDiagnostics(gm);
        // A main menu without buttons / left in a sub-menu (e.g. SSMP's slot selection after a failed host) is repaired here even without reload=true.
        var menuBroken = gm.GameState == GameState.MAIN_MENU && (MenuBroken() == true || (UIManager._instance != null && UIManager._instance.menuState != GlobalEnums.MainMenuState.MAIN_MENU));
        if (gm.GameState == GameState.MAIN_MENU && !(req.Bool("reload") ?? false) && !menuBroken) {
            req.Result = new JObject { ["alreadyInMenu"] = true, ["skippedDuplicate"] = skippedDuplicate, ["before"] = before, ["mainMenuButtons"] = MainMenuButtonCount(), ["eventSystems"] = EventSystemCount() };
            yield break;
        }

        if (gm.GameState == GameState.MAIN_MENU) {
            // reload=true: the menu is up but broken (no buttons): reload Menu_Title and wait until it has buttons.
            var rs = new JArray();
            InputInjector.Clear();
            // First the cheap repair: leave SSMP's menus / slot selection and go back to the main menu screen.
            yield return RepairMenu(rs);
            if (_menuNre) {
                req.Result = new JObject { ["restartNeeded"] = true, ["reason"] = "UIManager.GoToMainMenu throws NullReferenceException", ["steps"] = rs, ["mainMenuButtons"] = MainMenuButtonCount(), ["before"] = before };
                yield break;
            }

            if (!(req.Bool("reload") ?? false) && MenuBroken() != true) {
                req.Result = new JObject { ["repaired"] = true, ["steps"] = rs, ["mainMenuButtons"] = MainMenuButtonCount(), ["eventSystems"] = EventSystemCount(), ["uiManagers"] = UiManagerCount(), ["before"] = before };
                yield break;
            }

            ResetTransitionState(gm, rs);
            try { gm.LoadScene("Menu_Title"); rs.Add("GameManager.LoadScene(Menu_Title)"); } catch (Exception e) { rs.Add("LoadScene failed: " + e.Message); }
            var t0 = Time.realtimeSinceStartup;
            while (!req.Cancelled && Time.realtimeSinceStartup - t0 < 12f && (MainMenuButtonCount() ?? 0) == 0) yield return null;
            // A Menu_Title reload next to the persistent UIManager can leave a second UIManager/EventSystem: remove the duplicates.
            yield return null;
            var removed = DedupeUi();
            foreach (var x in removed) rs.Add("removed duplicate " + x);
            if (removed.Count > 0) _plugin.Log.LogWarning($"[game/force-menu] reload: {string.Join("; ", removed.Select(x => (string?) x))}");
            if ((MainMenuButtonCount() ?? 0) == 0) yield return RepairMenu(rs); // the reload can leave the persistent UIManager in a sub-menu state
            var stillBroken = MenuBroken() == true;
            if (stillBroken) rs.Add("menu still broken after one Menu_Title reload: restart needed (no further repairs attempted)");
            req.Result = new JObject { ["reloaded"] = true, ["restartNeeded"] = stillBroken, ["steps"] = rs, ["mainMenuButtons"] = MainMenuButtonCount(), ["eventSystems"] = EventSystemCount(), ["uiManagers"] = UiManagerCount(), ["removedDuplicates"] = removed, ["before"] = before };
            yield break;
        }

        // let a death/respawn finish first; a game that stays in it is hung, and this command is the way out of that
        yield return TransitionGuard.Wait(req, includeTransition: false, proceedOnTimeout: true);
        InputInjector.Clear();
        var steps = new JArray();
        try {
            TimeManager.DebugTimeScale = 1f;
        } catch {
            // ignore
        }

        ReleaseStalledTime(gm, steps);
        var save = (req.Bool("save") ?? false) && GuardedSave(req);
        var start = Time.realtimeSinceStartup;
        var escalate = (req.Int("escalateMs") ?? 20000) / 1000f;
        // Stage 1: unblock a pending scene load, then the game's own ReturnToMainMenu (no game-state guard). A concurrent menu/main waits for this return.
        _plugin.Events.MenuReturn.OwnStart(DateTime.UtcNow);
        AllowPendingSceneLoad(gm, steps);
        gm.StartCoroutine(gm.ReturnToMainMenu(save, null, false, true));
        steps.Add("ReturnToMainMenu(forceMainMenu)");
        var stage = 1;
        var restartNeeded = false;
        float? noGm = null;
        while (!req.Cancelled) {
            var g = GM.UnsafeInstance;
            if (g != null && g.GameState == GameState.MAIN_MENU) break;
            var t = Time.realtimeSinceStartup - start;
            if (g != null && stage == 1 && t > escalate * 0.4f) {
                // Stage 2: still not there: stop the stuck coroutines, reset the flags, start over.
                stage = 2;
                steps.Add($"t={t:0.0}s still not at the menu: {TransitionDiagnostics(g).ToString(Newtonsoft.Json.Formatting.None)}");
                ResetTransitionState(g, steps);
                g.StartCoroutine(g.ReturnToMainMenu(false, null, false, true));
                steps.Add("ReturnToMainMenu(forceMainMenu) again");
            } else if (g != null && stage == 2 && t > escalate) {
                // Stage 3: the game's emergency path (UIManager.EmergencyReturnToMainMenu).
                stage = 3;
                try {
                    typeof(GM).GetField("didEmergencyQuit", AnyInstance)?.SetValue(g, false);
                    g.DoEmergencyQuit();
                    steps.Add("DoEmergencyQuit");
                } catch (Exception e) {
                    steps.Add("DoEmergencyQuit failed: " + e.Message);
                }
            } else if (stage == 3 && t > escalate * 2.5f) {
                // Not escalating further (no direct scene loads, no object destruction): the instance needs a restart.
                restartNeeded = true;
                steps.Add("still not at the main menu after the emergency return: restart needed");
                break;
            }

            // No GameManager (stuck in Quit_To_Menu without one): nothing here can recover it.
            if (g == null) {
                noGm ??= Time.realtimeSinceStartup;
                if (Time.realtimeSinceStartup - noGm > 8f) {
                    restartNeeded = true;
                    steps.Add($"no GameManager for 8 s (active scene {SceneManager.GetActiveScene().name}): restart needed");
                    break;
                }
            } else {
                noGm = null;
            }

            yield return null;
        }

        yield return null;
        foreach (var x in DedupeUi()) steps.Add("removed duplicate " + x);
        _plugin.Log.LogWarning($"[game/force-menu] from {before.ToString(Newtonsoft.Json.Formatting.None)}: {string.Join(", ", steps.Select(x => (string?) x))}");
        req.Result = new JObject {
            ["before"] = before, ["steps"] = steps, ["stage"] = stage, ["skippedDuplicate"] = skippedDuplicate, ["restartNeeded"] = restartNeeded, ["gameState"] = GM.UnsafeInstance?.GameState.ToString(),
            ["seconds"] = Math.Round(Time.realtimeSinceStartup - start, 1)
        };
    }

    // Time ------------------------------------------------------------------------------------------------------------

    private static System.Collections.IList? TimeControls() =>
        typeof(TimeManager).GetField("_timeControlInstances", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(null) as System.Collections.IList;

    /// <summary>
    /// When Time.timeScale is stalled (see <see cref="TimeStallPolicy"/>), releases every TimeManager time control (a legitimate freeze moment's own later Release is then a no-op)
    /// and resets the manager's scales, so the scene transition's camera-fade timer can run. Returns true when it did something.
    /// </summary>
    private static bool ReleaseStalledTime(GM? gm, JArray steps, bool force = false) {
        try {
            var paused = gm != null && gm.IsGamePaused();
            var cheat = TimeManager.IsCheatMenuOpen;
            if (!force && !SSMPTestHarness.Shared.TimeStallPolicy.IsStalled(Time.timeScale, paused, cheat)) return false;
            var list = TimeControls();
            var n = list?.Count ?? 0;
            if (list != null) foreach (var c in list.Cast<object>().ToList()) (c as TimeManager.TimeControlInstance)?.Release();
            TimeManager.Reset();
            steps.Add($"released {n} stuck time control(s) and reset TimeManager (Time.timeScale was stalled); now {Time.timeScale}");
            return true;
        } catch (Exception e) {
            steps.Add("release time controls failed: " + e.Message);
            return false;
        }
    }

    private JToken TimeRelease(CommandRequest req) {
        var steps = new JArray();
        var before = Time.timeScale;
        var released = ReleaseStalledTime(GM.UnsafeInstance, steps, req.Bool("force") ?? false);
        return new JObject { ["released"] = released, ["timeScaleBefore"] = before, ["timeScale"] = Time.timeScale, ["timeControls"] = TimeControls()?.Count, ["steps"] = steps };
    }

    private JToken TimeScale(CommandRequest req) {
        var scale = req.Float("scale");
        if (scale.HasValue) {
            RequireCheats();
            if (scale.Value < 0.05f || scale.Value > 10f) {
                throw new HarnessException("bad_args", "scale must be between 0.05 and 10");
            }

            TimeManager.DebugTimeScale = scale.Value;
        }

        return new JObject {
            ["debugTimeScale"] = TimeManager.DebugTimeScale,
            ["timeScale"] = Time.timeScale
        };
    }
}
