using System;
using System.Collections;
using System.Reflection;
using BepInEx.Bootstrap;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Ssmp;

/// <summary>
/// Reflection-only integration with SSMP (soft dependency; no compile-time reference).
///
/// Public API used (SSMP.Api.Client.IClientManager, implemented by SSMP.Game.Client.ClientManager):
///   Players (IClientPlayer: Id, Username, IsInLocalScene, PlayerObject, Team, SkinId, CrestType), Username,
///   Disconnect().
/// SSMP's public API offers no way to obtain the IClientApi without registering an addon (which needs a compile-time
/// reference), nor to connect, host, or submit chat input. Those use internals, reached from the plugin instance:
///   SSMPPlugin._gameManager (SSMP.Game.GameManager, created when the main menu is first reached)
///     ._clientManager (ClientManager): ._netClient.IsConnected, ._entityManager.IsSceneHost/ActiveEntities,
///                                      OnChatInput(string) — the exact handler the chat box invokes
///     ._uiManager (UiManager): RequestClientConnectEvent / RequestServerStartHostEvent — the events the
///                              multiplayer menu raises for "Connect" / "Host".
/// Every access is guarded; a changed SSMP internal surfaces as error code "ssmp_api_changed".
/// </summary>
internal sealed class SsmpBridge {
    /// <summary>The plugin ID since SSMP-Resynced 0.4.0, and the one before.</summary>
    public const string NewGuid = "ssmp_resynced", OldGuid = "ssmp";
    public static string SsmpGuid => Chainloader.PluginInfos.ContainsKey(NewGuid) ? NewGuid : OldGuid;
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public bool Present => Chainloader.PluginInfos.ContainsKey(SsmpGuid);

    public string? Version =>
        Chainloader.PluginInfos.TryGetValue(SsmpGuid, out var info) ? info.Metadata.Version.ToString() : null;

    /// <summary>AssemblyInformationalVersion of the SSMP assembly ("0.3.2.0+b0a4f80", "-dirty" appended for uncommitted builds; builds before SSMP b0a4f80 have no "+commit").</summary>
    public string? InformationalVersion {
        get {
            try {
                if (!Chainloader.PluginInfos.TryGetValue(SsmpGuid, out var info)) return null;
                var asm = info.Instance?.GetType().Assembly;
                return asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            } catch {
                return null;
            }
        }
    }

    // Reflection helpers -------------------------------------------------------------------------------------------

    private static object? Get(object? target, string member) {
        if (target == null) return null;
        var type = target.GetType();
        while (type != null) {
            var field = type.GetField(member, All | BindingFlags.DeclaredOnly);
            if (field != null) return field.GetValue(target);
            var prop = type.GetProperty(member, All | BindingFlags.DeclaredOnly);
            if (prop != null && prop.GetIndexParameters().Length == 0) return prop.GetValue(target);
            type = type.BaseType;
        }

        throw new HarnessException("ssmp_api_changed", $"SSMP member '{target.GetType().FullName}.{member}' not found");
    }

    private static T? GetAs<T>(object? target, string member) {
        var v = Get(target, member);
        return v is T t ? t : default;
    }

    private static object? Invoke(object target, string method, params object?[] args) {
        var m = target.GetType().GetMethod(method, All);
        if (m == null) {
            throw new HarnessException("ssmp_api_changed",
                $"SSMP method '{target.GetType().FullName}.{method}' not found");
        }

        try {
            return m.Invoke(target, args);
        } catch (TargetInvocationException e) when (e.InnerException != null) {
            throw new HarnessException("ssmp_error",
                $"SSMP {method} threw {e.InnerException.GetType().Name}: {e.InnerException.Message}");
        }
    }

    private object RequirePlugin() {
        if (!Chainloader.PluginInfos.TryGetValue(SsmpGuid, out var info) || info.Instance == null) {
            throw new HarnessException("ssmp_not_present", "SSMP is not installed/loaded");
        }

        return info.Instance;
    }

    /// <summary>SSMP.Game.GameManager, or null before SSMP initialized (it initializes at the first main menu).</summary>
    private object? GameManager => Present ? Get(RequirePlugin(), "_gameManager") : null;

    private object RequireGameManager() =>
        GameManager ?? throw new HarnessException("ssmp_not_initialized",
            "SSMP has not initialized yet (it initializes when the main menu is first shown)");

    private object RequireClientManager() =>
        Get(RequireGameManager(), "_clientManager") ??
        throw new HarnessException("ssmp_api_changed", "SSMP client manager is null");

    private object RequireUiManager() =>
        Get(RequireGameManager(), "_uiManager") ??
        throw new HarnessException("ssmp_api_changed", "SSMP UI manager is null");

    // Queries ---------------------------------------------------------------------------------------------------------

    public bool IsConnected() {
        var net = Get(RequireClientManager(), "_netClient");
        return GetAs<bool>(net, "IsConnected");
    }

    public bool? IsSceneHost() {
        var em = Get(RequireClientManager(), "_entityManager");
        return em == null ? null : GetAs<bool>(em, "IsSceneHost");
    }

    public JObject Status() {
        var status = new JObject {
            ["present"] = Present, ["version"] = Version, ["informationalVersion"] = InformationalVersion, ["connected"] = false, ["hostingServer"] = false,
            ["saveFolder"] = null, ["multiplayerMenuOpen"] = false
        };
        if (!Present) return status;
        try {
            var gm = GameManager;
            status["initialized"] = gm != null;
            if (gm == null) return status;
            var cm = RequireClientManager();
            var connected = IsConnected();
            status["connected"] = connected;
            status["isSceneHost"] = connected ? IsSceneHost() : null;
            string? username = null;
            try {
                username = GetAs<string>(cm, "_username");
            } catch (HarnessException) {
                // ignore
            }

            status["username"] = username;
            status["playerCount"] = connected ? Players().Count : 0;
            status["fullSyncSetting"] = GetFullSync();
            status["multiplayerMenuOpen"] = MultiplayerMenuOpen();
            foreach (var kv in SaveInfo()) status[kv.Key] = kv.Value;
            status["worlds"] = WorldSaves;
            if (WorldSaves) status["world"] = WorldInfo();
            try {
                var server = Get(gm, "_serverManager");
                // ServerManager.NetServer.IsStarted: true when this game instance hosts the SSMP server.
                status["hostingServer"] = TryBool(Get(server, "NetServer"), "IsStarted");
            } catch (HarnessException) {
                // ignore: optional
            }
        } catch (HarnessException e) {
            status["error"] = e.Message;
        }

        return status;
    }

    private static bool? TryBool(object? target, string member) {
        try {
            return target == null ? null : Get(target, member) as bool?;
        } catch (HarnessException) {
            return null;
        }
    }

    /// <summary>Remote players known to the local client (SSMP does not include the local player).</summary>
    public JArray Players() {
        var result = new JArray();
        if (!Present || GameManager == null) return result;
        var players = Get(RequireClientManager(), "Players") as IEnumerable;
        if (players == null) return result;
        foreach (var p in players) {
            if (p == null) continue;
            var obj = new JObject {
                ["id"] = JToken.FromObject(Get(p, "Id") ?? 0),
                ["username"] = Get(p, "Username")?.ToString(),
                ["isInLocalScene"] = GetAs<bool>(p, "IsInLocalScene"),
                ["team"] = Get(p, "Team")?.ToString(),
                ["skinId"] = JToken.FromObject(Get(p, "SkinId") ?? 0),
                ["crest"] = Get(p, "CrestType")?.ToString()
            };
            var go = Get(p, "PlayerObject") as GameObject;
            if (go != null) {
                var pos = go.transform.position;
                obj["position"] = new JObject { ["x"] = pos.x, ["y"] = pos.y };
                obj["active"] = go.activeInHierarchy;
            }

            result.Add(obj);
        }

        return result;
    }

    /// <summary>A remote player as the companion needs it (no JSON, cheap enough for a few calls per second).</summary>
    public readonly struct RemoteInfo {
        public RemoteInfo(ushort id, string name, bool inScene, GameObject? obj) { Id = id; Name = name; InScene = inScene; Obj = obj; }
        public ushort Id { get; }
        public string Name { get; }
        public bool InScene { get; }
        public GameObject? Obj { get; }
    }

    /// <summary>The remote player to follow: by username (case-insensitive), else the first one in this scene, else the first one. False when there is none.</summary>
    public bool TryFindRemote(string? username, out RemoteInfo info) {
        info = default;
        if (!Present || GameManager == null) return false;
        if (Get(RequireClientManager(), "Players") is not IEnumerable players) return false;
        RemoteInfo? first = null, firstInScene = null;
        foreach (var p in players) {
            if (p == null) continue;
            var go = Get(p, "PlayerObject") as GameObject;
            var cur = new RemoteInfo((ushort) (Get(p, "Id") ?? (ushort) 0), Get(p, "Username")?.ToString() ?? "", GetAs<bool>(p, "IsInLocalScene"), go);
            if (!string.IsNullOrEmpty(username)) {
                if (string.Equals(cur.Name, username, StringComparison.OrdinalIgnoreCase)) { info = cur; return true; }
                continue;
            }

            first ??= cur;
            if (cur.InScene && firstInScene == null) firstInScene = cur;
        }

        var pick = firstInScene ?? first;
        if (pick == null) return false;
        info = pick.Value;
        return true;
    }

    /// <summary>Maps game objects of SSMP-synchronised entities to their entity ids (host and client objects).</summary>
    public System.Collections.Generic.Dictionary<GameObject, (ushort id, string role, string type)> EntityMap() {
        var map = new System.Collections.Generic.Dictionary<GameObject, (ushort, string, string)>();
        if (!Present || GameManager == null) return map;
        try {
            var em = Get(RequireClientManager(), "_entityManager");
            if (Get(em, "ActiveEntities") is not IEnumerable entities) return map;
            foreach (var entity in entities) {
                if (entity == null) continue;
                var id = (ushort) (Get(entity, "Id") ?? (ushort) 0);
                var type = Get(entity, "Type")?.ToString() ?? "";
                var pair = Get(entity, "Object");
                if (Get(pair, "Host") is GameObject host && host != null) map[host] = (id, "host", type);
                if (Get(pair, "Client") is GameObject client && client != null) map[client] = (id, "client", type);
            }
        } catch (HarnessException) {
            // entity mapping is best effort
        }

        return map;
    }

    // Actions -------------------------------------------------------------------------------------------------------

    /// <summary>Submits text exactly as if typed into SSMP's chat box (commands are processed locally first,
    /// otherwise sent to the server, where server commands such as /tp are handled).</summary>
    public void SubmitChat(string message) {
        Invoke(RequireClientManager(), "OnChatInput", message);
    }

    /// <summary>
    /// Mirrors SSMP's own "leave" path (UiManager.OnReturnToMainMenu): raise RequestClientDisconnectEvent and, unless
    /// <paramref name="stopServer"/> is false, RequestServerStopHostEvent (stops the in-game hosted server, leaves a
    /// Steam lobby). Falls back to ClientManager.Disconnect() if the events have no subscribers.
    /// </summary>
    public JObject Disconnect(bool stopServer) {
        var ui = RequireUiManager();
        var result = new JObject { ["wasConnected"] = IsConnected(), ["wasHosting"] = IsHosting() };
        var disconnect = TryGetEventDelegate(ui, "RequestClientDisconnectEvent");
        if (disconnect != null) InvokeDelegate(disconnect);
        else Invoke(RequireClientManager(), "Disconnect");
        if (stopServer) {
            var stop = TryGetEventDelegate(ui, "RequestServerStopHostEvent");
            if (stop != null) InvokeDelegate(stop);
            result["stopServerRaised"] = stop != null;
        }

        return result;
    }

    public bool? IsHosting() {
        try {
            var server = Get(RequireGameManager(), "_serverManager");
            return TryBool(Get(server, "NetServer"), "IsStarted");
        } catch (HarnessException) {
            return null;
        }
    }

    // UI button paths ----------------------------------------------------------------------------------------------

    /// <summary>Same as clicking the main menu's "Start Multiplayer" button (UiManager.OnMultiplayerMenuRequested).</summary>
    public void OpenMultiplayerMenu() => Invoke(RequireUiManager(), "OnMultiplayerMenuRequested");

    /// <summary>Same as pressing Pause/Escape in the multiplayer menu (UiManager.HandlePauseKey).</summary>
    public void CloseMultiplayerMenu() => Invoke(RequireUiManager(), "HandlePauseKey");

    /// <summary>Same as SSMP's Back button on its save slot selection (UiManager.OnSaveMenuBackPressed).</summary>
    public void SaveMenuBack() {
        try {
            Invoke(RequireUiManager(), "OnSaveMenuBackPressed");
        } catch (HarnessException) {
            // best effort
        }
    }

    /// <summary>Whether SSMP's multiplayer menu (connect group) is shown.</summary>
    public bool? MultiplayerMenuOpen() {
        try {
            var group = Get(RequireUiManager(), "_connectGroup");
            return group == null ? null : Invoke(group, "IsActive") as bool?;
        } catch (HarnessException) {
            return null;
        }
    }

    /// <summary>What the multiplayer menu's Host button raises (UiManager.OnStartHostRequested): save-folder
    /// gating, then SSMP's save slot selection; the server starts once a slot is chosen.</summary>
    public void HostViaUi(int port, string username, string transport) {
        var ui = RequireUiManager();
        PersistUsername(username);
        var m = FindMethod(ui, "OnStartHostRequested");
        var t = ParseEnum(m.GetParameters()[3].ParameterType, transport);
        InvokeMethod(ui, m, "", port, username, t, null);
    }

    /// <summary>What the multiplayer menu's Connect button raises (UiManager.OnConnectRequested).</summary>
    public void ConnectViaUi(string address, int port, string username, string transport) {
        var ui = RequireUiManager();
        PersistUsername(username);
        var m = FindMethod(ui, "OnConnectRequested");
        var t = ParseEnum(m.GetParameters()[3].ParameterType, transport);
        InvokeMethod(ui, m, address, port, username, t, null);
    }

    /// <summary>The text under the multiplayer menu's buttons (why a connect failed), null when there is none.</summary>
    public string? ConnectFeedback() {
        try {
            var text = Get(Get(RequireUiManager(), "_connectInterface"), "_feedbackText");
            var value = text?.GetType().GetProperty("text")?.GetValue(text) as string;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>The username in this instance's SSMP settings (ModSettings.Username), null if unavailable.</summary>
    public string? SettingsUsername() {
        try {
            var settings = Get(RequireUiManager(), "_modSettings") ?? Get(RequireClientManager(), "_modSettings");
            var v = settings?.GetType().GetProperty("Username", All)?.GetValue(settings) as string;
            return string.IsNullOrEmpty(v) ? null : v;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// What SSMP's own Connect/Host buttons do before raising the request (ConnectInterface.SaveConnectionSettings):
    /// ModSettings.Username = name; ModSettings.Save() (this instance slot's settings file), so that later menu-only
    /// actions (and the multiplayer menu's username field) use the name. The harness invokes the UiManager handlers
    /// directly, which skips that, so a copy keeps the username it was created with. Also fills the menu's input field.
    /// Best effort; returns whether the setting was saved.
    /// </summary>
    public bool PersistUsername(string? username) {
        if (string.IsNullOrEmpty(username)) return false;
        try {
            var settings = Get(RequireUiManager(), "_modSettings") ?? Get(RequireClientManager(), "_modSettings");
            var prop = settings?.GetType().GetProperty("Username", All);
            if (settings == null || prop == null) return false;
            prop.SetValue(settings, username);
            Invoke(settings, "Save");
            try {
                var input = Get(Get(RequireUiManager(), "_connectInterface"), "_usernameInput");
                if (input != null) Invoke(input, "SetInput", username);
            } catch {
                // cosmetic
            }

            return true;
        } catch (Exception) {
            return false;
        }
    }

    private static MethodInfo FindMethod(object target, string name) =>
        target.GetType().GetMethod(name, All) ??
        throw new HarnessException("ssmp_api_changed", $"SSMP method '{target.GetType().FullName}.{name}' not found");

    private static object? InvokeMethod(object target, MethodInfo m, params object?[] args) {
        try {
            return m.Invoke(target, args);
        } catch (TargetInvocationException e) when (e.InnerException != null) {
            throw new HarnessException("ssmp_error",
                $"SSMP {m.Name} threw {e.InnerException.GetType().Name}: {e.InnerException.Message}");
        }
    }

    // World-bound saves (mod branch feat/worlds) ---------------------------------------------------------------------

    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private Type? ModType(string name) => Present ? RequirePlugin().GetType().Assembly.GetType(name) : null;

    /// <summary>Whether this SSMP build has world-bound saves.</summary>
    public bool WorldSaves => ModType("SSMP.Game.Client.World.WorldSession") != null;

    private object ModSettings() =>
        Get(RequireClientManager(), "_modSettings") ?? throw new HarnessException("ssmp_api_changed", "SSMP mod settings are null");

    /// <summary>Set (null = the normal folder) the own folder of worlds; false = the mod has no such setting.</summary>
    public bool SetDevWorldsFolder(string? name) {
        var settings = ModSettings();
        var prop = settings.GetType().GetProperty("DevWorldsFolder", All);
        prop?.SetValue(settings, name);
        return prop != null;
    }

    public JObject SetWorldPick(string? world, string? character, bool setFolder, string? folder) {
        var settings = ModSettings();
        var type = settings.GetType();
        var worldProp = type.GetProperty("World", All);
        var characterProp = type.GetProperty("Character", All);
        if (worldProp == null || characterProp == null) throw new HarnessException("ssmp_api_changed", "ModSettings.World/.Character not found");
        worldProp.SetValue(settings, world);
        characterProp.SetValue(settings, character);
        // A stored /joinslot alone already makes SSMP pick without its menus
        var joinSlot = type.GetProperty("JoinSlot", All);
        if (joinSlot?.GetValue(settings) != null) {
            joinSlot.SetValue(settings, null);
            Invoke(settings, "Save");
        }

        var supported = type.GetProperty("DevWorldsFolder", All) != null;
        if (setFolder) SetDevWorldsFolder(folder);
        var options = ModType("SSMP.Util.LaunchOptions");
        return new JObject {
            ["world"] = world, ["character"] = character, ["devFolderSupported"] = supported,
            ["devFolder"] = type.GetProperty("DevWorldsFolder", All)?.GetValue(settings) as string,
            ["launchWorld"] = options?.GetProperty("World", AnyStatic)?.GetValue(null) as string,
            ["launchCharacter"] = options?.GetProperty("Character", AnyStatic)?.GetValue(null) as string
        };
    }

    public string ConvertWorld(string name, int hostSlot, string hostCharacter, int guestSlot, string guestCharacter, bool replace) {
        var method = ModType("SSMP.Game.Client.World.WorldConvert")?.GetMethod("Run", AnyStatic) ??
                     throw new HarnessException("no_world_saves", "This SSMP build has no WorldConvert");
        try {
            return (string) method.Invoke(null, new object[] { name, hostSlot, hostCharacter, guestSlot, guestCharacter, replace })!;
        } catch (TargetInvocationException e) when (e.InnerException != null) {
            throw new HarnessException("ssmp_error", $"WorldConvert threw {e.InnerException.GetType().Name}: {e.InnerException.Message}");
        }
    }

    /// <summary>The folder of the world the hosted server has open, and the world and character of this client's session.</summary>
    public JObject? WorldInfo() {
        if (!WorldSaves || GameManager == null) return null;
        var info = new JObject();
        try {
            var worlds = Get(Get(GameManager, "_serverManager"), "Worlds");
            info["hostedFolder"] = Get(worlds, "Folder") as string;
            var session = Get(RequireClientManager(), "_worldSession");
            info["worldId"] = Get(session, "_worldId") as string;
            info["characterId"] = Get(session, "_characterId") as string;
            info["state"] = Get(session, "_state")?.ToString();
        } catch (HarnessException e) {
            info["error"] = e.Message;
        }

        return info;
    }

    /// <summary>Separate multiplayer save folder state (SSMP.Game.Client.Save.MultiplayerSaveLocation).</summary>
    public JObject SaveInfo() {
        var info = new JObject();
        try {
            var asm = RequirePlugin().GetType().Assembly;
            var loc = asm.GetType("SSMP.Game.Client.Save.MultiplayerSaveLocation");
            if (loc != null) {
                var active = loc.GetProperty("IsMultiplayerActive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?.GetValue(null) as bool?;
                info["saveFolder"] = active == null ? null : active.Value ? "multiplayer" : "default";
                // Whether SSMP currently wants the multiplayer folder (false = a swap back to the default folder is pending/at hand).
                info["wantMultiplayer"] = loc.GetField("_wantMultiplayer", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as bool?;
                info["saveDir"] = loc.GetProperty("ActiveSaveDirPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?.GetValue(null) as string;
                // The real default folder (SSMP swaps DesktopPlatform.saveDirPath while connected): GetUnswappedSaveDirPath.
                try {
                    var unswapped = loc.GetMethod("GetUnswappedSaveDirPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (unswapped != null && Platform.Current is DesktopPlatform dp) info["defaultSaveDir"] = unswapped.Invoke(null, new object[] { dp }) as string;
                } catch (Exception) { /* optional */ }
                info["multiplayerSaveDir"] = loc.GetProperty("MultiplayerSaveDirPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?.GetValue(null) as string;
            }

            var settings = GameManager != null ? Get(RequireClientManager(), "_modSettings") : null;
            if (settings != null) {
                // Builds without the setting always separate the saves. The guard still asks for the active folder itself
                var separate = settings.GetType().GetProperty("SeparateMultiplayerSaves", All);
                info["separateSaves"] = separate == null ? true : separate.GetValue(settings) as bool?;
                info["importPrompted"] = settings.GetType().GetProperty("MultiplayerSaveImportPrompted", All)?.GetValue(settings) as bool?;
            }
        } catch (Exception e) when (e is HarnessException or TargetInvocationException) {
            info["error"] = e.Message;
        }

        return info;
    }

    /// <summary>Raises UiManager.RequestClientConnectEvent like the multiplayer menu's Connect button.</summary>
    public void Connect(string address, int port, string username, string transport) {
        PersistUsername(username);
        var ui = RequireUiManager();
        var del = GetEventDelegate(ui, "RequestClientConnectEvent");
        var ps = del.Method.GetParameters();
        // (string address, int port, string username, TransportType transportType, bool autoConnect, string? fallback)
        if (ps.Length != 6) throw new HarnessException("ssmp_api_changed", "RequestClientConnectEvent signature changed");
        var transportValue = ParseEnum(ps[3].ParameterType, transport);
        InvokeDelegate(del, address, port, username, transportValue, false, null);
    }

    /// <summary>Raises RequestServerStartHostEvent then RequestClientConnectEvent(localhost, autoConnect: true),
    /// which is what SSMP's UI does once a save slot was selected for hosting.</summary>
    public void Host(int port, string username, string transport) {
        PersistUsername(username);
        var ui = RequireUiManager();
        var startHost = GetEventDelegate(ui, "RequestServerStartHostEvent");
        var connect = GetEventDelegate(ui, "RequestClientConnectEvent");
        var hostParams = startHost.Method.GetParameters();
        if (hostParams.Length != 5) {
            throw new HarnessException("ssmp_api_changed", "RequestServerStartHostEvent signature changed");
        }

        var transportValue = ParseEnum(hostParams[3].ParameterType, transport);
        InvokeDelegate(startHost, "", port, username, transportValue, null);
        InvokeDelegate(connect, "127.0.0.1", port, username, transportValue, true, null);
    }

    /// <summary>Sets SSMP's mod setting "Full synchronisation" (used when this game hosts; entity sync needs it).</summary>
    public void SetFullSync(bool value) {
        var settings = Get(RequireClientManager(), "_modSettings") ??
                       throw new HarnessException("ssmp_api_changed", "SSMP mod settings not found");
        var prop = settings.GetType().GetProperty("FullSynchronisation", All);
        if (prop == null) throw new HarnessException("ssmp_api_changed", "ModSettings.FullSynchronisation not found");
        prop.SetValue(settings, value);
    }

    public bool? GetFullSync() {
        try {
            return GetAs<bool>(Get(RequireClientManager(), "_modSettings"), "FullSynchronisation");
        } catch (HarnessException) {
            return null;
        }
    }

    private static Delegate? TryGetEventDelegate(object target, string eventName) =>
        target.GetType().GetField(eventName, All)?.GetValue(target) as Delegate;

    private static Delegate GetEventDelegate(object target, string eventName) {
        var field = target.GetType().GetField(eventName, All);
        if (field == null) throw new HarnessException("ssmp_api_changed", $"SSMP event '{eventName}' not found");
        return field.GetValue(target) as Delegate ??
               throw new HarnessException("ssmp_not_initialized", $"SSMP event '{eventName}' has no subscribers yet");
    }

    private static void InvokeDelegate(Delegate del, params object?[] args) {
        try {
            del.DynamicInvoke(args);
        } catch (TargetInvocationException e) when (e.InnerException != null) {
            throw new HarnessException("ssmp_error",
                $"SSMP handler threw {e.InnerException.GetType().Name}: {e.InnerException.Message}");
        }
    }

    private static object ParseEnum(Type enumType, string value) {
        try {
            return Enum.Parse(enumType, value, true);
        } catch (Exception) {
            throw new HarnessException("bad_args",
                $"Unknown transport '{value}'. Valid: {string.Join(", ", Enum.GetNames(enumType))}");
        }
    }
}
