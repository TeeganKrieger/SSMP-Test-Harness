using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using InControl;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// Injects button presses into the game's InControl actions (InputHandler.Instance.inputActions, a HeroActions).
///
/// How: InControl updates each PlayerAction once per InControl tick: bindings are sampled via
/// UpdateWithValue(value, tick, dt) (which keeps the largest magnitude seen this tick) and then Commit() moves the
/// pending state into the current state, which drives IsPressed / WasPressed / WasReleased. A Harmony prefix on
/// OneAxisInputControl.Commit() calls UpdateWithValue(1, pendingTick, dt) for actions the harness currently holds,
/// so the injected press goes through the same state machine as a real key press (edge detection included) and
/// the derived two-axis actions (MoveVector) see it as well. Nothing is changed in the user's bindings.
/// </summary>
internal static class InputInjector {
    private sealed class Press {
        public PlayerAction Action = null!;
        public string Name = "";
        public float Start;
        public float End;
    }

    private static readonly List<Press> Timeline = new();
    private static readonly HashSet<PlayerAction> Held = new();
    /// <summary>Held by the companion (per frame, no timeline entries / allocations); merged into Held by Update.</summary>
    private static readonly HashSet<PlayerAction> Owned = new();
    private static volatile bool _anyHeld;
    private static Harmony? _harmony;
    public static string? PatchError { get; private set; }

    /// <summary>Common aliases for HeroActions field names.</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase) {
        ["move_left"] = "Left", ["move_right"] = "Right", ["look_up"] = "Up", ["look_down"] = "Down",
        ["nail"] = "Attack", ["slash"] = "Attack", ["sprint"] = "Dash", ["harpoon"] = "SuperDash",
        ["bind"] = "Cast", ["heal"] = "Cast", ["skill"] = "QuickCast", ["map"] = "QuickMap",
        ["inventory"] = "OpenInventory", ["submit"] = "MenuSubmit", ["cancel"] = "MenuCancel",
        ["needolin"] = "DreamNail"
    };

    public static void Patch(string harmonyId) {
        try {
            _harmony = new Harmony(harmonyId);
            var commit = AccessTools.Method(typeof(OneAxisInputControl), nameof(OneAxisInputControl.Commit),
                Type.EmptyTypes);
            if (commit == null) throw new MissingMethodException("InControl.OneAxisInputControl.Commit()");
            _harmony.Patch(commit, prefix: new HarmonyMethod(typeof(InputInjector), nameof(CommitPrefix)));
        } catch (Exception e) {
            PatchError = e.Message;
            throw;
        }
    }

    /// <summary>Harmony prefix. Kept tiny: it runs for every InControl control every tick.</summary>
    // ReSharper disable once InconsistentNaming
    private static void CommitPrefix(OneAxisInputControl __instance, ulong ___pendingTick) {
        if (!_anyHeld) return;
        if (__instance is not PlayerAction action || !Held.Contains(action)) return;
        try {
            action.UpdateWithValue(1f, ___pendingTick, Time.unscaledDeltaTime);
        } catch {
            // never break input processing
        }
    }

    /// <summary>Resolve an action by name once (the companion caches the result).</summary>
    public static PlayerAction Resolve(string name) => ResolveAction(name);

    /// <summary>Hold or release an action for an owner that decides every frame (no allocation).</summary>
    public static void SetOwned(PlayerAction action, bool on) {
        if (on) Owned.Add(action);
        else Owned.Remove(action);
    }

    public static void ClearOwned() {
        Owned.Clear();
        Update();
    }

    /// <summary>All injectable action names (HeroActions PlayerAction fields).</summary>
    public static IEnumerable<string> ActionNames =>
        typeof(HeroActions).GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(f => typeof(PlayerAction).IsAssignableFrom(f.FieldType))
            .Select(f => f.Name);

    private static PlayerAction ResolveAction(string name) {
        var actions = InputHandler.Instance != null ? InputHandler.Instance.inputActions : null;
        if (actions == null) throw new HarnessException("not_ready", "InputHandler / HeroActions not available yet");

        if (Aliases.TryGetValue(name, out var alias)) name = alias;
        var field = typeof(HeroActions).GetFields(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(f => typeof(PlayerAction).IsAssignableFrom(f.FieldType) &&
                                 string.Equals(f.Name, name.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
        if (field == null) {
            throw new HarnessException("bad_args", $"Unknown input action '{name}'",
                new JArray(ActionNames.Cast<object>().ToArray()));
        }

        return (PlayerAction) field.GetValue(actions);
    }

    /// <summary>
    /// Schedules a timeline of presses relative to now. Each entry: {action, atMs (default 0), pressMs (default 100)}.
    /// Returns the timeline end in realtime seconds (Time.realtimeSinceStartup).
    /// </summary>
    public static float Schedule(JArray timeline, bool clearExisting) {
        var now = Time.realtimeSinceStartup;
        var parsed = new List<Press>();
        foreach (var t in timeline) {
            if (t is not JObject entry) throw new HarnessException("bad_args", "timeline entries must be objects");
            var name = entry.Value<string>("action") ??
                       throw new HarnessException("bad_args", "timeline entry missing 'action'");
            var at = entry.Value<float?>("atMs") ?? 0f;
            var press = entry.Value<float?>("pressMs") ?? 100f;
            if (at < 0 || press <= 0) throw new HarnessException("bad_args", "atMs must be >= 0 and pressMs > 0");
            parsed.Add(new Press {
                Action = ResolveAction(name), Name = name, Start = now + at / 1000f, End = now + (at + press) / 1000f
            });
        }

        if (clearExisting) Timeline.Clear();
        Timeline.AddRange(parsed);
        Update();
        return parsed.Count == 0 ? now : parsed.Max(p => p.End);
    }

    /// <summary>Hold an action from now for <paramref name="seconds"/> (replaces earlier presses of it).</summary>
    public static void Hold(string action, float seconds) {
        var resolved = ResolveAction(action);
        var now = Time.realtimeSinceStartup;
        Timeline.RemoveAll(p => p.Action == resolved);
        Timeline.Add(new Press { Action = resolved, Name = action, Start = now, End = now + seconds });
        Update();
    }

    /// <summary>Release an action now.</summary>
    public static void Release(string action) {
        var resolved = ResolveAction(action);
        Timeline.RemoveAll(p => p.Action == resolved);
        Update();
    }

    public static void Clear() {
        Timeline.Clear();
        Update();
    }

    /// <summary>Called every frame from the plugin's Update (before InControl's update is not guaranteed; a press
    /// may start up to one frame late).</summary>
    public static void Update() {
        var now = Time.realtimeSinceStartup;
        Timeline.RemoveAll(p => p.End <= now);
        Held.Clear();
        foreach (var p in Timeline) {
            if (p.Start <= now) Held.Add(p.Action);
        }

        foreach (var a in Owned) Held.Add(a);

        _anyHeld = Held.Count > 0;
    }

    public static JArray Describe() {
        var now = Time.realtimeSinceStartup;
        return new JArray(Timeline.Select(p => new JObject {
            ["action"] = p.Name,
            ["held"] = p.Start <= now,
            ["startsInMs"] = (int) Math.Max(0, (p.Start - now) * 1000),
            ["endsInMs"] = (int) Math.Max(0, (p.End - now) * 1000)
        }));
    }
}
