using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// perf/mesh-census: who makes the meshes of 2D Toolkit sprites and texts that nothing holds any more. Off until switched on; only meshes made while
/// it is on are recorded. The types and methods are found by reflection on the loaded assembly and reported, as the reference assemblies have no bodies.
/// </summary>
internal static class MeshCensus {
    private const int MaxRecords = 200000;

    private sealed class Made {
        public int Owner;
        public string Type = "", Object = "", Parents = "", Scene = "", Via = "", Callers = "";
        public bool Active;
        /// <summary>Set when the owner got another mesh: by which method.</summary>
        public string? ReplacedBy;
    }

    private static Harmony? _harmony;
    private static readonly Dictionary<int, Made> Records = new();
    private static readonly Dictionary<int, int> MeshOfOwner = new();
    private static readonly HashSet<int> Awoken = new(), Destroyed = new();
    private static readonly Dictionary<Type, FieldInfo?> MeshField = new();
    private static readonly List<string> Patched = new();
    private static bool _stacks = true;
    private static int _errors, _dropped;

    public static void Register(CommandDispatcher d) => d.Register("perf/mesh-census",
        "Who creates tk2d meshes that are later held by nothing. Args: action=on|off|read (default read), stacks=true (with on: record the calling " +
        "methods), collect=true (with read: GC and UnloadUnusedAssets first, the game hitches), top=40. Switch on before loading the rooms to judge. " +
        "read returns patched methods, meshes made by method, and the orphaned 4-vertex DontSave meshes grouped by owner, caller and fate; " +
        "'unrecorded' orphans were made before 'on' or by something that is not hooked.",
        Run);

    private static IEnumerator Run(CommandRequest req) {
        var action = req.Str("action") ?? "read";
        switch (action) {
            case "on":
                Off();
                Clear();
                _stacks = req.Bool("stacks") ?? true;
                On();
                req.Result = new JObject { ["on"] = true, ["patched"] = new JArray(Patched), ["meshFields"] = Fields() };
                yield break;
            case "off":
                Off();
                req.Result = new JObject { ["on"] = false, ["records"] = Records.Count };
                Clear();
                yield break;
            case "read":
                if (req.Bool("collect") ?? true) {
                    GC.Collect();
                    yield return Resources.UnloadUnusedAssets();
                    GC.Collect();
                    yield return null;
                }

                req.Result = Read(req.Int("top") ?? 40);
                yield break;
            default:
                throw new HarnessException("bad_args", "action is on, off or read");
        }
    }

    private static void Clear() {
        Records.Clear();
        MeshOfOwner.Clear();
        Awoken.Clear();
        Destroyed.Clear();
        _errors = _dropped = 0;
    }

    private static void On() {
        _harmony = new Harmony("ssmp.testharness.meshcensus");
        var assembly = typeof(tk2dSprite).Assembly;
        const BindingFlags declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in assembly.GetTypes()) {
            if (!typeof(MonoBehaviour).IsAssignableFrom(type) || type.ContainsGenericParameters || FieldOf(type) == null) continue;

            foreach (var method in type.GetMethods(declared)) {
                if (method.IsAbstract || method.GetParameters().Length != 0) continue;
                var postfix = method.Name switch {
                    "Awake" => nameof(AfterAwake),
                    "Build" or "ForceBuild" => nameof(AfterBuild),
                    "OnDestroy" => nameof(AfterDestroy),
                    _ => null
                };
                if (postfix == null) continue;

                try {
                    _harmony.Patch(method, postfix: new HarmonyMethod(typeof(MeshCensus), postfix));
                    Patched.Add($"{type.Name}.{method.Name}");
                } catch (Exception e) {
                    Patched.Add($"{type.Name}.{method.Name} FAILED: {e.Message}");
                }
            }
        }
    }

    private static void Off() {
        _harmony?.UnpatchSelf();
        _harmony = null;
        Patched.Clear();
    }

    private static FieldInfo? FieldOf(Type type) {
        if (MeshField.TryGetValue(type, out var found)) return found;

        for (var t = type; t != null && t != typeof(MonoBehaviour) && found == null; t = t.BaseType)
            found = t.GetField("mesh", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (found != null && found.FieldType != typeof(Mesh)) found = null;
        return MeshField[type] = found;
    }

    private static JArray Fields() => new(MeshField.Where(p => p.Value != null).Select(p => $"{p.Key.Name}: {p.Value!.DeclaringType!.Name}.{p.Value.Name}"));

    private static void AfterAwake(MonoBehaviour __instance, MethodBase __originalMethod) {
        Awoken.Add(__instance.GetInstanceID());
        Note(__instance, __originalMethod.Name);
    }

    private static void AfterBuild(MonoBehaviour __instance, MethodBase __originalMethod) => Note(__instance, __originalMethod.Name);

    private static void AfterDestroy(MonoBehaviour __instance) => Destroyed.Add(__instance.GetInstanceID());

    /// <summary>Record the owner's mesh if it is one not seen yet. Never throws into the game.</summary>
    private static void Note(MonoBehaviour owner, string via) {
        try {
            if (FieldOf(owner.GetType())?.GetValue(owner) is not Mesh mesh || mesh == null) return;

            var id = mesh.GetInstanceID();
            var ownerId = owner.GetInstanceID();
            if (MeshOfOwner.TryGetValue(ownerId, out var before) && before != id && Records.TryGetValue(before, out var old)) old.ReplacedBy = via;
            MeshOfOwner[ownerId] = id;
            if (Records.ContainsKey(id)) return;
            if (Records.Count >= MaxRecords) {
                _dropped++;
                return;
            }

            var go = owner.gameObject;
            var parents = new List<string>();
            for (var p = go.transform.parent; p != null && parents.Count < 3; p = p.parent) parents.Add(ObjectNames.WithoutSuffix(p.name));
            parents.Reverse();
            Records[id] = new Made {
                Owner = ownerId, Type = owner.GetType().Name, Object = ObjectNames.WithoutSuffix(go.name), Parents = string.Join("/", parents),
                Scene = go.scene.IsValid() ? go.scene.name : "(prefab)", Via = via, Active = go.activeInHierarchy, Callers = _stacks ? Callers() : ""
            };
        } catch (Exception) {
            _errors++;
        }
    }

    /// <summary>The first methods on the stack that are not sprite code or this census.</summary>
    private static string Callers() {
        var trace = new StackTrace(false);
        var names = new List<string>();
        for (var i = 0; i < trace.FrameCount && names.Count < 3; i++) {
            var method = trace.GetFrame(i).GetMethod();
            if (method == null) continue;
            var type = method.DeclaringType?.FullName ?? "";
            // Harmony's replacements have no declaring type, their name tells the original
            var name = type.Length == 0 ? method.Name : $"{type}.{method.Name}";
            // the census itself and the sprite classes' own methods, also as replaced by a patch
            if (name.Contains(nameof(MeshCensus)) || type.StartsWith("tk2d", StringComparison.Ordinal) && type.Contains("Sprite") ||
                type.Length == 0 && name.StartsWith("DMD<tk2d", StringComparison.Ordinal))
                continue;
            names.Add(name);
        }

        return string.Join(" < ", names);
    }

    private static JObject Read(int top) {
        var held = MemoryCommands.HeldMeshes();
        var alive = new HashSet<int>(Resources.FindObjectsOfTypeAll<MonoBehaviour>().Where(m => m != null).Select(m => m.GetInstanceID()));
        var orphans = Resources.FindObjectsOfTypeAll<Mesh>()
            .Where(m => m.name.Length == 0 && m.vertexCount == 4 && (m.hideFlags & HideFlags.DontUnloadUnusedAsset) != 0 && !held.Contains(m.GetInstanceID()))
            .ToList();

        string Fate(Made m) {
            if (alive.Contains(m.Owner)) return m.ReplacedBy != null ? $"owner alive, made another mesh in {m.ReplacedBy}" : "owner alive";
            if (Destroyed.Contains(m.Owner)) return "owner destroyed, its OnDestroy ran";
            return Awoken.Contains(m.Owner) ? "owner destroyed, Awake ran, no OnDestroy seen" : "owner destroyed, never awake while recording";
        }

        var known = orphans.Where(o => Records.ContainsKey(o.GetInstanceID())).Select(o => Records[o.GetInstanceID()]).ToList();
        var rows = known.Select(m => (Made: m, Fate: Fate(m))).ToList();

        JArray Count(IEnumerable<string> keys) => new(keys.GroupBy(k => k).OrderByDescending(g => g.Count()).Take(top)
            .Select(g => (JToken) new JObject { ["count"] = g.Count(), ["name"] = g.Key }));

        return new JObject {
            ["on"] = _harmony != null,
            ["patched"] = new JArray(Patched),
            ["madeWhileOn"] = Records.Count,
            ["madeBy"] = Count(Records.Values.Select(m => $"{m.Type}.{m.Via} (active={m.Active})")),
            ["orphans"] = orphans.Count,
            ["recorded"] = known.Count,
            ["unrecorded"] = orphans.Count - known.Count,
            ["byFate"] = Count(rows.Select(r => r.Fate)),
            ["byCaller"] = Count(rows.Select(r => $"{r.Made.Via} <- {r.Made.Callers} | {r.Fate}")),
            ["groups"] = new JArray(rows.GroupBy(r => (r.Made.Type, r.Made.Object, r.Made.Parents, r.Made.Scene, r.Made.Via, r.Made.Active, r.Fate))
                .OrderByDescending(g => g.Count()).Take(top)
                .Select(g => (JToken) new JObject {
                    ["count"] = g.Count(), ["type"] = g.Key.Type, ["object"] = g.Key.Object, ["parents"] = g.Key.Parents, ["scene"] = g.Key.Scene,
                    ["via"] = g.Key.Via, ["activeAtCreate"] = g.Key.Active, ["fate"] = g.Key.Fate, ["callers"] = g.First().Made.Callers
                })),
            ["errors"] = _errors,
            ["dropped"] = _dropped
        };
    }
}
