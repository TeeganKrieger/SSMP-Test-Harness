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
    public const string SsmpGuid = "ssmp";
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public bool Present => Chainloader.PluginInfos.ContainsKey(SsmpGuid);

    public string? Version =>
        Chainloader.PluginInfos.TryGetValue(SsmpGuid, out var info) ? info.Metadata.Version.ToString() : null;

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
        var status = new JObject { ["present"] = Present, ["version"] = Version };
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

    public void Disconnect() {
        Invoke(RequireClientManager(), "Disconnect");
    }

    /// <summary>Raises UiManager.RequestClientConnectEvent like the multiplayer menu's Connect button.</summary>
    public void Connect(string address, int port, string username, string transport) {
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
