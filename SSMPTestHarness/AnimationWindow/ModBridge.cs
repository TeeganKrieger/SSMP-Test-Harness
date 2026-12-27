// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using UnityEngine;
using SSMPTestHarness.Ssmp;

namespace SSMPTestHarness.AnimationWindow;

/// <summary>
/// The few things that the animation window asks of the mod, by reflection. Without the mod, offline or after a change
/// of its insides every answer is "no" and the window works on the game alone.
/// </summary>
internal static class ModBridge {
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                     BindingFlags.Static;

    private static object? Plugin =>
        Chainloader.PluginInfos.TryGetValue(SsmpBridge.SsmpGuid, out var info) ? info.Instance : null;

    private static Type? ModType(string name) => Plugin?.GetType().Assembly.GetType(name);

    private static object? Member(object? target, Type? type, string name) {
        for (; type != null; type = type.BaseType) {
            if (type.GetField(name, All | BindingFlags.DeclaredOnly) is { } field) return field.GetValue(target);
            if (type.GetProperty(name, All | BindingFlags.DeclaredOnly) is { } property) {
                return property.GetValue(target);
            }
        }

        return null;
    }

    private static object? Of(object? target, string name) =>
        target == null ? null : Member(target, target.GetType(), name);

    private static object? Client => Of(Of(Plugin, "_gameManager"), "_clientManager");

    private static T Ask<T>(Func<T> question, T otherwise) {
        try {
            return question();
        } catch (Exception) {
            return otherwise;
        }
    }

    /// <summary>Why the mod's state keeps her from being taken over, null where nothing of it does.</summary>
    public static string? WhyNot() => Ask<string?>(() => {
        if (Down || Watching) return "Not while down or watching.";
        if (BossFight) return "Not during a boss fight.";
        var run = Of(Client, "_runManager");
        if (Of(Of(run, "_takeShow"), "Running") is true) return "Not while a cocoon is taken.";
        return Of(run, "IsOut") is true ? "Not while dead." : null;
    }, null);

    public static bool Down => Ask(() => Of(Of(Client, "_bossDeathManager"), "IsDown") is true, false);

    public static bool Watching => Ask(
        () => ModType("SSMP.Game.Client.Spectate.WorldSpectator") is { } type &&
              Member(null, type, "IsSpectating") is true, false
    );

    public static bool BossFight => Ask(() => Of(Of(Client, "_bossDeathManager"), "InBossFight") is true, false);

    /// <summary>Changes when a boss fight begins or ends here.</summary>
    public static object? FightPhase => Ask(() => Of(Of(Client, "_bossDeathManager"), "PhaseHere"), null);

    /// <summary>
    /// Where the mod keeps its settings files: beside the single-player saves, also while another save folder is in use.
    /// </summary>
    public static string ConfigFolder {
        get {
            var path = Ask(
                () => ModType("SSMP.Util.FileUtil")?.GetMethod("GetConfigPath", All)?.Invoke(null, null) as string, null
            );
            if (path != null) return path;

            return Platform.Current is DesktopPlatform desktop
                ? Path.Combine(desktop.saveDirPath, "ssmp")
                : Path.Combine(Application.persistentDataPath, "ssmp");
        }
    }

    // The effects of the mod that a sequence can show; a step of these only takes its time without them

    public static void CocoonBreaks(Vector3 at) => Ask(() => {
        ModType("SSMP.Game.Client.Run.CocoonBreak")?.GetMethod("Play", All)?.Invoke(null, [at]);
        return true;
    }, false);

    /// <summary>The glow of the shadow or the threads of a taken cocoon; what was made, to take it away.</summary>
    public static GameObject? Take(Vector3 cocoon, Transform target, string part) => Ask<GameObject?>(() => {
        var effect = ModType("SSMP.Game.Client.Run.TakeEffect")?.GetMethod("Create", All);
        var figure = ModType("SSMP.Game.Client.Run.CocoonVisual")?.GetMethod("Figure", All, null, [typeof(Vector3)], null);
        if (effect == null || figure == null) return null;

        var parameters = effect.GetParameters();
        Action<Transform> arrive = _ => { };
        var made = effect.Invoke(null, [
            cocoon, figure.Invoke(null, [cocoon]), target, true, arrive,
            Enum.Parse(parameters.Last().ParameterType, part)
        ]);
        return (made as Component)?.gameObject;
    }, null);
}
