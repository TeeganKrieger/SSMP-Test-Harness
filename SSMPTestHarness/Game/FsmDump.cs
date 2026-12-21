using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HutongGames.PlayMaker;
using Newtonsoft.Json.Linq;

namespace SSMPTestHarness.Game;

/// <summary>
/// Dumps the structure of PlayMaker FSMs (states, transitions, actions with their public field values and the
/// variables) for fsm/dump. Output is bounded: at most <see cref="MaxActions"/> actions, long strings and large
/// arrays are truncated.
/// </summary>
internal static class FsmDump {
    internal const int MaxActions = 2000;
    private const int MaxString = 120;
    private const int MaxArray = 12;
    private const int MaxDepth = 3;

    private static readonly BindingFlags Fields = BindingFlags.Public | BindingFlags.Instance;

    /// <summary>Describes one FSM. <paramref name="budget"/> counts the remaining actions that may be dumped.</summary>
    public static JObject Dump(PlayMakerFSM f, ISet<string>? stateFilter, ref int budget) {
        var o = new JObject {
            ["path"] = EntityCommands.PathOf(f.transform),
            ["fsmName"] = f.FsmName,
            ["enabled"] = f.enabled,
            ["active"] = f.gameObject.activeInHierarchy,
            ["activeState"] = f.ActiveStateName
        };

        var states = new JArray();
        var truncated = false;
        try {
            foreach (var s in f.FsmStates ?? Array.Empty<FsmState>()) {
                if (stateFilter is { Count: > 0 } && !stateFilter.Contains(s.Name)) continue;

                var st = new JObject {
                    ["name"] = s.Name,
                    ["transitions"] = new JArray((s.Transitions ?? Array.Empty<FsmTransition>()).Select(t => $"{t.EventName} -> {t.ToState}"))
                };

                var actions = new JArray();
                var all = s.Actions ?? Array.Empty<FsmStateAction>();
                for (var i = 0; i < all.Length; i++) {
                    if (budget <= 0) {
                        truncated = true;
                        break;
                    }

                    budget--;
                    actions.Add(DumpAction(all[i], i));
                }

                st["actions"] = actions;
                states.Add(st);
                if (truncated) break;
            }
        } catch (Exception e) {
            o["error"] = e.GetType().Name + ": " + e.Message;
        }

        o["states"] = states;
        if (truncated) o["truncated"] = true;

        try {
            var global = f.FsmGlobalTransitions;
            if (global is { Length: > 0 }) o["globalTransitions"] = new JArray(global.Select(t => $"{t.EventName} -> {t.ToState}"));
            o["variables"] = DumpVariables(f.FsmVariables);
        } catch (Exception e) {
            o["variablesError"] = e.GetType().Name + ": " + e.Message;
        }

        return o;
    }

    private static JObject DumpAction(FsmStateAction a, int index) {
        var type = a.GetType();
        var o = new JObject {
            ["index"] = index,
            ["type"] = type.FullName,
            ["enabled"] = a.Enabled
        };

        var fields = new JObject();
        foreach (var field in type.GetFields(Fields)) {
            // The base class' own fields (name, enabled, isOpen, ...) are bookkeeping, not configuration
            if (field.DeclaringType == typeof(FsmStateAction) || field.IsStatic) continue;
            try {
                fields[field.Name] = Render(field.GetValue(a), 0);
            } catch (Exception e) {
                fields[field.Name] = "<" + e.GetType().Name + ">";
            }
        }

        o["fields"] = fields;
        return o;
    }

    private static JToken Render(object? v, int depth) {
        switch (v) {
            case null: return JValue.CreateNull();
            case string s: return Trunc(s);
            case bool or int or float or double or long or short or byte: return JToken.FromObject(v);
            case Enum e: return e.ToString();
            case FsmVar fv: return RenderFsmVar(fv);
            case NamedVariable nv: return RenderNamed(nv, depth);
            case FsmOwnerDefault od: {
                var o = new JObject { ["owner"] = od.OwnerOption.ToString() };
                if (od.OwnerOption == OwnerDefaultOption.SpecifyGameObject) o["gameObject"] = RenderNamed(od.GameObject, depth);
                return o;
            }
            case FsmEvent ev: return "event:" + ev.Name;
            case UnityEngine.Object uo: return uo == null ? "<destroyed>" : $"{uo.GetType().Name}:{uo.name}";
            case UnityEngine.Vector2 v2: return $"({v2.x:0.###}, {v2.y:0.###})";
            case UnityEngine.Vector3 v3: return $"({v3.x:0.###}, {v3.y:0.###}, {v3.z:0.###})";
            case UnityEngine.Color c: return $"rgba({c.r:0.##}, {c.g:0.##}, {c.b:0.##}, {c.a:0.##})";
            case IEnumerable en when depth < MaxDepth: {
                var arr = new JArray();
                var n = 0;
                foreach (var item in en) {
                    if (n++ >= MaxArray) {
                        arr.Add("... (more)");
                        break;
                    }

                    arr.Add(Render(item, depth + 1));
                }

                return arr;
            }
        }

        var t = v.GetType();
        if (depth >= MaxDepth) return t.Name;

        // Small serializable data classes (FsmEventTarget, Probability entries, ...): their public fields
        if (t.IsClass && t.Namespace != null && !t.Namespace.StartsWith("System")) {
            var o = new JObject();
            foreach (var field in t.GetFields(Fields)) {
                if (field.IsStatic) continue;
                try {
                    o[field.Name] = Render(field.GetValue(v), depth + 1);
                } catch (Exception) {
                    o[field.Name] = "<error>";
                }
            }

            return o;
        }

        return Trunc(v.ToString() ?? t.Name);
    }

    private static JToken RenderFsmVar(FsmVar fv) {
        var o = new JObject();
        try {
            o["type"] = fv.Type.ToString();
            if (!string.IsNullOrEmpty(fv.variableName)) o["var"] = fv.variableName;
            if (fv.useVariable) {
                o["useVariable"] = true;
                if (fv.NamedVar is { } nv) o["value"] = Render(nv.RawValue, 1);
            } else {
                o["value"] = Render(fv.GetValue(), 1);
            }
        } catch (Exception e) {
            o["error"] = e.GetType().Name;
        }

        return o;
    }

    private static JToken RenderNamed(NamedVariable? nv, int depth) {
        if (nv == null) return JValue.CreateNull();
        var o = new JObject();
        if (!string.IsNullOrEmpty(nv.Name)) o["var"] = nv.Name;
        if (nv.IsNone) {
            o["none"] = true;
            return o;
        }

        try {
            o["value"] = Render(nv.RawValue, depth + 1);
        } catch (Exception e) {
            o["error"] = e.GetType().Name;
        }

        // A literal (unnamed) value reads better as the plain value
        return string.IsNullOrEmpty(nv.Name) && o["value"] != null ? o["value"]! : o;
    }

    private static JObject DumpVariables(FsmVariables vars) {
        var o = new JObject();
        foreach (var nv in vars.GetAllNamedVariables()) {
            if (nv == null || string.IsNullOrEmpty(nv.Name)) continue;
            try {
                o[nv.Name] = new JObject { ["type"] = nv.VariableType.ToString(), ["value"] = Render(nv.RawValue, 1) };
            } catch (Exception e) {
                o[nv.Name] = "<" + e.GetType().Name + ">";
            }
        }

        return o;
    }

    private static string Trunc(string s) => s.Length <= MaxString ? s : s.Substring(0, MaxString) + "...";
}
