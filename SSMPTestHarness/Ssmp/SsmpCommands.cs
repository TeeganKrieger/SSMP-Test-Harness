using System;
using System.Collections;
using System.Linq;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Game;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.UI;

namespace SSMPTestHarness.Ssmp;

/// <summary>Commands that drive SSMP (all fail with ssmp_not_present when SSMP is not installed).</summary>
internal sealed class SsmpCommands {
    private readonly HarnessPlugin _plugin;
    private SsmpBridge Ssmp => _plugin.Ssmp;

    public SsmpCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("ssmp/status",
            "SSMP presence, connection, scene host, hosting, multiplayer menu and save folder state.", _ => Ssmp.Status());
        d.RegisterSync("ssmp/username",
            "SSMP settings username of this instance (ModSettings.Username). Args: set? (saves it via ModSettings.Save). Result: username, saved?.",
            req => {
                if (!Ssmp.Present) throw new HarnessException("ssmp_not_present", "SSMP is not installed");
                var set = req.Str("set");
                var saved = string.IsNullOrEmpty(set) ? (bool?) null : Ssmp.PersistUsername(set);
                return new JObject { ["username"] = Ssmp.SettingsUsername(), ["saved"] = saved };
            });
        d.RegisterSync("ssmp/players", "Remote players known to this client (local player excluded).", _ =>
            new JObject {
                ["connected"] = Ssmp.Present && SafeConnected(),
                ["players"] = Ssmp.Players(),
                ["localScene"] = GameCommands.CurrentScene(),
                ["localPosition"] = HeroController.UnsafeInstance != null
                    ? GameCommands.Vec(HeroController.UnsafeInstance.transform.position)
                    : null
            });
        d.Register("ssmp/command",
            "Submit a chat line as the local player (e.g. '/tp host'). Args: text. " +
            "Client commands run locally; anything else is sent to the server as chat, where server commands run.",
            ChatCommand);
        d.Register("ssmp/open-menu",
            "Open SSMP's multiplayer menu from the main menu, exactly like its 'Start Multiplayer' button. Args: wait=true.",
            OpenMenu);
        d.Register("ssmp/close-menu",
            "Leave SSMP's multiplayer menu like pressing Pause in it (switches back to the default save folder).",
            CloseMenu);
        d.Register("ssmp/connect",
            "Connect to an SSMP server. Fails at once with connect_failed (reason, client and server version) when it is refused or times out. " +
            "Needs the stable multiplayer save folder (ssmp/open-menu first, else default_saves_protected). Args: address, port=26960, username, transport=Udp, path=ui|direct, " +
            "slot? (save slot to pick when SSMP shows its slot selection; 5..8 = hidden test slots, see README), newGame=false (the picked slot is empty: start a new game in it), wait=true, " +
            "skipIfConnected=true. path=ui (default) runs SSMP's Connect-button handler (save folder gating included). With world-bound saves slot and newGame are ignored " +
            "(the character is picked, see ssmp/world-pick and ssmp/world-wait).",
            Connect);
        d.Register("ssmp/host",
            "Host an SSMP server in this game and connect to it. Args: slot, username, port=26960, transport=Udp, " +
            "fullSync?, newGame=false, path=ui|direct, wait=true, skipIfConnected=true. path=ui (default, main menu only) runs SSMP's " +
            "Host-button handler and then picks the save slot in SSMP's slot selection; an EMPTY slot is refused unless newGame=true (then a new game " +
            "starts in it, like SSMP's own join with an empty slot: GameManager.profileID = slot, UIManager.StartNewGame) and a slot that holds a save " +
            "is refused with newGame=true (a new game would overwrite it); path=direct raises SSMP's " +
            "host/connect events directly (the old path; also works in-game). With world-bound saves (and fullSync not false) slot and newGame are ignored: " +
            "SSMP picks world and character (ssmp/world-pick before, ssmp/world-wait after).",
            Host);
        d.Register("ssmp/disconnect",
            "Leave the session like SSMP's own return-to-menu path. Args: stopServer=true (also stop a hosted server).",
            Disconnect);
    }

    /// <summary>/tp and /unstick load a scene or end a transition: not while the hero is dead or respawning.</summary>
    private IEnumerator ChatCommand(CommandRequest req) {
        var text = req.RequireStr("text");
        var verb = text.Trim().Split(' ')[0].ToLowerInvariant();
        if (verb == "/tp") yield return Game.TransitionGuard.Wait(req);
        else if (verb == "/unstick") yield return Game.TransitionGuard.Wait(req, includeTransition: false, proceedOnTimeout: true);
        Ssmp.SubmitChat(text);
        req.Result = new JObject { ["submitted"] = text, ["lastEventSeq"] = _plugin.Events.LastSeq };
    }

    /// <summary>Leaving a session can send this game (or the clients) to the menu: a death/respawn finishes first.</summary>
    private IEnumerator Disconnect(CommandRequest req) {
        if (!SafeConnected() && Ssmp.IsHosting() != true) {
            req.Result = new JObject { ["wasConnected"] = false, ["wasHosting"] = false, ["noop"] = true };
            yield break;
        }

        yield return Game.TransitionGuard.Wait(req, includeTransition: false, proceedOnTimeout: true);
        req.Result = Ssmp.Disconnect(req.Bool("stopServer") ?? true);
    }

    private bool SafeConnected() {
        try {
            return Ssmp.IsConnected();
        } catch (HarnessException) {
            return false;
        }
    }

    private static bool AtMainMenu() {
        var gm = GameManager.UnsafeInstance;
        return gm != null && gm.GameState == GameState.MAIN_MENU;
    }

    /// <summary>Number of files of the slot in SSMP's active (multiplayer) save folder; -1 = unknown.</summary>
    private int ActiveSlotFileCount(int slot) {
        try {
            var mp = (string?) Ssmp.SaveInfo()["multiplayerSaveDir"];
            return string.IsNullOrWhiteSpace(mp) ? -1 : SlotFileOps.ListSlotFiles(mp!, slot).Count;
        } catch (Exception) {
            return -1;
        }
    }

    private static bool SaveProfilesShown() {
        var ui = UIManager._instance;
        return ui != null && ui.menuState == MainMenuState.SAVE_PROFILES;
    }

    /// <summary>Hidden slots have no button: LoadedStats when user{N}.dat exists in the multiplayer folder, else Empty. Throws when the folder is unknown.</summary>
    private SaveSlotButton.SaveFileStates HiddenSlotState(int slot) {
        var mp = (string?) Ssmp.SaveInfo()["multiplayerSaveDir"];
        if (string.IsNullOrWhiteSpace(mp)) throw new HarnessException(SaveGuard.Code, $"slot {slot}: SSMP's multiplayer save folder is unknown");
        return System.IO.File.Exists(System.IO.Path.Combine(mp!, SaveSnapshotPolicy.PrimaryFile(slot)))
            ? SaveSlotButton.SaveFileStates.LoadedStats
            : SaveSlotButton.SaveFileStates.Empty;
    }

    private static SaveSlotButton? SlotButton(int slot) {
        var ui = UIManager._instance;
        if (ui == null) return null;
        return slot switch { 1 => ui.slotOne, 2 => ui.slotTwo, 3 => ui.slotThree, 4 => ui.slotFour, _ => null };
    }

    /// <summary>
    /// Until connected. A refusal, a timeout or a failed host ends the wait at once with connect_failed and SSMP's reason. With world-bound saves a refusal
    /// of the world or character ends it too: ssmp/world-wait then reports that one.
    /// </summary>
    private IEnumerator WaitConnected(CommandRequest req, long since, bool worlds) {
        var failure = new ConnectFailure();
        while (!req.Cancelled) {
            foreach (var e in _plugin.Events.Since(since, 5000)) {
                since = (long) e["seq"]!;
                if ((string?) e["kind"] != "ssmp-test") continue;
                var name = (string?) e["name"];
                if (failure.Add(name, e["data"] as JObject)) {
                    var (message, details) = failure.Describe(req.Command, Ssmp.InformationalVersion, Ssmp.ConnectFeedback());
                    // Do not leave the world/character picks of this attempt behind
                    if (worlds) {
                        try {
                            Ssmp.SetWorldPick(null, null, false, null);
                        } catch (HarnessException) {
                            // the failure is what counts
                        }
                    }

                    throw new HarnessException("connect_failed", message, details);
                }

                if (worlds && name is "world_client_refused" or "world_client_timeout" or "world_auto_refused") yield break;
            }

            if (SafeConnected()) yield break;
            yield return null;
        }
    }

    private IEnumerator OpenMenu(CommandRequest req) {
        if (!AtMainMenu()) throw new HarnessException("wrong_state", "The multiplayer menu can only be opened from the main menu");
        if (Ssmp.MultiplayerMenuOpen() != true) Ssmp.OpenMultiplayerMenu();
        if (req.Bool("wait") ?? true) {
            var t0 = Time.realtimeSinceStartup;
            var limit = (req.Int("menuTimeoutMs") ?? 10000) / 1000f;
            while (!req.Cancelled && Ssmp.MultiplayerMenuOpen() != true) {
                if (Time.realtimeSinceStartup - t0 > limit) {
                    throw new HarnessException("menu_broken",
                        $"The SSMP multiplayer menu did not open within {limit:0}s: the main menu is broken (eventSystems {Game.GameCommands.EventSystemCount()}, uiManagers {Game.GameCommands.UiManagerCount()}, buttons {Game.GameCommands.MainMenuButtons()}). Try game/force-menu reload=true, else restart the game.");
                }

                yield return null;
            }
        }

        req.Result = Ssmp.Status();
    }

    private IEnumerator CloseMenu(CommandRequest req) {
        if (Ssmp.MultiplayerMenuOpen() != true) {
            req.Result = new JObject { ["wasOpen"] = false };
            yield break;
        }

        Ssmp.CloseMultiplayerMenu();
        while (!req.Cancelled && Ssmp.MultiplayerMenuOpen() == true) yield return null;
        req.Result = new JObject { ["wasOpen"] = true, ["ssmp"] = Ssmp.Status() };
    }

    /// <summary>Waits for SSMP's save slot selection (after the save folder swap) and picks the slot like a click.</summary>
    private IEnumerator PickSlotWhenShown(CommandRequest req, int slot, float maxSeconds, bool newGame = false) {
        var start = Time.realtimeSinceStartup;
        while (!req.Cancelled && Time.realtimeSinceStartup - start < maxSeconds) {
            if (!AtMainMenu()) yield break; // already entering the game (e.g. full sync)
            if (SaveProfilesShown()) {
                // Wait until the slot's preview has loaded, then check it holds a save.
                var button = SlotButton(slot);
                var stateStart = Time.realtimeSinceStartup;
                while (button != null && !req.Cancelled && Time.realtimeSinceStartup - stateStart < 10f &&
                       button.saveFileState is SaveSlotButton.SaveFileStates.NotStarted
                           or SaveSlotButton.SaveFileStates.OperationInProgress) {
                    yield return null;
                }

                yield return new WaitForSecondsRealtime(0.5f);
                // The hidden slots have no button: the primary file on disk decides.
                var state = button != null ? button.saveFileState
                    : SaveSnapshotPolicy.IsHiddenSlot(slot) ? HiddenSlotState(slot)
                    : SaveSlotButton.SaveFileStates.LoadedStats;
                if (newGame) {
                    // Only an empty slot starts a new game; a slot with a save is never overwritten.
                    if (state != SaveSlotButton.SaveFileStates.Empty) {
                        // the button may show a save that is no longer there (cached preview): the files decide
                        var files = ActiveSlotFileCount(slot);
                        if (SlotStatePolicy.CacheIsStale(state == SaveSlotButton.SaveFileStates.Empty, files)) {
                            _plugin.Log.LogWarning($"Slot {slot} button says {state} but the active folder holds no file of it: rescanning the slots");
                            SaveSnapshotCommands.ClearSlotCaches();
                            var rescan = Time.realtimeSinceStartup;
                            do {
                                yield return null;
                            } while (button != null && !req.Cancelled && Time.realtimeSinceStartup - rescan < 5f &&
                                     button.saveFileState is SaveSlotButton.SaveFileStates.NotStarted or SaveSlotButton.SaveFileStates.OperationInProgress);
                            yield return new WaitForSecondsRealtime(0.3f);
                            state = button != null ? button.saveFileState : SaveSlotButton.SaveFileStates.Empty;
                            if (state != SaveSlotButton.SaveFileStates.Empty) {
                                _plugin.Log.LogWarning($"Slot {slot} button still says {state} after the rescan; no files on disk, so it is treated as empty");
                                state = SaveSlotButton.SaveFileStates.Empty;
                            }
                        }
                    }

                    if (state != SaveSlotButton.SaveFileStates.Empty) {
                        Ssmp.SaveMenuBack();
                        throw new HarnessException("slot_not_empty",
                            $"newGame=true needs an empty slot, slot {slot} is {state} in the active (multiplayer) save folder (save/empty-slot moves a slot's files away, nothing is deleted).",
                            new JObject { ["saveFolder"] = Ssmp.SaveInfo()["saveDir"] });
                    }

                    SaveGuard.Require(Ssmp, req, _plugin.Log);
                    HiddenSlots.RequireSlot(Ssmp, slot);
                    if (AtMainMenu()) {
                        // what SSMP's own join with an empty slot does (UiManager.JoinWithSlotOverride): the game's StartNewGame hook then reports the slot as selected
                        GameManager.SilentInstance.profileID = slot;
                        UIManager._instance.StartNewGame();
                    }

                    yield break;
                }

                if (state != SaveSlotButton.SaveFileStates.LoadedStats) {
                    // Back out of SSMP's slot selection like its Back button, so the menus stay consistent.
                    Ssmp.SaveMenuBack();
                    throw new HarnessException("slot_unusable",
                        $"Save slot {slot} is {state} in the active (multiplayer) save folder. Import saves " +
                        "(importAnswer=yes in the flows, or '/mpsaves import'), pick another slot" + (state == SaveSlotButton.SaveFileStates.Empty ? ", or newGame=true to start a new game in the empty slot." : "."),
                        new JObject { ["saveFolder"] = Ssmp.SaveInfo()["saveDir"] });
                }

                SaveGuard.Require(Ssmp, req, _plugin.Log);
                HiddenSlots.RequireSlot(Ssmp, slot);
                if (AtMainMenu()) UIManager._instance.UIContinueGame(slot);
                yield break;
            }

            yield return null;
        }

        // Do not leave the menu half-open (slot selection / multiplayer menu): that left the main menu with 0 buttons.
        var ui = UIManager._instance;
        var diag = $"menuState {ui?.menuState}, multiplayerMenuOpen {Ssmp.MultiplayerMenuOpen()}, buttons {Game.GameCommands.MainMenuButtons()}, connected {SafeConnected()}";
        try {
            if (AtMainMenu() && SaveProfilesShown()) Ssmp.SaveMenuBack();
            if (AtMainMenu() && Ssmp.MultiplayerMenuOpen() == true) Ssmp.CloseMultiplayerMenu();
        } catch (HarnessException) {
            // best effort
        }

        throw new HarnessException("timeout", $"SSMP's save slot selection did not appear within {maxSeconds:0}s ({diag}); backed out of the SSMP menus");
    }

    private IEnumerator Connect(CommandRequest req) {
        var address = req.RequireStr("address");
        var port = req.Int("port") ?? 26960;
        var username = req.Str("username");
        if (string.IsNullOrEmpty(username)) username = Ssmp.SettingsUsername() ?? throw new HarnessException("bad_args", "username not given and SSMP's settings have none");
        var transport = req.Str("transport") ?? "Udp";
        var slot = req.Int("slot");
        var path = (req.Str("path") ?? "ui").ToLowerInvariant();
        var newGame = req.Bool("newGame") ?? false;

        if ((req.Bool("skipIfConnected") ?? true) && SafeConnected()) {
            var already = Ssmp.Status();
            already["alreadyConnected"] = true;
            req.Result = already;
            yield break;
        }

        // World-bound saves: no slot is picked. A server without full sync would still ask for one.
        var worlds = Ssmp.WorldSaves && (req.Bool("fullSync") ?? true);
        if (worlds) slot = null;
        if (slot.HasValue) HiddenSlots.RequireSlot(Ssmp, slot.Value);
        var since = _plugin.Events.LastSeq;
        if (path == "ui") Ssmp.ConnectViaUi(address, port, username, transport);
        else if (path == "direct") Ssmp.Connect(address, port, username, transport);
        else throw new HarnessException("bad_args", "path must be 'ui' or 'direct'");

        if (!(req.Bool("wait") ?? true)) {
            req.Result = new JObject { ["started"] = true, ["path"] = path, ["lastEventSeqBefore"] = since };
            yield break;
        }

        yield return WaitConnected(req, since, worlds);

        // Without full synchronisation SSMP shows its save slot selection after connecting; pick the slot if given.
        if (slot.HasValue && AtMainMenu()) {
            yield return PickSlotWhenShown(req, slot.Value, 20f, newGame);
        }

        var result = Ssmp.Status();
        result["path"] = path;
        result["lastEventSeqBefore"] = since;
        req.Result = result;
    }

    private IEnumerator Host(CommandRequest req) {
        var port = req.Int("port") ?? 26960;
        var username = req.Str("username");
        if (string.IsNullOrEmpty(username)) username = Ssmp.SettingsUsername() ?? throw new HarnessException("bad_args", "username not given and SSMP's settings have none");
        var transport = req.Str("transport") ?? "Udp";
        var slot = req.Int("slot");
        var path = (req.Str("path") ?? "ui").ToLowerInvariant();
        var newGame = req.Bool("newGame") ?? false;
        if (newGame && path != "ui") throw new HarnessException("bad_args", "newGame=true works with path=ui only");

        if ((req.Bool("skipIfConnected") ?? true) && SafeConnected()) {
            var already = Ssmp.Status();
            already["alreadyConnected"] = true;
            req.Result = already;
            yield break;
        }

        var fullSync = req.Bool("fullSync");
        var worlds = Ssmp.WorldSaves && (fullSync ?? Ssmp.GetFullSync() ?? true);
        if (worlds) {
            slot = null;
            if (path == "direct" && AtMainMenu()) throw new HarnessException("wrong_state", "With world-bound saves host from the main menu with path=ui");
        }

        if (slot.HasValue) HiddenSlots.RequireSlot(Ssmp, slot.Value);
        var since = _plugin.Events.LastSeq;
        if (fullSync.HasValue) Ssmp.SetFullSync(fullSync.Value);

        // The UI path needs the main menu (SSMP refuses hosting from a single-player game).
        if (path == "ui" && !AtMainMenu()) {
            throw new HarnessException("wrong_state",
                "path=ui hosts from the main menu only; use path=direct to host from inside a game");
        }

        switch (path) {
            case "ui":
                if (!slot.HasValue && !worlds) throw new HarnessException("bad_args", "path=ui needs 'slot'");
                Ssmp.HostViaUi(port, username, transport);
                if (!worlds) yield return PickSlotWhenShown(req, slot!.Value, 25f, newGame);
                break;
            case "direct":
                if (AtMainMenu()) {
                    if (!slot.HasValue) {
                        throw new HarnessException("bad_args", "At the main menu, ssmp/host needs 'slot' (save to host)");
                    }

                    SaveGuard.Require(Ssmp, req, _plugin.Log);
                    UIManager._instance.UIContinueGame(slot.Value);
                }

                Ssmp.Host(port, username, transport);
                break;
            default:
                throw new HarnessException("bad_args", "path must be 'ui' or 'direct'");
        }

        if (req.Bool("wait") ?? true) {
            yield return WaitConnected(req, since, worlds);
        }

        var result = Ssmp.Status();
        result["path"] = path;
        result["lastEventSeqBefore"] = since;
        req.Result = result;
    }
}
