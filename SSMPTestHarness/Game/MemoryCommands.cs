using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.Profiling;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// perf/memory: what is held after a collection (managed, Mono and Unity totals), how many objects of the kinds that leak are loaded, and how full the
/// harness's own buffers are.
/// </summary>
internal sealed class MemoryCommands {
    private const string Persistent = "DontDestroyOnLoad";
    private const int TopNames = 15;

    private readonly HarnessPlugin _plugin;
    private readonly CommandDispatcher _dispatcher;

    private MemoryCommands(HarnessPlugin plugin, CommandDispatcher dispatcher) => (_plugin, _dispatcher) = (plugin, dispatcher);

    public static void Register(HarnessPlugin plugin, CommandDispatcher d) => d.Register("perf/memory",
        "Memory that is really held. Args: collect=true (GC.Collect and Resources.UnloadUnusedAssets first: the game HITCHES for up to a few seconds; " +
        "false: as it is). Returns bytes (managed, monoUsed, monoHeap, unityAllocated, unityReserved), counts of loaded objects (FindObjectsOfTypeAll: " +
        "assets and inactive included), textureBytes, for GameObject and Material the 15 most frequent names and how many are in DontDestroyOnLoad, " +
        "and the sizes of the harness's own buffers.",
        new MemoryCommands(plugin, d).Read);

    private IEnumerator Read(CommandRequest req) {
        var collect = req.Bool("collect") ?? true;
        var clock = Stopwatch.StartNew();
        if (collect) {
            Collect();
            yield return Resources.UnloadUnusedAssets();
            Collect();
            yield return null;
        }

        // before counting: the lists the counting makes are not part of the figure
        var bytes = new JObject {
            ["managed"] = GC.GetTotalMemory(collect),
            ["monoUsed"] = Profiler.GetMonoUsedSizeLong(),
            ["monoHeap"] = Profiler.GetMonoHeapSizeLong(),
            ["unityAllocated"] = Profiler.GetTotalAllocatedMemoryLong(),
            ["unityReserved"] = Profiler.GetTotalReservedMemoryLong()
        };
        var counts = new JObject();
        var top = new JObject();
        var persistent = new JObject();

        var objects = Resources.FindObjectsOfTypeAll<GameObject>();
        counts["GameObject"] = objects.Length;
        var kept = objects.Where(g => g.scene.name == Persistent).ToList();
        persistent["GameObject"] = kept.Count;
        top["GameObject"] = Top(objects, new HashSet<int>(kept.Select(g => g.GetInstanceID())));
        counts["Component"] = Resources.FindObjectsOfTypeAll<Component>().Length;

        // a material is in no scene: one that a renderer of a kept object draws with counts as kept
        var keptMaterials = new HashSet<int>(kept.SelectMany(g => g.GetComponents<Renderer>()).SelectMany(r => r.sharedMaterials).Where(m => m != null)
            .Select(m => m.GetInstanceID()));
        var materials = Resources.FindObjectsOfTypeAll<Material>();
        counts["Material"] = materials.Length;
        persistent["Material"] = keptMaterials.Count;
        top["Material"] = Top(materials, keptMaterials);

        var textures = Resources.FindObjectsOfTypeAll<Texture2D>();
        counts["Texture2D"] = textures.Length;
        counts["Mesh"] = Resources.FindObjectsOfTypeAll<Mesh>().Length;
        counts["AudioClip"] = Resources.FindObjectsOfTypeAll<AudioClip>().Length;
        counts["Sprite"] = Resources.FindObjectsOfTypeAll<Sprite>().Length;
        counts["tk2dSpriteCollectionData"] = Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>().Length;
        counts["tk2dSpriteAnimation"] = Resources.FindObjectsOfTypeAll<tk2dSpriteAnimation>().Length;
        counts["PlayMakerFSM"] = Resources.FindObjectsOfTypeAll<PlayMakerFSM>().Length;

        // Profiler sizes are 0 in a player without the profiler: then width x height x 4 bytes, as a comparison figure only
        var measured = textures.Sum(t => Profiler.GetRuntimeMemorySizeLong(t));
        req.Result = new JObject {
            ["collected"] = collect,
            ["bytes"] = bytes,
            ["counts"] = counts,
            ["textureBytes"] = measured > 0 ? measured : textures.Sum(t => (long) t.width * t.height * 4),
            ["textureBytesEstimated"] = measured <= 0,
            ["persistent"] = persistent,
            ["top"] = top,
            ["buffers"] = Buffers(),
            ["tookMs"] = clock.ElapsedMilliseconds
        };
    }

    private static void Collect() {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static JArray Top(IEnumerable<Object> all, HashSet<int> kept) => new(all
        .GroupBy(o => ObjectNames.WithoutSuffix(o.name), StringComparer.Ordinal)
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(TopNames)
        .Select(g => (JToken) new JObject { ["name"] = g.Key, ["count"] = g.Count(), ["persistent"] = g.Count(o => kept.Contains(o.GetInstanceID())) }));

    /// <summary>
    /// Entries of every collection the harness holds: static fields of its types, and fields of the plugin and of the objects behind its commands. The event
    /// buffer is a ring: entries are the events in it, its bytes their text length (the objects themselves take a few times that).
    /// </summary>
    private JObject Buffers() {
        var result = new JObject();
        var events = _plugin.Events.Since(0, int.MaxValue);
        result["events"] = events.Count;
        result["eventTextBytes"] = events.Sum(e => (long) e.ToString(Formatting.None).Length);

        var ours = typeof(MemoryCommands).Assembly;
        var seen = new HashSet<object>();

        void Walk(Type type, object? instance) {
            const BindingFlags own = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (var field in type.GetFields(own | (instance == null ? BindingFlags.Static : BindingFlags.Instance))) {
                object? value;
                try {
                    value = field.GetValue(instance);
                } catch (Exception) {
                    continue;
                }

                if (value == null || value is string) continue;
                var size = value is ICollection c ? c.Count : value.GetType().GetProperty("Count")?.GetValue(value) as int?;
                if (size != null) {
                    var name = $"{type.Name}.{field.Name}";
                    if (size > 0 && value is not Array) result[name] = (result.Value<int?>(name) ?? 0) + size.Value;
                } else if (value.GetType().Assembly == ours && !value.GetType().IsValueType && seen.Add(value)) Walk(value.GetType(), value);
            }
        }

        foreach (var type in ours.GetTypes())
            if (!type.ContainsGenericParameters && !type.Name.StartsWith("<", StringComparison.Ordinal)) Walk(type, null);
        foreach (var root in new object?[] { _plugin, _plugin.Link, _dispatcher }.Concat(_dispatcher.Commands.Select(c => c.Handler.Target)))
            if (root != null && root.GetType().Assembly == ours && seen.Add(root)) Walk(root.GetType(), root);
        return result;
    }
}
