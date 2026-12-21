using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// Generic live-patching commands for a driver that hits a blocked scenario (cutscene, scripted gate, boss trigger):
/// reflect/get|set|call|undo|denylist, go/find, go/set-active, component/enable and wait/until. Everything runs on the main
/// thread, values are JSON-converted. Mutations are logged for reflect/undo (and undo/mark), emitted as [SSMP-TEST] events
/// (reflect_set, reflect_call, go_set_active, component_enable) and refused in the default (single-player) save folder;
/// save/IO/process/exit APIs are blocked by <see cref="ReflectGuard"/> in every folder.
///
/// Target of reflect/*: either a static member (type = full or unique simple type name) or an instance
/// (go = hierarchy path [Scene:path] or name with * ? wildcards, optional component = component type name, index = which match)
/// or instanceId. member = "a.b.c" nested path; segments may carry an index: items[2], dict[key].
/// </summary>
internal sealed class ReflectCommands {
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private readonly HarnessPlugin _plugin;
    private readonly FsmCommands _fsm;

    public ReflectCommands(HarnessPlugin plugin, FsmCommands fsm) {
        _plugin = plugin;
        _fsm = fsm;
    }

    // Undo log ----------------------------------------------------------------------------------------------------------

    private sealed class UndoItem {
        public int Index;
        public string Description = "";
        public Action? Undo;
    }

    private static readonly List<UndoItem> UndoLog = new();
    private static int _counter;
    private static readonly Dictionary<string, int> Marks = new();

    /// <summary>Records a reversible mutation (or an irreversible one with undo == null).</summary>
    internal static void LogUndo(string description, Action? undo) => UndoLog.Add(new UndoItem { Index = ++_counter, Description = description, Undo = undo });

    /// <summary>Called by undo/mark so reflect/undo mark=NAME works with the same names.</summary>
    internal static void MarkPosition(string name) => Marks[name] = _counter;

    internal static void Emit(HarnessPlugin plugin, string name, JObject data) {
        plugin.Events.Add(new JObject { ["kind"] = "ssmp-test", ["name"] = name, ["data"] = data });
        plugin.Log.LogInfo($"[{name}] {data.ToString(Newtonsoft.Json.Formatting.None)}");
    }

    /// <summary>Refuses mutations unless SSMP's multiplayer save folder is active (SaveGuard). Reads are never refused.</summary>
    internal static void RequireMutation(HarnessPlugin plugin, CommandRequest req) => SaveGuard.Require(plugin.Ssmp, req, plugin.Log);

    public void Register(CommandDispatcher d) {
        const string target = "Target: static type=NAME (full or unique simple type name, any loaded assembly) | instance go=PATH|NAME (hierarchy path, optionally Scene:path; * ? wildcards) " +
                              "[component=TypeName] [componentIndex=N (default 0: which of several components of that type, in GetComponents order; results report components/componentIndex)] [index=N (which of several matching GameObjects)] | instanceId=N. member = field/property path \"a.b.c\" (segments may index: list[2]). ";
        d.RegisterSync("reflect/get", "Read a field/property (nested path) as JSON. " + target + "Args: member (required), depth=1 (object expansion). Never refused (read-only), but the denylist (save/IO/process APIs) applies. See reflect/denylist.", Get);
        d.RegisterSync("reflect/set", "Set a field/property (nested path; struct members are written back). " + target + "Args: member, value (JSON; enums by name, Vector2/3/Color as {x,y,z}/{r,g,b,a}, GameObject by path string). " +
                                      "Refused in the default save folder; logged for reflect/undo; emits reflect_set.", Set);
        d.RegisterSync("reflect/call", "Call a method (overload picked by args count / argTypes). " + target + "Args: member (method name, may be a path ending in the method), args=[..], argTypes=[..]?, run=false (true: run a returned IEnumerator as a coroutine). " +
                                       "Refused in the default save folder unless the name looks like a getter (Get*/Is*/Has*/Can*/Find*/To*); emits reflect_call (not undoable). " +
                                       "ToolItemManager.SetEquippedCrest is refused (use crest/equip; override: allowRawCrestSet=true).", Call);
        d.RegisterSync("reflect/undo", "Revert reflect/set, go/set-active, component/enable, fsm/set-state, fsm/set-var changes (newest first). Args: mark=NAME (since undo/mark NAME) | count=N | all=true; dryRun=false. Without those it lists the log.", Undo);
        d.RegisterSync("reflect/denylist", "Show what reflect/* refuses (types, namespaces, member name patterns).", _ => new JObject {
            ["types"] = "System.IO.*, System.Diagnostics.*, System.Reflection.*, System.Runtime.*, System.Net.*, System.Security.*, System.Type/Activator/AppDomain/Environment/Delegate/GC/Console, " +
                        "UnityEngine.Application/PlayerPrefs/JsonUtility/Resources/Windows/Networking, BepInEx.*, HarmonyLib.*, MonoMod.*, Mono.*, SSMPTestHarness.*, Newtonsoft.*, simple names starting with Platform or containing SaveGame/SaveSlot/SaveProvider/SaveManager/SaveRestore/FileUtil/FileSystem/Storage",
            ["members"] = "names starting with Save/Write/Delete/Erase/Quit/Exit/Kill/Serialize/Deserialize/Dump/ClearSave/ClearSlot or containing SaveGame/SaveSlot/SaveFile/WriteSave/DeleteSave/LoadAssembly/LoadFrom/LoadFile/Process/Shell",
            ["defaultSaveFolder"] = "all mutating reflect/go/fsm ops refused (default_saves_protected); reflect/call only for getter-like names"
        });
        d.RegisterSync("go/find", "Find GameObjects. Args: name? (exact, or glob with * ?), path? (glob over the hierarchy path, Scene:path ok), contains? (substring of name), component? (type name, incl. base classes), scene?, " +
                                  "includeInactive=true, limit=100. Result: matches [{index, path, scene, activeSelf, active, instanceId, components, componentCounts (only types occurring more than once)}]. Use index with reflect/*, fsm/* (instanceId).", GoFind);
        d.RegisterSync("go/set-active", "SetActive on a GameObject. Args: go|instanceId [index], active (bool). Refused in the default save folder; undoable.", GoSetActive);
        d.RegisterSync("component/enable", "Set Behaviour.enabled (or Collider/Renderer enabled) of a component. Args: go|instanceId [index], component (type name), componentIndex=0 (which of several components of that type; result reports components/componentIndex), enabled (bool). Refused in the default save folder; undoable.", ComponentEnable);
        d.Register("wait/until", "Poll a condition each frame until it holds or timeoutMs (default 10000, never longer than the command timeout). Condition source (one of): " +
                                 "reflect={reflect/get args}, fsm={fsm target args: path|name|match, fsm?} (value = active state; any=true: any matching FSM), hero=\"controllable\", playerdata=NAME, scene=true (current scene name), go={go/find args} (value = match count). " +
                                 "op = eq (default) | ne | gt | ge | lt | le | truthy | falsy | exists | contains | matches (regex); value = JSON. Result {met, value, waitedMs}; error wait_timeout otherwise.", WaitUntil);
    }

    // Type / target resolution ------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, Type?> TypeCache = new(StringComparer.Ordinal);

    internal static Type FindType(string name) {
        if (TypeCache.TryGetValue(name, out var cached) && cached != null) return cached;
        Type? found = null;
        var simpleMatches = new List<Type>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
            try {
                var t = asm.GetType(name, false);
                if (t != null) { found = t; break; }
                if (!name.Contains('.')) {
                    Type[] types;
                    try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray()!; }
                    simpleMatches.AddRange(types.Where(x => x.Name == name));
                }
            } catch (Exception) {
                // dynamic / unreadable assembly
            }
        }

        if (found == null && simpleMatches.Count == 1) found = simpleMatches[0];
        if (found == null && simpleMatches.Count > 1) {
            throw new HarnessException("ambiguous", $"Type name '{name}' is ambiguous; use the full name: {string.Join(", ", simpleMatches.Take(8).Select(t => t.FullName))}");
        }

        if (found == null) throw new HarnessException("not_found", $"No loaded type '{name}'");
        TypeCache[name] = found;
        return found;
    }

    private static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static bool HasType(Component c, string typeName) {
        for (var t = c.GetType(); t != null; t = t.BaseType) {
            if (string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase) || string.Equals(t.FullName, typeName, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static string QualifiedPath(GameObject g) => g.scene.name + ":" + EntityCommands.PathOf(g.transform);

    private static List<GameObject> FindObjects(JObject a) {
        var name = (string?) a["name"];
        var path = (string?) a["path"];
        var contains = (string?) a["contains"];
        var comp = (string?) a["component"];
        var scene = (string?) a["scene"];
        var includeInactive = (bool?) a["includeInactive"] ?? true;
        Regex? nameRx = name != null ? Glob(name) : null;
        Regex? pathRx = path != null ? Glob(path) : null;
        var all = UnityEngine.Object.FindObjectsByType<Transform>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None)
            .Where(t => t != null && t.gameObject.scene.IsValid());
        var list = new List<GameObject>();
        foreach (var t in all) {
            var g = t.gameObject;
            if (scene != null && !string.Equals(g.scene.name, scene, StringComparison.OrdinalIgnoreCase)) continue;
            if (nameRx != null && !nameRx.IsMatch(g.name)) continue;
            if (contains != null && g.name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (pathRx != null) {
                var p = EntityCommands.PathOf(t);
                if (!pathRx.IsMatch(p) && !pathRx.IsMatch(g.scene.name + ":" + p)) continue;
            }

            if (comp != null && !g.GetComponents<Component>().Any(c => c != null && HasType(c, comp))) continue;
            list.Add(g);
        }

        return list.OrderBy(g => QualifiedPath(g), StringComparer.Ordinal).ThenBy(g => g.GetInstanceID()).ToList();
    }

    /// <summary>The go/path/name argument of reflect/*, go/* and component/*: the same shapes as go/find (name or path with wildcards).</summary>
    private static GameObject ResolveGo(JObject a, out int matches) {
        matches = 1;
        if ((int?) a["instanceId"] is { } id) {
            var g = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .FirstOrDefault(t => t != null && t.gameObject.GetInstanceID() == id)?.gameObject;
            return g ?? throw new HarnessException("not_found", $"No object with instanceId {id}");
        }

        var go = (string?) a["go"] ?? throw new HarnessException("bad_args", "Give go (path or name, wildcards ok) or instanceId");
        var q = new JObject { ["scene"] = a["scene"], ["includeInactive"] = true };
        // A hierarchy path (contains '/' or Scene:) matches the path; a plain name matches the object name.
        if (go.Contains('/') || go.Contains(':')) q["path"] = go; else q["name"] = go;
        var found = FindObjects(q);
        if (found.Count == 0) throw new HarnessException("not_found", $"No GameObject matches '{go}'");
        matches = found.Count;
        var index = (int?) a["index"] ?? 0;
        if (index < 0 || index >= found.Count) throw new HarnessException("bad_args", $"index {index} out of range ({found.Count} matches)");
        return found[index];
    }

    /// <summary>All components of go matching the type name (incl. base classes), in GetComponents order.</summary>
    private static List<Component> MatchingComponents(GameObject go, string comp) => go.GetComponents<Component>().Where(x => x != null && HasType(x, comp)).ToList();

    /// <summary>Picks the componentIndex-th (default 0) of the matching components; bad_args when out of range.</summary>
    private static Component PickComponent(List<Component> matching, int? componentIndex, string description, string comp, GameObject go) {
        if (matching.Count == 0) {
            throw new HarnessException("not_found", $"{description} has no component '{comp}' (has: {string.Join(", ", go.GetComponents<Component>().Where(x => x != null).Select(x => x.GetType().Name))})");
        }

        var i = componentIndex ?? 0;
        if (i < 0 || i >= matching.Count) throw new HarnessException("bad_args", $"componentIndex {i} out of range ({matching.Count} matching components)");
        return matching[i];
    }

    /// <summary>The components / componentIndex (+ note when ambiguous and no componentIndex was given) result fields.</summary>
    private static JObject CompInfo(int count, int index, bool given) {
        var o = new JObject { ["components"] = count, ["componentIndex"] = index };
        if (count > 1 && !given) o["note"] = $"{count} components of this type; used index 0, pass componentIndex";
        return o;
    }

    private static int? ComponentIndexArg(JObject a) => a["componentIndex"] == null || a["componentIndex"]!.Type == JTokenType.Null ? null : (int) a["componentIndex"]!;

    private static object ResolveInstanceTarget(JObject a, out Type type, out string description, out int matches, out JObject? compInfo) {
        compInfo = null;
        var go = ResolveGo(a, out matches);
        description = QualifiedPath(go);
        var comp = (string?) a["component"];
        if (string.IsNullOrEmpty(comp) || comp!.Equals("GameObject", StringComparison.OrdinalIgnoreCase)) {
            type = go.GetType();
            return go;
        }

        var matching = MatchingComponents(go, comp);
        var ci = ComponentIndexArg(a);
        var c = PickComponent(matching, ci, description, comp, go);
        compInfo = CompInfo(matching.Count, ci ?? 0, ci != null);
        description += "#" + c.GetType().Name;
        type = c.GetType();
        return c;
    }

    // Member walking ----------------------------------------------------------------------------------------------------

    private static readonly Regex Segment = new(@"^([^\[\]]*)((?:\[[^\]]*\])*)$", RegexOptions.Compiled);

    private static IEnumerable<Type> Chain(Type t) {
        for (; t != null; t = t.BaseType!) yield return t;
    }

    private static FieldInfo? FindField(Type t, string n, bool? isStatic = null) {
        foreach (var c in Chain(t)) {
            var f = c.GetField(n, All | BindingFlags.DeclaredOnly);
            if (f != null && (isStatic == null || f.IsStatic == isStatic)) return f;
        }

        return null;
    }

    private static PropertyInfo? FindProp(Type t, string n) {
        foreach (var c in Chain(t)) {
            try {
                var p = c.GetProperty(n, All | BindingFlags.DeclaredOnly, null, null, Type.EmptyTypes, null) ?? c.GetProperty(n, All | BindingFlags.DeclaredOnly);
                if (p != null) return p;
            } catch (AmbiguousMatchException) {
                // indexer-like duplicate names: skip
            }
        }

        return null;
    }

    private static void Deny(string? reason) {
        if (reason != null) throw new HarnessException("reflect_denied", reason + ". reflect/* will not touch save, IO, process or code-loading APIs.");
    }

    private static void CheckObject(object? o) {
        if (o != null) Deny(ReflectGuard.CheckType(o.GetType().FullName));
    }

    private sealed class Hop {
        public object? Container; // null = static
        public Type ContainerType = null!;
        public string Member = "";
        public object? Value;
    }

    private static (string name, List<string> indexes) ParseSegment(string seg) {
        var m = Segment.Match(seg);
        if (!m.Success) throw new HarnessException("bad_args", $"Bad member segment '{seg}'");
        var idx = new List<string>();
        foreach (Match x in Regex.Matches(m.Groups[2].Value, @"\[([^\]]*)\]")) idx.Add(x.Groups[1].Value);
        return (m.Groups[1].Value, idx);
    }

    private static object? Index(object? o, string key, out Action<object?>? setter, out Type elementType) {
        setter = null;
        elementType = typeof(object);
        if (o == null) throw new HarnessException("null_reference", $"Cannot index [{key}] on null");
        if (o is Array arr) {
            var i = int.Parse(key, CultureInfo.InvariantCulture);
            elementType = arr.GetType().GetElementType()!;
            setter = v => arr.SetValue(v, i);
            return arr.GetValue(i);
        }

        if (o is IList list) {
            var i = int.Parse(key, CultureInfo.InvariantCulture);
            var lt = o.GetType().GetInterfaces().FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IList<>));
            elementType = lt?.GetGenericArguments()[0] ?? typeof(object);
            setter = v => list[i] = v;
            return list[i];
        }

        if (o is IDictionary dict) {
            var dt = o.GetType().GetInterfaces().FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IDictionary<,>));
            var keyType = dt?.GetGenericArguments()[0] ?? typeof(string);
            elementType = dt?.GetGenericArguments()[1] ?? typeof(object);
            var k = FromJson(JToken.Parse(key.Length > 0 && (char.IsDigit(key[0]) || key[0] == '-' || key[0] == '"' || key == "true" || key == "false") ? key : JsonQuote(key)), keyType);
            setter = v => dict[k!] = v;
            return dict[k!];
        }

        throw new HarnessException("bad_args", $"{o.GetType().Name} is not indexable");
    }

    private static string JsonQuote(string s) => new JValue(s).ToString(Newtonsoft.Json.Formatting.None);

    /// <summary>Reads one segment from (container) or the static type; returns the value and the member's declared type.</summary>
    private static object? ReadMember(object? container, Type type, string name, out Type memberType) {
        Deny(ReflectGuard.CheckMember(type.FullName, name));
        var f = FindField(type, name, container == null ? true : null);
        if (f != null) {
            Deny(ReflectGuard.CheckMember(f.DeclaringType?.FullName, name));
            memberType = f.FieldType;
            return f.GetValue(f.IsStatic ? null : container);
        }

        var p = FindProp(type, name);
        if (p != null && p.CanRead) {
            Deny(ReflectGuard.CheckMember(p.DeclaringType?.FullName, name));
            memberType = p.PropertyType;
            var isStatic = p.GetGetMethod(true)?.IsStatic ?? false;
            return p.GetValue(isStatic ? null : container);
        }

        throw new HarnessException("not_found", $"{type.FullName} has no readable field/property '{name}'");
    }

    private static void WriteMember(object? container, Type type, string name, object? value) {
        Deny(ReflectGuard.CheckMember(type.FullName, name));
        var f = FindField(type, name, container == null ? true : null);
        if (f != null) {
            Deny(ReflectGuard.CheckMember(f.DeclaringType?.FullName, name));
            f.SetValue(f.IsStatic ? null : container, value);
            return;
        }

        var p = FindProp(type, name);
        if (p != null && p.CanWrite) {
            Deny(ReflectGuard.CheckMember(p.DeclaringType?.FullName, name));
            var isStatic = p.GetSetMethod(true)?.IsStatic ?? false;
            p.SetValue(isStatic ? null : container, value);
            return;
        }

        throw new HarnessException("not_found", $"{type.FullName} has no writable field/property '{name}'");
    }

    /// <summary>
    /// Walks a.b.c[1].d from the start object. Returns the hops (container, member, value) so struct writes can be propagated back.
    /// <paramref name="upTo"/> = number of path segments to walk (the rest is handled by the caller).
    /// </summary>
    private static (object? value, Type type, List<Hop> hops) Walk(object? start, Type startType, IReadOnlyList<string> segments, int upTo) {
        var hops = new List<Hop>();
        var cur = start;
        var curType = startType;
        for (var i = 0; i < upTo; i++) {
            var (name, idx) = ParseSegment(segments[i]);
            if (name.Length > 0) {
                var container = cur;
                var ctype = cur?.GetType() ?? curType;
                cur = ReadMember(container, ctype, name, out var mt);
                hops.Add(new Hop { Container = container, ContainerType = ctype, Member = name, Value = cur });
                curType = mt;
            }

            foreach (var k in idx) {
                cur = Index(cur, k, out _, out var et);
                curType = et;
            }

            CheckObject(cur);
        }

        return (cur, cur?.GetType() ?? curType, hops);
    }

    private static string[] SplitMember(string member) {
        // Split on '.' outside [..].
        var parts = new List<string>();
        var depth = 0;
        var sb = new System.Text.StringBuilder();
        foreach (var ch in member) {
            if (ch == '[') depth++;
            if (ch == ']') depth--;
            if (ch == '.' && depth == 0) { parts.Add(sb.ToString()); sb.Clear(); } else sb.Append(ch);
        }

        parts.Add(sb.ToString());
        return parts.Where(p => p.Length > 0).ToArray();
    }

    private object? Start(JObject a, out Type type, out string description) => Start(a, out type, out description, out _);

    private object? Start(JObject a, out Type type, out string description, out JObject? compInfo) {
        compInfo = null;
        if (a["go"] != null || a["instanceId"] != null) {
            var o = ResolveInstanceTarget(a, out type, out description, out _, out compInfo);
            return o;
        }

        var typeName = (string?) a["type"] ?? throw new HarnessException("bad_args", "Give type (static) or go/instanceId (instance)");
        type = FindType(typeName);
        Deny(ReflectGuard.CheckType(type.FullName));
        description = type.FullName ?? typeName;
        return null;
    }

    // Values ------------------------------------------------------------------------------------------------------------

    internal static JToken ToJson(object? v, int depth = 1) {
        switch (v) {
            case null: return JValue.CreateNull();
            case string s: return s;
            case bool b: return b;
            case int or long or short or byte or sbyte or ushort or uint or ulong: return new JValue(v);
            case float f: return float.IsFinite(f) ? Math.Round(f, 4) : f.ToString(CultureInfo.InvariantCulture);
            case double dd: return double.IsFinite(dd) ? Math.Round(dd, 4) : dd.ToString(CultureInfo.InvariantCulture);
            case Enum e: return e.ToString();
            case Vector2 v2: return new JObject { ["x"] = Math.Round(v2.x, 4), ["y"] = Math.Round(v2.y, 4) };
            case Vector3 v3: return new JObject { ["x"] = Math.Round(v3.x, 4), ["y"] = Math.Round(v3.y, 4), ["z"] = Math.Round(v3.z, 4) };
            case Quaternion q: return new JObject { ["x"] = q.x, ["y"] = q.y, ["z"] = q.z, ["w"] = q.w };
            case Color c: return new JObject { ["r"] = c.r, ["g"] = c.g, ["b"] = c.b, ["a"] = c.a };
            case GameObject go: return new JObject { ["$type"] = "GameObject", ["path"] = go == null ? null : QualifiedPath(go), ["activeSelf"] = go != null && go.activeSelf };
            case Component comp: return new JObject { ["$type"] = comp.GetType().FullName, ["path"] = comp == null ? null : QualifiedPath(comp.gameObject) };
            case UnityEngine.Object uo: return new JObject { ["$type"] = uo.GetType().FullName, ["name"] = uo.name };
            case IDictionary dict: {
                var o = new JObject();
                var n = 0;
                foreach (DictionaryEntry de in dict) {
                    if (n++ >= 50) { o["..."] = $"{dict.Count} entries"; break; }
                    o[de.Key?.ToString() ?? "null"] = depth > 0 ? ToJson(de.Value, depth - 1) : de.Value?.ToString();
                }

                return o;
            }
            case IEnumerable en: {
                var arr = new JArray();
                var n = 0;
                foreach (var item in en) {
                    if (n++ >= 50) { arr.Add("..."); break; }
                    arr.Add(depth > 0 ? ToJson(item, depth - 1) : item?.ToString());
                }

                return arr;
            }
        }

        var t = v.GetType();
        if (depth <= 0) return $"{t.FullName}: {v}";
        var obj = new JObject { ["$type"] = t.FullName, ["toString"] = v.ToString() };
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance).Take(60)) {
            try { obj[f.Name] = ToJson(f.GetValue(v), depth - 1); } catch (Exception) { /* skip */ }
        }

        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0).Take(60)) {
            try {
                if (ReflectGuard.CheckMember(t.FullName, p.Name) != null) continue;
                obj[p.Name] = ToJson(p.GetValue(v), depth - 1);
            } catch (Exception) { /* skip */ }
        }

        return obj;
    }

    private static float F(JToken? t, float def = 0) => t == null || t.Type == JTokenType.Null ? def : t.Value<float>();

    internal static object? FromJson(JToken? t, Type target) {
        if (t == null || t.Type == JTokenType.Null) return target.IsValueType ? Activator.CreateInstance(target) : null;
        var nt = Nullable.GetUnderlyingType(target) ?? target;
        // Object reference by name: {"$tool": "Curve Claws"} (ToolItem lookup through ToolItemManager / tools/list names).
        if (t is JObject refObj && refObj["$tool"] is { Type: JTokenType.String } toolName) {
            var tool = ToolCommands.Find((string) toolName!) ?? throw new HarnessException("not_found", $"no tool named '{(string) toolName!}'");
            if (!nt.IsInstanceOfType(tool)) throw new HarnessException("bad_args", $"$tool '{tool.name}' is a ToolItem, parameter is {nt.Name}");
            return tool;
        }

        if (nt == typeof(object)) return t.Type == JTokenType.Integer ? (object) t.Value<int>() : ((JValue) t).Value;
        if (nt.IsEnum) return t.Type == JTokenType.String ? Enum.Parse(nt, (string) t!, true) : Enum.ToObject(nt, t.Value<long>());
        if (nt == typeof(Vector2)) return t is JArray a2 ? new Vector2(F(a2[0]), F(a2[1])) : new Vector2(F(t["x"]), F(t["y"]));
        if (nt == typeof(Vector3)) return t is JArray a3 ? new Vector3(F(a3[0]), F(a3[1]), F(a3.Count > 2 ? a3[2] : null)) : new Vector3(F(t["x"]), F(t["y"]), F(t["z"]));
        if (nt == typeof(Quaternion)) return new Quaternion(F(t["x"]), F(t["y"]), F(t["z"]), F(t["w"], 1));
        if (nt == typeof(Color)) return new Color(F(t["r"]), F(t["g"]), F(t["b"]), F(t["a"], 1));
        if (nt == typeof(GameObject)) return ResolveGo(new JObject { ["go"] = t.Type == JTokenType.String ? t : t["path"] ?? t["go"] }, out _);
        if (typeof(Component).IsAssignableFrom(nt)) {
            var go = ResolveGo(new JObject { ["go"] = t.Type == JTokenType.String ? t : t["path"] ?? t["go"] }, out _);
            return go.GetComponent(nt) ?? throw new HarnessException("not_found", $"{go.name} has no {nt.Name}");
        }

        if (nt == typeof(string)) return t.Type == JTokenType.String ? (string?) t : t.ToString(Newtonsoft.Json.Formatting.None);
        try {
            return t.ToObject(nt);
        } catch (Exception e) {
            throw new HarnessException("bad_args", $"Cannot convert {t.ToString(Newtonsoft.Json.Formatting.None)} to {nt.Name}: {e.Message}");
        }
    }

    // reflect/get | set | call ------------------------------------------------------------------------------------------

    internal JToken GetValue(JObject a, out string description) => GetValue(a, out description, out _);

    private JToken GetValue(JObject a, out string description, out JObject? compInfo) {
        var start = Start(a, out var type, out description, out compInfo);
        var segs = SplitMember(((string?) a["member"]) ?? throw new HarnessException("bad_args", "member is required"));
        if (segs.Length == 0) return ToJson(start, (int?) a["depth"] ?? 1);
        var (value, _, _) = Walk(start, type, segs, segs.Length);
        return ToJson(value, (int?) a["depth"] ?? 1);
    }

    private JToken Get(CommandRequest req) {
        var v = GetValue(req.Args, out var desc, out var ci);
        var res = new JObject { ["target"] = desc, ["member"] = req.Str("member"), ["value"] = v };
        if (ci != null) res.Merge(ci);
        return res;
    }

    private JToken Set(CommandRequest req) {
        RequireMutation(_plugin, req);
        var a = req.Args;
        var start = Start(a, out var type, out var desc, out var compInfo);
        var segs = SplitMember(req.RequireStr("member"));
        if (segs.Length == 0) throw new HarnessException("bad_args", "member is required");
        if (a["value"] == null) throw new HarnessException("bad_args", "value is required (use null explicitly for null)");
        var (parent, ptype, hops) = Walk(start, type, segs, segs.Length - 1);
        var (lastName, lastIdx) = ParseSegment(segs[^1]);
        object? old;
        Action<object?> write;
        Type valueType;
        Action? writeBack = null;
        if (lastName.Length > 0 && lastIdx.Count == 0) {
            old = ReadMember(parent, ptype, lastName, out valueType);
            write = v => WriteMember(parent, ptype, lastName, v);
        } else {
            // member[idx]...: walk the member, then set the element of the last index.
            object? holder = parent;
            var htype = ptype;
            if (lastName.Length > 0) { holder = ReadMember(parent, ptype, lastName, out htype); }
            for (var i = 0; i < lastIdx.Count - 1; i++) holder = Index(holder, lastIdx[i], out _, out _);
            old = Index(holder, lastIdx[^1], out var setter, out valueType);
            if (setter == null) throw new HarnessException("bad_args", "Element is not settable");
            write = setter;
        }

        var newValue = FromJson(a["value"], valueType);
        var oldJson = ToJson(old, 0);
        write(newValue);
        // Struct parents were mutated as boxed copies: write them back up the chain (transform.position.x etc.).
        if (ptype.IsValueType && hops.Count > 0 && lastIdx.Count == 0) {
            object? boxed = parent;
            for (var i = hops.Count - 1; i >= 0; i--) {
                var hop = hops[i];
                WriteMember(hop.Container, hop.ContainerType, hop.Member, boxed);
                if (hop.ContainerType.IsValueType && i > 0) boxed = hop.Container; else break;
            }
        }

        _ = writeBack;
        var undoWrite = write;
        var oldRaw = old;
        var captured = parent;
        LogUndo($"reflect/set {desc} {req.Str("member")} = {a["value"]!.ToString(Newtonsoft.Json.Formatting.None)} (was {oldJson.ToString(Newtonsoft.Json.Formatting.None)})", () => {
            undoWrite(oldRaw);
            if (ptype.IsValueType && hops.Count > 0 && lastIdx.Count == 0) {
                object? boxed = captured;
                for (var i = hops.Count - 1; i >= 0; i--) {
                    WriteMember(hops[i].Container, hops[i].ContainerType, hops[i].Member, boxed);
                    if (hops[i].ContainerType.IsValueType && i > 0) boxed = hops[i].Container; else break;
                }
            }
        });
        var nowJson = ToJson(ReadBack(start, type, segs), 0);
        Emit(_plugin, "reflect_set", new JObject { ["target"] = desc, ["member"] = req.Str("member"), ["old"] = oldJson, ["new"] = nowJson });
        var setRes = new JObject { ["target"] = desc, ["member"] = req.Str("member"), ["old"] = oldJson, ["new"] = nowJson };
        if (compInfo != null) setRes.Merge(compInfo);
        return setRes;
    }

    private static object? ReadBack(object? start, Type type, string[] segs) => Walk(start, type, segs, segs.Length).value;

    private JToken Call(CommandRequest req) {
        var a = req.Args;
        var start = Start(a, out var type, out var desc, out var compInfo);
        var segs = SplitMember(req.RequireStr("member"));
        if (segs.Length == 0) throw new HarnessException("bad_args", "member is required");
        var method = ParseSegment(segs[^1]).name;
        Deny(ReflectGuard.CheckMember(type.FullName, method));
        if (!ReflectGuard.LooksReadOnly(method)) RequireMutation(_plugin, req);
        if (ReflectGuard.CheckCrestCall(type.FullName, method, req.Bool("allowRawCrestSet") ?? false) is { } crestRefusal) throw new HarnessException("use_crest_equip", crestRefusal);
        var (target, ttype, _) = Walk(start, type, segs, segs.Length - 1);
        var actualType = target?.GetType() ?? ttype;
        var args = a["args"] as JArray ?? new JArray();
        var argTypes = (a["argTypes"] as JArray)?.Select(x => (string) x!).ToArray();
        var candidates = Chain(actualType)
            .SelectMany(c => c.GetMethods(All | BindingFlags.DeclaredOnly))
            .Where(m => m.Name == method && !m.ContainsGenericParameters && (target != null || m.IsStatic))
            .Where(m => { var ps = m.GetParameters(); return args.Count <= ps.Length && args.Count >= ps.Count(p => !p.IsOptional); })
            .OrderBy(m => m.GetParameters().Length == args.Count ? 0 : 1)
            .ToList();
        if (argTypes != null) candidates = candidates.Where(m => m.GetParameters().Select(p => p.ParameterType.Name).Take(argTypes.Length).SequenceEqual(argTypes, StringComparer.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) throw new HarnessException("not_found", $"{actualType.FullName} has no method '{method}' taking {args.Count} argument(s)");
        Exception? last = null;
        foreach (var m in candidates) {
            Deny(ReflectGuard.CheckMember(m.DeclaringType?.FullName, m.Name));
            object?[] converted;
            try {
                var ps = m.GetParameters();
                converted = ps.Select((p, i) => i < args.Count ? FromJson(args[i], p.ParameterType) : p.DefaultValue).ToArray();
            } catch (HarnessException e) {
                last = e;
                continue;
            }

            object? result;
            try {
                result = m.Invoke(m.IsStatic ? null : target, converted);
            } catch (TargetInvocationException e) {
                throw new HarnessException("call_failed", $"{actualType.Name}.{method} threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}");
            }

            var ran = false;
            if (result is IEnumerator en && (a["run"] != null && (bool) a["run"]!)) {
                _plugin.StartCoroutine(en);
                ran = true;
                result = null;
            }

            var json = ToJson(result, (int?) a["depth"] ?? 1);
            LogUndo($"reflect/call {desc} {req.Str("member")}({args.ToString(Newtonsoft.Json.Formatting.None)}) (not undoable)", null);
            Emit(_plugin, "reflect_call", new JObject { ["target"] = desc, ["member"] = req.Str("member"), ["args"] = args, ["result"] = json });
            var callRes = new JObject { ["target"] = desc, ["member"] = req.Str("member"), ["method"] = m.ToString(), ["result"] = json, ["coroutineStarted"] = ran };
            if (compInfo != null) callRes.Merge(compInfo);
            return callRes;
        }

        throw last ?? new HarnessException("bad_args", "No overload accepted the arguments");
    }

    private JToken Undo(CommandRequest req) {
        var a = req.Args;
        var dry = req.Bool("dryRun") ?? false;
        var mark = req.Str("mark");
        var count = req.Int("count");
        var all = req.Bool("all") ?? false;
        var lines = new JArray();
        if (mark == null && count == null && !all) {
            foreach (var u in UndoLog) lines.Add($"#{u.Index} {u.Description}{(u.Undo == null ? " [not undoable]" : "")}");
            return new JObject { ["log"] = lines, ["marks"] = new JObject(Marks.Select(m => new JProperty(m.Key, m.Value))) };
        }

        var min = 0;
        if (mark != null) min = Marks.TryGetValue(mark, out var p) ? p : throw new HarnessException("not_found", $"No mark '{mark}' (undo/mark first)");
        var todo = UndoLog.Where(u => u.Index > min).OrderByDescending(u => u.Index).ToList();
        if (count != null) todo = todo.Take(count.Value).ToList();
        var reverted = 0;
        foreach (var u in todo) {
            if (u.Undo == null) { lines.Add($"#{u.Index} {u.Description}: skipped (not undoable)"); continue; }
            if (dry) { lines.Add($"#{u.Index} would revert: {u.Description}"); continue; }
            RequireMutation(_plugin, req);
            try {
                u.Undo();
                reverted++;
                lines.Add($"#{u.Index} reverted: {u.Description}");
            } catch (Exception e) {
                lines.Add($"#{u.Index} FAILED: {e.GetType().Name}: {e.Message}");
            }

            UndoLog.Remove(u);
        }

        _ = a;
        return new JObject { ["reverted"] = reverted, ["lines"] = lines };
    }

    // go/* --------------------------------------------------------------------------------------------------------------

    private JToken GoFind(CommandRequest req) {
        var found = FindObjects(req.Args);
        var limit = req.Int("limit") ?? 100;
        var arr = new JArray();
        var i = 0;
        foreach (var g in found.Take(limit)) {
            var entry = new JObject {
                ["index"] = i++, ["path"] = EntityCommands.PathOf(g.transform), ["scene"] = g.scene.name, ["activeSelf"] = g.activeSelf,
                ["active"] = g.activeInHierarchy, ["instanceId"] = g.GetInstanceID(),
                ["position"] = GameCommands.Vec(g.transform.position),
                ["components"] = new JArray(g.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name))
            };
            var counts = new JObject();
            foreach (var grp in g.GetComponents<Component>().Where(c => c != null).GroupBy(c => c.GetType().Name).Where(x => x.Count() > 1)) counts[grp.Key] = grp.Count();
            if (counts.Count > 0) entry["componentCounts"] = counts;
            // Trigger colliders (arena / boss triggers): world bounds center + size, for the harness' engage step (walk the hero into them).
            var trig = new JArray();
            foreach (var c in g.GetComponents<Collider2D>()) {
                if (c == null || !c.isTrigger) continue;
                var b = c.bounds;
                trig.Add(new JObject { ["type"] = c.GetType().Name, ["enabled"] = c.enabled, ["center"] = GameCommands.Vec(b.center), ["size"] = GameCommands.Vec(b.size) });
            }

            if (trig.Count > 0) entry["triggers"] = trig;
            arr.Add(entry);
        }

        return new JObject { ["count"] = found.Count, ["matches"] = arr };
    }

    private JToken GoSetActive(CommandRequest req) {
        RequireMutation(_plugin, req);
        var active = req.Bool("active") ?? throw new HarnessException("bad_args", "active (bool) is required");
        var go = ResolveGo(req.Args, out var matches);
        var was = go.activeSelf;
        go.SetActive(active);
        var path = QualifiedPath(go);
        LogUndo($"go/set-active {path} {active} (was {was})", () => { if (go != null) go.SetActive(was); });
        Emit(_plugin, "go_set_active", new JObject { ["path"] = path, ["was"] = was, ["active"] = active });
        return new JObject { ["path"] = path, ["was"] = was, ["activeSelf"] = go.activeSelf, ["activeInHierarchy"] = go.activeInHierarchy, ["matches"] = matches };
    }

    private JToken ComponentEnable(CommandRequest req) {
        RequireMutation(_plugin, req);
        var enabled = req.Bool("enabled") ?? throw new HarnessException("bad_args", "enabled (bool) is required");
        var comp = req.RequireStr("component");
        var go = ResolveGo(req.Args, out _);
        var matching = MatchingComponents(go, comp);
        var ci = ComponentIndexArg(req.Args);
        var c = PickComponent(matching, ci, QualifiedPath(go), comp, go);
        Deny(ReflectGuard.CheckType(c.GetType().FullName));
        var prop = c.GetType().GetProperty("enabled", All) ?? throw new HarnessException("bad_args", $"{c.GetType().Name} has no 'enabled' property");
        var was = (bool) prop.GetValue(c)!;
        prop.SetValue(c, enabled);
        var path = QualifiedPath(go) + "#" + c.GetType().Name;
        LogUndo($"component/enable {path} {enabled} (was {was})", () => { if (c != null) prop.SetValue(c, was); });
        Emit(_plugin, "component_enable", new JObject { ["component"] = path, ["was"] = was, ["enabled"] = enabled });
        var enRes = new JObject { ["component"] = path, ["was"] = was, ["enabled"] = enabled };
        enRes.Merge(CompInfo(matching.Count, ci ?? 0, ci != null));
        return enRes;
    }

    // wait/until --------------------------------------------------------------------------------------------------------

    private JToken? ReadSource(CommandRequest req) {
        var a = req.Args;
        if (a["reflect"] is JObject r) return GetValue(r, out _);
        if (a["fsm"] is JObject f) {
            var states = _fsm.CurrentStates(new CommandRequest(req.Id, "fsm/state", f, req.TimeoutSeconds));
            if (states.Count == 0) return null;
            if ((bool?) f["any"] == true && a["value"] != null) {
                var want = a["value"]!.ToString();
                return states.Contains(want) ? want : states[0];
            }

            return states[0];
        }

        if (a["hero"] != null) {
            var hc = HeroController.UnsafeInstance;
            return hc != null && hc.acceptingInput && !hc.controlReqlinquished && !(hc.cState?.transitioning ?? false);
        }

        if (a["playerdata"] != null) {
            return GetValue(new JObject { ["type"] = "PlayerData", ["member"] = "instance." + (string) a["playerdata"]! }, out _);
        }

        if (a["scene"] != null) return GameCommands.CurrentScene();
        if (a["go"] is JObject g) return FindObjects(g).Count;
        throw new HarnessException("bad_args", "Give one condition source: reflect, fsm, hero, playerdata, scene or go");
    }

    private static bool Compare(JToken? actual, string op, JToken? expected) {
        string Str(JToken? t) => t == null || t.Type == JTokenType.Null ? "" : t.Type == JTokenType.String ? (string) t! : t.ToString(Newtonsoft.Json.Formatting.None);
        bool Num(JToken? t, out double d) {
            d = 0;
            return t != null && t.Type != JTokenType.Null && t.Type != JTokenType.Boolean && double.TryParse(Str(t), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
        }

        switch (op) {
            case "exists": return actual != null && actual.Type != JTokenType.Null;
            case "truthy": return actual != null && actual.Type != JTokenType.Null && Str(actual) is not ("" or "0" or "false" or "False" or "0.0");
            case "falsy": return !Compare(actual, "truthy", null);
            case "contains": return Str(actual).IndexOf(Str(expected), StringComparison.OrdinalIgnoreCase) >= 0;
            case "matches": return Regex.IsMatch(Str(actual), Str(expected), RegexOptions.IgnoreCase);
        }

        var eq = Num(actual, out var x) && Num(expected, out var y) ? x == y : string.Equals(Str(actual), Str(expected), StringComparison.OrdinalIgnoreCase);
        switch (op) {
            case "eq": return eq;
            case "ne": return !eq;
        }

        if (Num(actual, out var l) && Num(expected, out var r)) {
            return op switch { "gt" => l > r, "ge" => l >= r, "lt" => l < r, "le" => l <= r, _ => throw new HarnessException("bad_args", $"Unknown op '{op}'") };
        }

        return false;
    }

    private IEnumerator WaitUntil(CommandRequest req) {
        var op = (req.Str("op") ?? (req.Args["value"] == null ? "truthy" : "eq")).ToLowerInvariant();
        var timeoutMs = Math.Min(req.Int("timeoutMs") ?? 10000, (int) Math.Max(1000, (req.TimeoutSeconds - 2) * 1000));
        var intervalMs = Math.Max(0, req.Int("intervalMs") ?? 0);
        var start = Time.realtimeSinceStartup;
        JToken? value = null;
        while (true) {
            string? error = null;
            try {
                value = ReadSource(req);
                if (Compare(value, op, req.Args["value"])) {
                    req.Result = new JObject { ["met"] = true, ["value"] = value, ["waitedMs"] = (int) ((Time.realtimeSinceStartup - start) * 1000) };
                    yield break;
                }
            } catch (HarnessException e) when (e.Code is "not_found" or "null_reference") {
                error = e.Message; // the object may not exist yet: keep polling
                value = null;
            }

            if ((Time.realtimeSinceStartup - start) * 1000 > timeoutMs) {
                throw new HarnessException("wait_timeout", $"Condition not met after {timeoutMs} ms (last value: {value?.ToString(Newtonsoft.Json.Formatting.None) ?? "null"}{(error != null ? "; " + error : "")})",
                    new JObject { ["value"] = value, ["op"] = op, ["expected"] = req.Args["value"] });
            }

            if (intervalMs > 0) yield return new WaitForSecondsRealtime(intervalMs / 1000f); else yield return null;
        }
    }
}
