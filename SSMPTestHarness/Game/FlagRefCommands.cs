using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SSMPTestHarness.Game;

/// <summary>
/// `scene/flag-refs`: which PlayerData fields the objects of the loaded scenes (and the prefabs in memory) name, where and
/// whether they read or write them. Reads only. A field that a component's C# code names itself leaves no trace in the data
/// and is not seen. `save/block` keeps the game from writing its save while rooms are toured for this.
/// </summary>
internal sealed class FlagRefCommands {
    private const int MaxRefs = 8000;
    private const int MaxDepth = 6;
    private const int MaxList = 400;

    private readonly HarnessPlugin _plugin;

    /// <summary>Prefabs and assets already reported by this game process (reset=true starts over).</summary>
    private static readonly HashSet<int> SeenAssets = new();

    private static HashSet<string>? _fields;
    private static readonly Dictionary<Type, FieldInfo[]> Serialized = new();

    public FlagRefCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.Register("scene/flag-refs",
            "READ-ONLY: every PlayerData field named by the objects of all loaded scenes (inactive too): PlayMaker states, actions and variables, serialized fields of components " +
            "(PlayerDataTest ...), with read|write|ref and the value; plus HealthManager objects and persistent items. Spread over frames. " +
            "Args: additive? [scene names loaded on top for the scan and unloaded again], prefabs=true (loaded prefabs/assets not reported before), reset=false (forget what was reported; " +
            "also returns all PlayerData field names), budgetMs=8. Result: scene, scenes, refs [{f,m,v,p,c,st,src,sc}], entities, items, counts, errors, truncated, ms, frames.",
            Scan);
        d.RegisterSync("save/block",
            "While on, the game's save writes (SaveGame, SaveGameData, restore points) are skipped and report success. Args: on=true|false. Turning it on needs the multiplayer save " +
            "folder. It stays on until turned off or the game quits. Result: on, blocked (writes skipped so far), patched.",
            Block);
    }

    // Save block ------------------------------------------------------------------------------------------------------

    private static bool _blocking;
    private static int _blocked;
    private static bool _patched;

    private JToken Block(CommandRequest req) {
        var on = req.Bool("on") ?? true;
        if (on) {
            SaveGuard.Require(_plugin.Ssmp, req, _plugin.Log);
            if (!_patched) {
                var harmony = new Harmony(HarnessPlugin.Id + ".saveblock");
                var targets = typeof(global::GameManager).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(m => (m.Name is "SaveGame" or "CreateRestorePoint" && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(int))
                                || m.Name == "SaveGameData").ToList();
                if (targets.Count < 3) throw new HarnessException("unavailable", $"only {targets.Count} save method(s) of GameManager found: not blocking, do not tour");
                foreach (var m in targets) harmony.Patch(m, prefix: new HarmonyMethod(typeof(FlagRefCommands), nameof(SkipSave)));
                _patched = true;
            }
        }

        _blocking = on;
        _plugin.Events.AddState("save.block", new JObject { ["on"] = on, ["blocked"] = _blocked });
        return new JObject { ["on"] = on, ["blocked"] = _blocked, ["patched"] = _patched };
    }

    private static bool SkipSave(object[] __args) {
        if (!_blocking) return true;
        _blocked++;
        // whoever waits for the save (return to menu, a bench) must go on
        foreach (var a in __args) if (a is Action<bool> done) done(true);
        return false;
    }

    // Scan ------------------------------------------------------------------------------------------------------------

    private sealed class Run {
        public readonly JArray Refs = new(), Entities = new(), Items = new(), Errors = new();
        private readonly HashSet<string> _keys = new();
        public bool Truncated;
        public int Components, Fsms, Assets;
        // where the walker is
        public string Path = "", Component = "", State = "", Source = "scene", Scene = "";

        public void Add(string field, string mode, string? value) {
            if (!_keys.Add($"{field}|{mode}|{value}|{Scene}|{Path}|{Component}|{State}")) return;
            if (Refs.Count >= MaxRefs) { Truncated = true; return; }
            var o = new JObject { ["f"] = field, ["m"] = mode, ["p"] = Path, ["c"] = Component, ["src"] = Source, ["sc"] = Scene };
            if (value != null) o["v"] = value;
            if (State.Length > 0) o["st"] = State;
            Refs.Add(o);
        }

        public void Error(string what) {
            if (Errors.Count < 30) Errors.Add($"{Path} [{Component}] {what}");
        }
    }

    private IEnumerator Scan(CommandRequest req) {
        var total = Stopwatch.StartNew();
        var budget = Math.Max(1, req.Int("budgetMs") ?? 8);
        var reset = req.Bool("reset") ?? false;
        var prefabs = req.Bool("prefabs") ?? true;
        _fields ??= new HashSet<string>(typeof(PlayerData).GetFields(BindingFlags.Instance | BindingFlags.Public).Select(f => f.Name), StringComparer.Ordinal);
        if (reset) SeenAssets.Clear();

        var run = new Run();
        var main = SceneManager.GetActiveScene().name;
        var loaded = new List<(string Name, AsyncOperationHandle<SceneInstance> Handle)>();
        var additiveFailed = new JArray();
        foreach (var name in (req.Args["additive"] as JArray)?.Select(t => (string) t!) ?? []) {
            if (Enumerable.Range(0, SceneManager.sceneCount).Any(i => SceneManager.GetSceneAt(i).name == name)) continue;
            AsyncOperationHandle<SceneInstance> h = default;
            try {
                h = Addressables.LoadSceneAsync("Scenes/" + name, LoadSceneMode.Additive);
            } catch (Exception e) {
                additiveFailed.Add($"{name}: {e.Message}");
                continue;
            }

            var until = Time.realtimeSinceStartup + 20f;
            while (!h.IsDone && Time.realtimeSinceStartup < until) yield return null;
            if (h.IsDone && h.Status == AsyncOperationStatus.Succeeded) loaded.Add((name, h));
            else additiveFailed.Add($"{name}: {(h.IsDone ? h.OperationException?.Message : "not loaded after 20 s")}");
        }

        if (loaded.Count > 0) yield return new WaitForSecondsRealtime(1f);

        var frames = 1;
        var slice = Stopwatch.StartNew();
        var components = new List<(Component C, string Scene)>();
        var sceneNames = new JArray();
        for (var i = 0; i < SceneManager.sceneCount; i++) {
            var scene = SceneManager.GetSceneAt(i);
            if (!scene.isLoaded) continue;
            sceneNames.Add(scene.name);
            foreach (var root in scene.GetRootGameObjects()) {
                if (root == null) continue;
                components.AddRange(root.GetComponentsInChildren<Component>(true).Where(c => c != null && c is not Transform).Select(c => (c, scene.name)));
                if (slice.ElapsedMilliseconds < budget) continue;
                frames++;
                yield return null;
                slice.Restart();
            }
        }

        foreach (var (c, scene) in components) {
            if (c != null) Visit(run, c, scene, "scene");
            if (slice.ElapsedMilliseconds < budget) continue;
            frames++;
            yield return null;
            slice.Restart();
        }

        if (prefabs) {
            var assets = Resources.FindObjectsOfTypeAll<MonoBehaviour>().Cast<Object>().Concat(Resources.FindObjectsOfTypeAll<ScriptableObject>()).ToList();
            foreach (var a in assets) {
                if (a == null) continue;
                // scene objects were done above; DontDestroyOnLoad ones count as assets
                var inScene = a is MonoBehaviour m && m.gameObject.scene.IsValid() && m.gameObject.scene.name != "DontDestroyOnLoad";
                if (!inScene && SeenAssets.Add(a.GetInstanceID())) {
                    run.Assets++;
                    Visit(run, a, main, "prefab");
                }

                if (slice.ElapsedMilliseconds < budget) continue;
                frames++;
                yield return null;
                slice.Restart();
            }
        }

        foreach (var (name, h) in loaded) {
            var unload = Addressables.UnloadSceneAsync(h);
            var until = Time.realtimeSinceStartup + 10f;
            while (unload.IsValid() && !unload.IsDone && Time.realtimeSinceStartup < until) yield return null;
        }

        var result = new JObject {
            ["scene"] = main, ["scenes"] = sceneNames, ["additiveLoaded"] = new JArray(loaded.Select(l => l.Name)), ["additiveFailed"] = additiveFailed,
            ["refs"] = run.Refs, ["entities"] = run.Entities, ["items"] = run.Items, ["errors"] = run.Errors, ["truncated"] = run.Truncated,
            ["counts"] = new JObject { ["components"] = run.Components, ["fsms"] = run.Fsms, ["assets"] = run.Assets },
            ["ms"] = total.ElapsedMilliseconds, ["frames"] = frames
        };
        if (reset) result["fields"] = new JArray(_fields.OrderBy(f => f, StringComparer.Ordinal));
        req.Result = result;
    }

    private static void Visit(Run run, Object o, string scene, string source) {
        run.Components++;
        run.Scene = scene;
        run.Source = source;
        run.State = "";
        run.Component = o.GetType().Name;
        try {
            run.Path = o is Component c ? EntityCommands.PathOf(c.transform) : "asset:" + o.name;
            switch (o) {
                case PlayMakerFSM f:
                    VisitFsm(run, f);
                    return;
                case FsmTemplate t:
                    if (t.fsm != null) VisitStates(run, t.fsm);
                    return;
                case HealthManager hm: {
                    var p = hm.transform.position;
                    run.Entities.Add(new JObject {
                        ["name"] = hm.name, ["p"] = run.Path, ["hp"] = hm.hp, ["active"] = hm.gameObject.activeInHierarchy, ["x"] = Math.Round(p.x, 2), ["y"] = Math.Round(p.y, 2),
                        ["src"] = source, ["sc"] = scene
                    });
                    break;
                }
            }

            for (var t = o.GetType(); t != null; t = t.BaseType) {
                if (!t.IsGenericType || !t.Name.StartsWith("PersistentItem`", StringComparison.Ordinal)) continue;
                var data = t.GetField("itemData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(o);
                var semi = data?.GetType().GetField("IsSemiPersistent")?.GetValue(data) is true;
                AddItem(run, o, scene, source, data?.GetType().GetField("ID")?.GetValue(data) as string,
                    data?.GetType().GetField("SceneName")?.GetValue(data) as string, semi);
            }

            if (o is GeoRock rock) AddItem(run, o, scene, source, rock.geoRockData?.id, rock.geoRockData?.sceneName, false);

            WalkFields(run, o, FlagRefs.ModeOf(o.GetType().Name), 0, new HashSet<object>());
        } catch (Exception e) {
            run.Error(e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>
    /// A saved object. savedId/savedScene are what the game saves it under: what is set on the component, else the object
    /// name and the base name of its scene (PersistentItem.EnsureSetup). An asset has no scene of its own, so its
    /// savedScene is null unless one is set.
    /// </summary>
    private static void AddItem(Run run, Object o, string scene, string source, string? id, string? savedScene, bool semi) {
        var savedId = string.IsNullOrEmpty(id) ? o.name : id;
        if (string.IsNullOrEmpty(savedScene)) savedScene = source == "scene" ? global::GameManager.GetBaseSceneName(scene) : null;
        run.Items.Add(new JObject {
            ["id"] = savedId, ["type"] = o.GetType().Name, ["p"] = run.Path, ["src"] = source, ["sc"] = scene,
            ["name"] = o.name, ["savedId"] = savedId, ["savedScene"] = savedScene, ["semi"] = semi
        });
    }

    private static void VisitFsm(Run run, PlayMakerFSM f) {
        run.Fsms++;
        var own = f.Fsm;
        var template = f.FsmTemplate;
        // an object that never woke has its template's states only in the template
        var fsm = own != null && own.Initialized || template == null || template.fsm == null ? own : template.fsm;
        if (fsm == null) return;
        run.Component = "FSM " + f.FsmName;
        VisitStates(run, fsm);
        // variables hold the field names the actions use (and the per-object overrides of a template)
        run.State = "";
        if (own != null) VisitVariables(run, own.Variables);
        if (fsm != own) VisitVariables(run, fsm.Variables);
    }

    private static void VisitVariables(Run run, FsmVariables? vars) {
        if (vars == null) return;
        foreach (var v in vars.StringVariables) {
            if (v == null) continue;
            if (v.Value != null && _fields!.Contains(v.Value)) run.Add(v.Value, FlagRefs.Ref, $"variable {v.Name}");
        }

        foreach (var v in vars.BoolVariables) if (v?.Name != null && _fields!.Contains(v.Name)) run.Add(v.Name, FlagRefs.Ref, "variable of that name");
    }

    private static void VisitStates(Run run, Fsm fsm) {
        foreach (var state in fsm.States ?? []) {
            if (state == null) continue;
            run.State = state.Name;
            try {
                state.Fsm ??= fsm;
                foreach (var action in state.Actions ?? []) {
                    if (action == null) continue;
                    var type = action.GetType();
                    var mode = FlagRefs.ModeOf(type.Name);
                    var value = mode == FlagRefs.Write ? WrittenValue(action) : null;
                    foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) {
                        if (field.DeclaringType == typeof(FsmStateAction)) continue;
                        Walk(run, field.GetValue(action), mode, value, type.Name + "." + field.Name, 1, new HashSet<object>());
                    }
                }
            } catch (Exception e) {
                // actions that cannot be built: the serialized strings still name the fields
                run.Error($"state {state.Name}: {e.GetType().Name}");
                Walk(run, state.ActionData, FlagRefs.Ref, null, "actionData", 1, new HashSet<object>());
            }
        }
    }

    /// <summary>What a setting action writes: its value-like parameter.</summary>
    private static string? WrittenValue(object action) {
        foreach (var name in new[] { "value", "Value", "boolValue", "setValue", "intValue", "amount", "stringValue", "floatValue" }) {
            var v = action.GetType().GetField(name)?.GetValue(action);
            switch (v) {
                case NamedVariable n: return n.UseVariable && !string.IsNullOrEmpty(n.Name) ? "var " + n.Name : n.ToString();
                case bool or int or float or string: return v.ToString();
            }
        }

        return null;
    }

    private static FieldInfo[] SerializedFields(Type type) {
        if (Serialized.TryGetValue(type, out var cached)) return cached;
        var list = new List<FieldInfo>();
        for (var t = type; t != null && t != typeof(object) && t != typeof(MonoBehaviour) && t != typeof(ScriptableObject) && t != typeof(Component) && t != typeof(Object); t = t.BaseType) {
            list.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(f => !f.IsNotSerialized && (f.IsPublic || f.IsDefined(typeof(SerializeField), false) || f.IsDefined(typeof(SerializeReference), false))));
        }

        return Serialized[type] = list.ToArray();
    }

    private static void WalkFields(Run run, object o, string mode, int depth, HashSet<object> seen) {
        foreach (var field in SerializedFields(o.GetType())) Walk(run, field.GetValue(o), mode, null, field.Name, depth + 1, seen);
    }

    private static void Walk(Run run, object? v, string mode, string? value, string via, int depth, HashSet<object> seen) {
        switch (v) {
            case null:
                return;
            case string s:
                if (_fields!.Contains(s)) run.Add(s, mode, value ?? (mode == FlagRefs.Ref ? "in " + via : null));
                return;
            case FsmString fs:
                Walk(run, fs.Value, mode, value, via, depth, seen);
                return;
            case NamedVariable nv:
                if (nv.Name != null && _fields!.Contains(nv.Name)) run.Add(nv.Name, FlagRefs.Ref, "variable of that name");
                return;
            case Object:
                return; // other objects are visited on their own
        }

        var type = v.GetType();
        if (type.IsPrimitive || type.IsEnum || depth > MaxDepth) return;
        if (!type.IsValueType && !seen.Add(v)) return;
        if (v is IList list) {
            for (var i = 0; i < list.Count && i < MaxList; i++) Walk(run, list[i], mode, value, via, depth + 1, seen);
            return;
        }

        if (type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true) return;

        // PlayerDataTest.Test and alike: the field and the value it is compared with
        if (type.GetField("FieldName")?.GetValue(v) is string name && _fields!.Contains(name)) {
            var kind = type.GetField("Type")?.GetValue(v)?.ToString();
            var expect = type.GetField(kind switch { "Int" or "Enum" => "IntValue", "Float" => "FloatValue", "String" => "StringValue", _ => "BoolValue" })?.GetValue(v);
            run.Add(name, FlagRefs.Read, expect?.ToString());
            return;
        }

        // UnityEvent calls name the method that decides whether the string argument is written
        if (type.GetField("m_MethodName", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(v) is string method) mode = FlagRefs.ModeOf(method);
        foreach (var field in SerializedFields(type)) Walk(run, field.GetValue(v), mode, value, field.Name, depth + 1, seen);
    }
}
