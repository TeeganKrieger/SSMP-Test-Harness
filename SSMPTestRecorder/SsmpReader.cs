using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using UnityEngine;

namespace SSMPTestRecorder;

/// <summary>Reads (only reads) what SSMP knows: own name, other players, entity ids. No method of SSMP is called.</summary>
internal sealed class SsmpReader {
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    public readonly struct Remote {
        public Remote(string name, bool inScene, Vector3? position) { Name = name; InScene = inScene; Position = position; }
        public string Name { get; }
        public bool InScene { get; }
        public Vector3? Position { get; }
    }

    /// <summary>The plugin ID since SSMP-Resynced 0.4.0, or the one before.</summary>
    private static string Guid => Chainloader.PluginInfos.ContainsKey("ssmp_resynced") ? "ssmp_resynced" : "ssmp";

    public string? Version => Chainloader.PluginInfos.TryGetValue(Guid, out var info) && info.Instance != null
        ? info.Instance.GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        : null;

    private static object? Get(object? target, string member) {
        if (target == null) return null;
        for (var type = target.GetType(); type != null; type = type.BaseType) {
            var field = type.GetField(member, All);
            if (field != null) return field.GetValue(target);
            var property = type.GetProperty(member, All);
            if (property != null && property.GetIndexParameters().Length == 0) return property.GetValue(target);
        }

        return null;
    }

    private static object? Client() =>
        Chainloader.PluginInfos.TryGetValue(Guid, out var info) && info.Instance != null
            ? Get(Get(info.Instance, "_gameManager"), "_clientManager")
            : null;

    private static object? ConnectedClient() {
        var client = Client();
        return Get(Get(client, "_netClient"), "IsConnected") is true ? client : null;
    }

    public string? Username() => Get(ConnectedClient(), "_username") as string;

    public bool? IsSceneHost() => Get(Get(ConnectedClient(), "_entityManager"), "IsSceneHost") as bool?;

    public List<Remote> Players() {
        var result = new List<Remote>();
        if (Get(ConnectedClient(), "Players") is not IEnumerable players) return result;
        foreach (var p in players) {
            if (Get(p, "Username") is not string name) continue;
            var go = Get(p, "PlayerObject") as GameObject;
            result.Add(new Remote(name, Get(p, "IsInLocalScene") is true, go != null ? go.transform.position : null));
        }

        return result;
    }

    private static object? Plugin => Chainloader.PluginInfos.TryGetValue(Guid, out var info) ? info.Instance : null;

    private static object? Static(string type, string member) =>
        Plugin?.GetType().Assembly.GetType(type)?.GetProperty(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);

    public bool? InBossFight() => Get(Get(ConnectedClient(), "_bossDeathManager"), "InBossFight") as bool?;

    public bool? IsDown() => Get(Get(ConnectedClient(), "_bossDeathManager"), "IsDown") as bool?;

    public bool? IsWatching() => ConnectedClient() == null ? null : Static("SSMP.Game.Client.Spectate.WorldSpectator", "IsSpectating") as bool?;

    /// <summary>The mod's measured network delay (there and back).</summary>
    public int? Rtt() => Get(Get(Get(ConnectedClient(), "_netClient"), "UpdateManager"), "AverageRtt") as int?;

    /// <summary>The mod's chat is open, or one of its menus asks for a name, address or code.</summary>
    public bool IsTyping() {
        if (Static("SSMP.Ui.UiManager", "ChatOpen") is true) return true;
        var screen = Plugin?.GetType().Assembly.GetType("SSMP.Ui.World.WorldScreen")
            ?.GetField("_front", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        // A closed screen may still be remembered; it counts only while it is up
        return Get(screen, "IsOpen") is true && Get(Get(screen, "_modal"), "Name") != null;
    }

    public Dictionary<GameObject, ushort> EntityMap() {
        var map = new Dictionary<GameObject, ushort>();
        if (Get(Get(ConnectedClient(), "_entityManager"), "ActiveEntities") is not IEnumerable entities) return map;
        foreach (var entity in entities) {
            if (Get(entity, "Id") is not ushort id) continue;
            var pair = Get(entity, "Object");
            // The one of the two that is in use here: the real enemy on the scene host, the copy elsewhere.
            if (Get(pair, "Host") is GameObject host && host != null && host.activeInHierarchy) map[host] = id;
            if (Get(pair, "Client") is GameObject copy && copy != null && copy.activeInHierarchy) map[copy] = id;
        }

        return map;
    }
}
