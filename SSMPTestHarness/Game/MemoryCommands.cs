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
        "for Mesh the most frequent name/hideFlags groups (nameless ones also by vertex count and bounds size) with vertex counts and orphans (held by " +
        "no loaded MeshFilter, MeshCollider, SkinnedMeshRenderer, tk2d sprite or TextMeshPro text), " +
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
        var meshes = Resources.FindObjectsOfTypeAll<Mesh>();
        counts["Mesh"] = meshes.Length;
        var held = HeldMeshes();
        counts["Mesh orphans"] = meshes.Count(m => !held.Contains(m.GetInstanceID()));
        top["Mesh"] = TopMeshes(meshes, held);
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

    private const int TopMeshGroups = 40;
    private static readonly Dictionary<Type, FieldInfo[]> MeshFields = new();

    /// <summary>
    /// Instance ids of the meshes something loaded (inactive included) holds. Script components are read by their fields, never by a "mesh" property:
    /// TextMeshPro's makes a new mesh when it has none.
    /// </summary>
    internal static HashSet<int> HeldMeshes() {
        var held = new HashSet<int>();
        void Add(Mesh? m) {
            if (m != null) held.Add(m.GetInstanceID());
        }

        foreach (var f in Resources.FindObjectsOfTypeAll<MeshFilter>()) Add(f.sharedMesh);
        foreach (var c in Resources.FindObjectsOfTypeAll<MeshCollider>()) Add(c.sharedMesh);
        foreach (var r in Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>()) Add(r.sharedMesh);
        foreach (var script in Resources.FindObjectsOfTypeAll<MonoBehaviour>()) {
            if (script == null) continue;
            var type = script.GetType();
            if (!MeshFields.TryGetValue(type, out var fields)) MeshFields[type] = fields = MeshHolderFields(type);
            foreach (var field in fields) Add(field.GetValue(script) as Mesh);
        }

        return held;
    }

    private static FieldInfo[] MeshHolderFields(Type type) {
        var fields = new List<FieldInfo>();
        var holder = false;
        for (var t = type; t != null && t != typeof(MonoBehaviour); t = t.BaseType) {
            holder |= t.Name is "tk2dBaseSprite" or "tk2dTextMesh" or "TMP_Text" or "TMP_SubMesh" or "TMP_SubMeshUI";
            fields.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(f => typeof(Mesh).IsAssignableFrom(f.FieldType)));
        }

        return holder ? fields.ToArray() : Array.Empty<FieldInfo>();
    }

    private static JArray TopMeshes(Mesh[] meshes, HashSet<int> held) {
        var all = meshes.Select(m => {
            var name = ObjectNames.WithoutSuffix(m.name);
            var size = m.bounds.size;
            return new {
                Name = name.Length > 0 ? name : "(nameless)", Detail = name.Length > 0 ? "" : $"{m.vertexCount} vertices {size.x:0.#}x{size.y:0.#}x{size.z:0.#}",
                m.vertexCount, Flags = m.hideFlags.ToString(), Orphan = !held.Contains(m.GetInstanceID())
            };
        }).ToList();
        // every name as a whole, and the nameless ones once more by shape; the most frequent and those with the most orphans
        var groups = all.GroupBy(m => (m.Name, m.Flags)).Select(g => (g.Key.Name, g.Key.Flags, Items: g.ToList()))
            .Concat(all.Where(m => m.Detail.Length > 0).GroupBy(m => (m.Detail, m.Flags)).Select(g => (Name: "(nameless) " + g.Key.Detail, g.Key.Flags, Items: g.ToList())))
            .ToList();
        return new JArray(groups.OrderByDescending(g => g.Items.Count).Take(TopMeshGroups)
            .Union(groups.OrderByDescending(g => g.Items.Count(m => m.Orphan)).Take(TopNames))
            .Select(g => (JToken) new JObject {
                ["name"] = g.Name, ["hideFlags"] = g.Flags, ["count"] = g.Items.Count, ["orphans"] = g.Items.Count(m => m.Orphan),
                ["vertices"] = g.Items.Min(m => m.vertexCount) == g.Items.Max(m => m.vertexCount)
                    ? g.Items[0].vertexCount.ToString()
                    : $"{g.Items.Min(m => m.vertexCount)}..{g.Items.Max(m => m.vertexCount)}"
            }));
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
