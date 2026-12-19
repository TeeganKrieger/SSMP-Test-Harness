using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HutongGames.PlayMaker;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// What an entity can summon: PlayMaker actions whose type name contains Spawn/Fling/Create/Instantiate/Summon (SpawnObjectFromGlobalPool,
/// FlingObjectsFromGlobalPool*, CreateObject, PreSpawnGameObjects, ...) in the FSMs of the entity, its parent and its (HealthManager-free)
/// children, plus MonoBehaviour spawners (EnemySpawner, SpawnRepeatingSmart, InstantiateOnAwake, ...). Each record: fsm, state,
/// action (type name), prefab (the prefab/object name; "$var" when only an FSM variable), mechanism (pool|create|prespawn|fling|spawner|other).
/// </summary>
internal static class SpawnScan {
    private static readonly Regex Interesting = new("Spawn|Fling|Create|Instantiate|Summon", RegexOptions.Compiled);
    // CreateXxx actions that are not about game objects in the world.
    private static readonly Regex Noise = new(@"CreateAutoSave|CreateGameObjectPool|CreateEmptyObject|CreateUI|CreateMaterial|CreateTexture|CreateRect|CreateAudio|CreateVector|CreateColor|CreateString|CreateQuaternion|CreatePlayerPrefs|SpawnBlood|SetCorpseSpawnPoint|PreSpawnCorpse|DoNotSpawnCorpse|TrackSpawnedEnemies|GetNextPreSpawned|SetSpawnJar|SpawnStag", RegexOptions.Compiled);
    private static readonly Regex NotPrefabField = new(@"^(spawnPoint|parent|store.*|target.*|position.*|origin.*|.*Point|.*Parent|.*Store|.*Result|fromObject|toObject)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Dictionary<Type, FieldInfo[]?> Cache = new();

    private static FieldInfo[]? PrefabFields(Type t) {
        lock (Cache) {
            if (Cache.TryGetValue(t, out var f)) return f;
            var name = t.Name;
            FieldInfo[]? fields = null;
            if (Interesting.IsMatch(name) && !Noise.IsMatch(name)) {
                fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public)
                    .Where(x => (x.FieldType == typeof(FsmGameObject) || x.FieldType == typeof(FsmGameObject[]) || x.FieldType == typeof(GameObject) || x.FieldType == typeof(GameObject[])) && !NotPrefabField.IsMatch(x.Name)).ToArray();
            }

            return Cache[t] = fields;
        }
    }

    public static string Mechanism(string action) =>
        action.StartsWith("PreSpawn", StringComparison.Ordinal) ? "prespawn" :
        action.Contains("Fling") ? "fling" :
        action.Contains("GlobalPool") ? "pool" :
        action.Contains("Create") || action.Contains("Instantiate") ? "create" : "other";

    private static IEnumerable<string> Prefabs(object action, FieldInfo[] fields) {
        foreach (var f in fields) {
            object? v;
            try { v = f.GetValue(action); } catch { continue; }
            switch (v) {
                case FsmGameObject g: yield return Name(g); break;
                case FsmGameObject[] ga: foreach (var g in ga) if (g != null) yield return Name(g); break;
                case GameObject go: if (go != null) yield return go.name; break;
                case GameObject[] goa: foreach (var go in goa) if (go != null) yield return go.name; break;
            }
        }
    }

    private static string Name(FsmGameObject g) {
        try {
            if (g.Value != null) return g.Value.name;
            return string.IsNullOrEmpty(g.Name) ? "" : "$" + g.Name;
        } catch { return ""; }
    }

    /// <summary>All spawn records of the entity (deduplicated by fsm/state/action/prefab).</summary>
    public static JArray Scan(GameObject go) {
        var res = new JArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string fsm, string state, string action, string prefab, string mech, string src) {
            if (seen.Add($"{fsm}|{state}|{action}|{prefab}|{src}"))
                res.Add(new JObject { ["fsm"] = fsm, ["state"] = state, ["action"] = action, ["prefab"] = prefab, ["mechanism"] = mech, ["from"] = src });
        }

        try {
            var fsms = new List<(PlayMakerFSM f, string src)>();
            foreach (var f in go.GetComponents<PlayMakerFSM>()) fsms.Add((f, "self"));
            var parent = go.transform.parent;
            if (parent != null) foreach (var f in parent.GetComponents<PlayMakerFSM>()) fsms.Add((f, "parent"));
            foreach (var f in go.GetComponentsInChildren<PlayMakerFSM>(true)) {
                if (f == null || f.gameObject == go) continue;
                var owner = f.GetComponentInParent<HealthManager>(true);
                if (owner != null && owner.gameObject != go) continue; // another entity's FSM
                fsms.Add((f, "child:" + f.gameObject.name));
            }

            foreach (var (f, src) in fsms) {
                if (f == null) continue;
                FsmState[]? states;
                try { states = f.FsmStates; } catch { continue; }
                if (states == null) continue;
                foreach (var st in states) {
                    if (st?.Actions == null) continue;
                    foreach (var a in st.Actions) {
                        if (a == null) continue;
                        var t = a.GetType();
                        var fields = PrefabFields(t);
                        if (fields == null) continue;
                        var any = false;
                        foreach (var p in Prefabs(a, fields).Where(x => x.Length > 0).Distinct()) { any = true; Add(f.FsmName, st.Name, t.Name, p, Mechanism(t.Name), src); }
                        if (!any) Add(f.FsmName, st.Name, t.Name, "", Mechanism(t.Name), src);
                    }
                }
            }

            // MonoBehaviour spawners on the object itself.
            foreach (var c in go.GetComponents<MonoBehaviour>()) {
                if (c == null || c is PlayMakerFSM) continue;
                var t = c.GetType();
                if (!Interesting.IsMatch(t.Name) || Noise.IsMatch(t.Name)) continue;
                var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(x => x.FieldType == typeof(GameObject) || x.FieldType == typeof(GameObject[])).ToArray();
                var any = false;
                foreach (var p in Prefabs(c, fields).Where(x => x.Length > 0).Distinct()) { any = true; Add("", "", t.Name, p, "spawner", "self"); }
                if (!any) Add("", "", t.Name, "", "spawner", "self");
            }
        } catch (Exception) {
            // best effort
        }

        return res;
    }
}
