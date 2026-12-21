using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HutongGames.PlayMaker;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// PlayMaker FSM inspection and control (boss fights, battle scenes, gates are mostly PlayMaker FSMs).
/// API (PlayMaker.dll from the game libs): PlayMakerFSM.FsmName, ActiveStateName, FsmStates (FsmState.Name,
/// Transitions: FsmTransition.EventName/ToState), FsmGlobalTransitions, FsmVariables (Bool/Int/Float/String
/// Variables, NamedVariable.Name/Value), SendEvent(string) (fires only if the active state or a global transition
/// listens for it) and SetState(string) (forces a state).
/// </summary>
internal sealed class FsmCommands {
    private const int MaxFsms = 200;
    private readonly HarnessPlugin _plugin;

    public FsmCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        const string target = "Target: ssmpId | path (exact hierarchy path) | name (substring of a GameObject name, active first) " +
                              "| instanceId: the FSMs on that object and its children; or match (regex on the object path) over all " +
                              "FSMs in loaded scenes, e.g. \"Battle Scene|Boss Scene\".";
        d.RegisterSync("fsm/list",
            "List PlayMakerFSMs: path, active, enabled, fsmName, activeState, the active state's transitions (event -> state), " +
            "global transition events. " + target + " Args: fsm? (name filter), states=false (all state names), includeInactive=true, " +
            "snapshot=NAME (remember the active states), compareTo=NAME (changed: FSMs whose active state differs from that snapshot).",
            List);
        d.Register("fsm/send",
            "Send an event to FSMs (PlayMakerFSM.SendEvent: only acts if the active state or a global transition handles it), " +
            "or force a state with state=NAME (SetState). " + target + " Args: fsm (name, required unless only one), event | state. " +
            "Returns the active state before and one frame after.",
            Send);
        d.RegisterSync("fsm/full-snapshot",
            "Remember the active state and all variables (bool/int/float/string) of EVERY PlayMakerFSM of a scene (default: the current scene). " +
            "Args: name (required), scene?. Used by boss-start to record the pristine fight setup.",
            FullSnapshot);
        d.RegisterSync("fsm/restore",
            "Compare the scene's FSMs with fsm/full-snapshot NAME, list every difference (state and variables) and put the FSMs whose path " +
            "matches `match` (regex, default all) back: variables first, then SetState to the snapshot state; the old values go into an " +
            "undo list (fsm/undo). Args: snapshot (required), scene?, match?, dryRun=false. Result: lines (what differs, \"reset\" or \"not reset\"), " +
            "restored, notRestored. not_found if the snapshot does not exist.",
            Restore);
        d.RegisterSync("fsm/undo", "Revert the FSM states/variables changed by fsm/restore since the last fsm/undo (newest first).", UndoRestore);
        d.Register("fsm/set-state",
            "Force an FSM into a state (PlayMakerFSM.SetState; unlike fsm/send event this ignores transitions). " + target + " Args: fsm (name; required when several), state (required). " +
            "Refused in the default save folder; undoable with reflect/undo; emits fsm_set_state.",
            req => {
                if (req.Str("state") == null) throw new HarnessException("bad_args", "state is required");
                return Send(req);
            });
        d.RegisterSync("fsm/set-var",
            "Set any FSM variable (bool/int/float/string/vector2/vector3/color/gameobject/object/enum): the type is taken from the variable. " + target +
            " Args: fsm?, name (variable), value (JSON; vectors {x,y,z}, GameObject as a hierarchy path string). Refused in the default save folder; undoable (reflect/undo); emits fsm_set_var.",
            SetVar);
        d.RegisterSync("fsm/state",
            "Current state of the targeted FSMs, one line each. " + target + " Args: fsm?. Cheaper than fsm/list.",
            req => {
                var fsms = Select(req, out var selection);
                return new JObject {
                    ["selection"] = selection, ["count"] = fsms.Count,
                    ["states"] = new JArray(fsms.Select(f => new JObject { ["path"] = EntityCommands.PathOf(f.transform), ["fsm"] = f.FsmName, ["state"] = f.ActiveStateName, ["active"] = f.gameObject.activeInHierarchy }))
                };
            });
        d.RegisterSync("fsm/dump",
            "Dump the structure of FSMs: per state its transitions and actions (type full name, enabled, public field values: FsmVar/variable names and values, " +
            "GameObjects, floats, enums) plus the FSM's variables. " + target + " Args: fsm? (name filter), states? ([state names] or one name), " +
            "includeInactive=true. Bounded: at most 2000 actions over all FSMs (truncated=true), long strings cut at 120 chars.",
            Dump);
        d.RegisterSync("fsm/vars",
            "FSM variables (bool/int/float/string) of the targeted FSMs. " + target + " Args: fsm?.",
            Vars);
    }

    // Selection -------------------------------------------------------------------------------------------------------

    private static IEnumerable<PlayMakerFSM> AllFsms(bool includeInactive) =>
        UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(
                includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None)
            .Where(f => f != null && f.gameObject.scene.IsValid());

    private GameObject ResolveObject(CommandRequest req) {
        var instanceId = req.Int("instanceId");
        var all = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .Where(t => t != null && t.gameObject.scene.IsValid());
        if (instanceId.HasValue) {
            return all.FirstOrDefault(t => t.gameObject.GetInstanceID() == instanceId.Value)?.gameObject ??
                   throw new HarnessException("not_found", $"No object with instanceId {instanceId}");
        }

        var ssmpId = req.Int("ssmpId");
        if (ssmpId.HasValue) {
            var map = _plugin.Ssmp.EntityMap();
            // role=host|client picks the original / SSMP's copy explicitly (the original of a non-scene-host is inactive but its FSM stays enabled).
            var wantRole = req.Str("role");
            return map.Where(kv => kv.Value.id == ssmpId.Value && kv.Key != null && (wantRole == null || kv.Value.role == wantRole))
                       .Select(kv => kv.Key).OrderByDescending(g => g.activeInHierarchy).FirstOrDefault() ??
                   throw new HarnessException("not_found", $"No SSMP entity with ssmpId {ssmpId}");
        }

        var path = req.Str("path");
        if (path != null) {
            return all.Where(t => EntityCommands.PathOf(t) == path).OrderByDescending(t => t.gameObject.activeInHierarchy)
                       .FirstOrDefault()?.gameObject ??
                   throw new HarnessException("not_found", $"No object with path '{path}'");
        }

        var name = req.Str("name");
        if (name != null) {
            // Prefer objects that carry FSMs, then active ones.
            return all.Where(t => t.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                       .OrderByDescending(t => t.GetComponentInChildren<PlayMakerFSM>(true) != null)
                       .ThenByDescending(t => t.gameObject.activeInHierarchy)
                       .FirstOrDefault()?.gameObject ??
                   throw new HarnessException("not_found", $"No object matching name '{name}'");
        }

        throw new HarnessException("bad_args", "Specify ssmpId, path, name, instanceId or match");
    }

    private List<PlayMakerFSM> Select(CommandRequest req, out string selection) {
        var fsmName = req.Str("fsm");
        var includeInactive = req.Bool("includeInactive") ?? true;
        IEnumerable<PlayMakerFSM> fsms;
        var match = req.Str("match");
        if (match != null) {
            var regex = SSMPTestHarness.Shared.MatchPattern.Make(match);
            fsms = AllFsms(includeInactive).Where(f => regex.IsMatch(EntityCommands.PathOf(f.transform)));
            selection = $"match /{match}/";
        } else {
            var go = ResolveObject(req);
            fsms = go.GetComponentsInChildren<PlayMakerFSM>(true).Where(f => includeInactive || f.gameObject.activeInHierarchy);
            selection = EntityCommands.PathOf(go.transform);
        }

        if (fsmName != null) fsms = fsms.Where(f => string.Equals(f.FsmName, fsmName, StringComparison.OrdinalIgnoreCase));
        return fsms.Take(MaxFsms).ToList();
    }

    // Description -----------------------------------------------------------------------------------------------------

    private static JObject Describe(PlayMakerFSM f, bool states) {
        var active = f.ActiveStateName;
        var o = new JObject {
            ["path"] = EntityCommands.PathOf(f.transform),
            ["scene"] = f.gameObject.scene.name,
            ["active"] = f.gameObject.activeInHierarchy,
            ["enabled"] = f.enabled,
            ["fsmName"] = f.FsmName,
            ["activeState"] = active
        };
        try {
            var state = f.FsmStates?.FirstOrDefault(s => s.Name == active);
            if (state != null) {
                o["transitions"] = new JArray(state.Transitions.Select(t => $"{t.EventName} -> {t.ToState}"));
            }

            var global = f.FsmGlobalTransitions;
            if (global is { Length: > 0 }) o["globalEvents"] = new JArray(global.Select(t => $"{t.EventName} -> {t.ToState}"));
            if (states && f.FsmStates != null) o["states"] = new JArray(f.FsmStates.Select(s => s.Name));
        } catch (Exception e) {
            o["error"] = e.GetType().Name + ": " + e.Message;
        }

        return o;
    }

    private JToken List(CommandRequest req) {
        var fsms = Select(req, out var selection);
        var states = req.Bool("states") ?? false;
        var described = fsms.Select(f => Describe(f, states)).ToList();
        // One line per FSM for cheap reading: "path [fsm] (inactive) state: EVENT -> State, ... | global: ...".
        var lines = described.Select(d =>
            $"{d["path"]} [{d["fsmName"]}]{((bool?) d["active"] == false ? " (inactive)" : "")}{((bool?) d["enabled"] == false ? " (disabled)" : "")} " +
            $"{d["activeState"]}: {string.Join(", ", (d["transitions"] as JArray)?.Select(t => (string?) t) ?? Array.Empty<string?>())}" +
            ((d["globalEvents"] as JArray) is { Count: > 0 } g ? " | global: " + string.Join(", ", g.Select(t => (string?) t)) : ""));
        var result = new JObject {
            ["selection"] = selection,
            ["count"] = fsms.Count,
            ["fsms"] = new JArray(described),
            ["lines"] = new JArray(lines)
        };

        // compareTo=NAME: which FSMs changed state since snapshot=NAME was taken (fight started? door opened?).
        string Key(JObject d) => $"{d["path"]} [{d["fsmName"]}]";
        if (req.Str("compareTo") is { } cmp) {
            if (!_snapshots.TryGetValue(cmp, out var snap)) throw new HarnessException("not_found", $"No fsm snapshot '{cmp}' (fsm/list snapshot={cmp} first)");
            var changed = new JArray();
            foreach (var d in described) {
                var key = Key(d);
                var now = (string?) d["activeState"];
                if (!snap.TryGetValue(key, out var was)) changed.Add($"{key}: (new) -> {now}");
                else if (was != now) changed.Add($"{key}: {was} -> {now}");
            }

            result["compareTo"] = cmp;
            result["changed"] = changed;
            result["changedCount"] = changed.Count;
        }

        if (req.Str("snapshot") is { } name) {
            _snapshots[name] = described.GroupBy(Key).ToDictionary(g => g.Key, g => (string?) g.First()["activeState"]);
            result["snapshot"] = name;
        }

        return result;
    }

    private readonly Dictionary<string, Dictionary<string, string?>> _snapshots = new();

    private JToken Dump(CommandRequest req) {
        var fsms = Select(req, out var selection);
        HashSet<string>? stateFilter = null;
        var statesArg = req.Args["states"];
        if (statesArg is JArray arr) stateFilter = new HashSet<string>(arr.Select(t => (string?) t ?? ""));
        else if (statesArg is { Type: JTokenType.String }) stateFilter = new HashSet<string> { (string) statesArg! };

        var budget = FsmDump.MaxActions;
        var dumped = new JArray();
        var skipped = 0;
        foreach (var f in fsms) {
            if (budget <= 0) {
                skipped++;
                continue;
            }

            dumped.Add(FsmDump.Dump(f, stateFilter, ref budget));
        }

        var result = new JObject { ["selection"] = selection, ["count"] = fsms.Count, ["fsms"] = dumped };
        if (skipped > 0) result["skippedFsms"] = skipped;
        if (budget <= 0) result["truncated"] = true;
        return result;
    }

    /// <summary>Active state names of the FSMs a target selects (used by wait/until).</summary>
    internal List<string> CurrentStates(CommandRequest req) => Select(req, out _).Select(f => f.ActiveStateName ?? "").ToList();

    private JToken SetVar(CommandRequest req) {
        ReflectCommands.RequireMutation(_plugin, req);
        var name = req.RequireStr("name");
        if (req.Args["value"] == null) throw new HarnessException("bad_args", "value is required");
        var fsms = Select(req, out var selection);
        if (fsms.Count == 0) throw new HarnessException("not_found", $"No FSM for {selection}");
        if (fsms.Count > 1 && req.Str("fsm") == null) {
            throw new HarnessException("ambiguous", $"{fsms.Count} FSMs for {selection}; pass fsm=NAME", new JObject { ["fsms"] = new JArray(fsms.Select(f => Describe(f, false))) });
        }

        var results = new JArray();
        foreach (var f in fsms) {
            var nv = f.FsmVariables?.GetVariable(name) ?? throw new HarnessException("not_found", $"{f.FsmName} has no variable '{name}'");
            var old = nv.RawValue;
            var type = old?.GetType();
            object? value;
            switch (nv) {
                case FsmBool: value = req.Args["value"]!.Value<bool>(); break;
                case FsmInt: value = req.Args["value"]!.Value<int>(); break;
                case FsmFloat: value = req.Args["value"]!.Value<float>(); break;
                case FsmString: value = req.Args["value"]!.Type == JTokenType.Null ? null : req.Args["value"]!.ToString(); break;
                case FsmVector2: value = ReflectCommands.FromJson(req.Args["value"], typeof(Vector2)); break;
                case FsmVector3: value = ReflectCommands.FromJson(req.Args["value"], typeof(Vector3)); break;
                case FsmColor: value = ReflectCommands.FromJson(req.Args["value"], typeof(Color)); break;
                case FsmGameObject: value = ReflectCommands.FromJson(req.Args["value"], typeof(GameObject)); break;
                default: value = ReflectCommands.FromJson(req.Args["value"], type ?? typeof(object)); break;
            }

            nv.RawValue = value;
            var path = $"{EntityCommands.PathOf(f.transform)} [{f.FsmName}]";
            var oldJson = ReflectCommands.ToJson(old, 0);
            var nowJson = ReflectCommands.ToJson(nv.RawValue, 0);
            ReflectCommands.LogUndo($"fsm/set-var {path} {name} = {nowJson.ToString(Newtonsoft.Json.Formatting.None)} (was {oldJson.ToString(Newtonsoft.Json.Formatting.None)})", () => { if (f != null) nv.RawValue = old; });
            ReflectCommands.Emit(_plugin, "fsm_set_var", new JObject { ["fsm"] = path, ["name"] = name, ["old"] = oldJson, ["new"] = nowJson });
            results.Add(new JObject { ["fsm"] = path, ["name"] = name, ["old"] = oldJson, ["new"] = nowJson, ["type"] = nv.GetType().Name });
        }

        return new JObject { ["selection"] = selection, ["set"] = results };
    }

    private IEnumerator Send(CommandRequest req) {
        ReflectCommands.RequireMutation(_plugin, req); // events and SetState both mutate the world: not in the default save folder
        var evt = req.Str("event");
        var state = req.Str("state");
        if ((evt == null) == (state == null)) throw new HarnessException("bad_args", "Give either event or state");
        var fsms = Select(req, out var selection);
        if (fsms.Count == 0) throw new HarnessException("not_found", $"No FSM for {selection}{(req.Str("fsm") is { } n ? $" named '{n}'" : "")}");
        if (fsms.Count > 1 && req.Str("fsm") == null) {
            throw new HarnessException("ambiguous", $"{fsms.Count} FSMs for {selection}; pass fsm=NAME",
                new JObject { ["fsms"] = new JArray(fsms.Select(f => Describe(f, false))) });
        }

        var before = fsms.Select(f => f.ActiveStateName).ToList();
        foreach (var f in fsms) {
            if (evt != null) f.SendEvent(evt);
            else {
                var oldState = f.ActiveStateName;
                f.SetState(state);
                var fsmRef = f;
                ReflectCommands.LogUndo($"fsm/set-state {EntityCommands.PathOf(f.transform)} [{f.FsmName}] {oldState} -> {state}", () => { if (fsmRef != null && oldState != null) fsmRef.SetState(oldState); });
                ReflectCommands.Emit(_plugin, "fsm_set_state", new JObject { ["fsm"] = $"{EntityCommands.PathOf(f.transform)} [{f.FsmName}]", ["from"] = oldState, ["to"] = state });
            }
        }

        yield return null;
        var results = new JArray();
        for (var i = 0; i < fsms.Count; i++) {
            var d = Describe(fsms[i], false);
            d["before"] = before[i];
            d["changed"] = before[i] != fsms[i].ActiveStateName;
            results.Add(d);
        }

        _plugin.Log.LogInfo($"[fsm/send] {selection} {(evt != null ? "event " + evt : "state " + state)}: " +
                            string.Join(", ", fsms.Select((f, i) => $"{f.FsmName} {before[i]} -> {f.ActiveStateName}")));
        req.Result = new JObject { ["selection"] = selection, ["sent"] = evt, ["state"] = state, ["fsms"] = results };
    }

    private JToken Vars(CommandRequest req) {
        var fsms = Select(req, out var selection);
        var list = new JArray();
        foreach (var f in fsms) {
            var v = f.FsmVariables;
            var o = new JObject { ["path"] = EntityCommands.PathOf(f.transform), ["fsmName"] = f.FsmName, ["activeState"] = f.ActiveStateName };
            if (v != null) {
                o["bools"] = new JObject(v.BoolVariables.Where(x => x != null).GroupBy(x => x.Name).Select(g => new JProperty(g.Key, g.First().Value)));
                o["ints"] = new JObject(v.IntVariables.Where(x => x != null).GroupBy(x => x.Name).Select(g => new JProperty(g.Key, g.First().Value)));
                o["floats"] = new JObject(v.FloatVariables.Where(x => x != null).GroupBy(x => x.Name).Select(g => new JProperty(g.Key, Math.Round(g.First().Value, 3))));
                o["strings"] = new JObject(v.StringVariables.Where(x => x != null).GroupBy(x => x.Name).Select(g => new JProperty(g.Key, g.First().Value)));
            }

            list.Add(o);
        }

        return new JObject { ["selection"] = selection, ["count"] = list.Count, ["fsms"] = list };
    }

    // Full snapshots ---------------------------------------------------------------------------------------------------

    private sealed class FsmFull {
        public string? State;
        public Dictionary<string, JToken?> Vars = new();
    }

    private readonly Dictionary<string, Dictionary<string, FsmFull>> _fullSnapshots = new();
    private readonly List<(PlayMakerFSM Fsm, string? State, Dictionary<string, JToken?> Vars)> _restoreUndo = new();

    private static IEnumerable<(string Key, PlayMakerFSM Fsm)> SceneFsms(string scene) {
        var seen = new HashSet<string>();
        foreach (var f in AllFsms(true).Where(f => f.gameObject.scene.name == scene)) {
            var key = $"{EntityCommands.PathOf(f.transform)} [{f.FsmName}]";
            if (seen.Add(key)) yield return (key, f);
        }
    }

    private static Dictionary<string, JToken?> ReadVars(PlayMakerFSM f) {
        var d = new Dictionary<string, JToken?>();
        var v = f.FsmVariables;
        if (v == null) return d;
        foreach (var x in v.BoolVariables) if (x != null) d["bool:" + x.Name] = x.Value;
        foreach (var x in v.IntVariables) if (x != null) d["int:" + x.Name] = x.Value;
        foreach (var x in v.FloatVariables) if (x != null) d["float:" + x.Name] = Math.Round(x.Value, 3);
        foreach (var x in v.StringVariables) if (x != null) d["string:" + x.Name] = x.Value;
        return d;
    }

    private static void WriteVar(PlayMakerFSM f, string key, JToken? value) {
        var v = f.FsmVariables;
        var i = key.IndexOf(':');
        var type = key.Substring(0, i);
        var name = key.Substring(i + 1);
        switch (type) {
            case "bool": v.FindFsmBool(name).Value = value!.Value<bool>(); break;
            case "int": v.FindFsmInt(name).Value = value!.Value<int>(); break;
            case "float": v.FindFsmFloat(name).Value = value!.Value<float>(); break;
            case "string": v.FindFsmString(name).Value = value?.Type == JTokenType.Null ? null : value?.Value<string>(); break;
        }
    }

    private static string SceneOf(CommandRequest req) =>
        req.Str("scene") ?? GameCommands.CurrentScene() ?? throw new HarnessException("bad_args", "No current scene; pass scene");

    private JToken FullSnapshot(CommandRequest req) {
        var name = req.RequireStr("name");
        var scene = SceneOf(req);
        var snap = new Dictionary<string, FsmFull>();
        foreach (var (key, f) in SceneFsms(scene)) snap[key] = new FsmFull { State = f.ActiveStateName, Vars = ReadVars(f) };
        _fullSnapshots[name] = snap;
        _plugin.Log.LogInfo($"[fsm/full-snapshot] {name}: {snap.Count} FSMs in {scene}");
        return new JObject { ["snapshot"] = name, ["scene"] = scene, ["fsms"] = snap.Count, ["vars"] = snap.Values.Sum(x => x.Vars.Count) };
    }

    private JToken Restore(CommandRequest req) {
        var name = req.RequireStr("snapshot");
        if (!(req.Bool("dryRun") ?? false)) ReflectCommands.RequireMutation(_plugin, req);
        if (!_fullSnapshots.TryGetValue(name, out var snap)) throw new HarnessException("not_found", $"No fsm full snapshot '{name}' (fsm/full-snapshot first)");
        var scene = SceneOf(req);
        var rx = req.Str("match") is { } m ? SSMPTestHarness.Shared.MatchPattern.Make(m) : null;
        var dry = req.Bool("dryRun") ?? false;
        var lines = new JArray();
        int restored = 0, notRestored = 0;
        var now = SceneFsms(scene).ToList();
        foreach (var (key, f) in now) {
            if (!snap.TryGetValue(key, out var was)) continue; // new since the snapshot: nothing to compare with
            var vars = ReadVars(f);
            var diffs = new List<string>();
            var varDiffs = new List<(string K, JToken? Old)>();
            foreach (var kv in was.Vars) {
                vars.TryGetValue(kv.Key, out var cur);
                if (!JToken.DeepEquals(cur, kv.Value)) {
                    diffs.Add($"{kv.Key.Substring(kv.Key.IndexOf(':') + 1)} {cur?.ToString(Newtonsoft.Json.Formatting.None) ?? "null"} -> {kv.Value?.ToString(Newtonsoft.Json.Formatting.None) ?? "null"}");
                    varDiffs.Add((kv.Key, cur));
                }
            }

            var stateDiff = was.State != null && was.State != f.ActiveStateName;
            if (stateDiff) diffs.Insert(0, $"state {f.ActiveStateName} -> {was.State}");
            if (diffs.Count == 0) continue;
            var doIt = rx == null || rx.IsMatch(key);
            if (doIt && !dry) {
                try {
                    _restoreUndo.Add((f, f.ActiveStateName, varDiffs.ToDictionary(x => x.K, x => x.Old)));
                    foreach (var (k, _) in varDiffs) WriteVar(f, k, was.Vars[k]);
                    if (stateDiff) f.SetState(was.State);
                    restored++;
                } catch (Exception e) {
                    doIt = false;
                    diffs.Add("FAILED: " + e.GetType().Name + ": " + e.Message);
                }
            }

            if (!doIt) notRestored++;
            else if (dry) restored++;
            lines.Add($"{key}: {string.Join("; ", diffs)} ({(doIt ? (dry ? "would reset" : "reset") : "not reset")})");
        }

        _plugin.Log.LogInfo($"[fsm/restore] {name}: {restored} FSM(s) reset, {notRestored} not reset{(dry ? " (dry run)" : "")}");
        return new JObject { ["snapshot"] = name, ["scene"] = scene, ["restored"] = restored, ["notRestored"] = notRestored, ["count"] = lines.Count, ["lines"] = lines };
    }

    private JToken UndoRestore(CommandRequest req) {
        var lines = new JArray();
        for (var i = _restoreUndo.Count - 1; i >= 0; i--) {
            var (f, state, vars) = _restoreUndo[i];
            if (f == null) continue;
            try {
                foreach (var kv in vars) WriteVar(f, kv.Key, kv.Value);
                if (state != null && state != f.ActiveStateName) f.SetState(state);
                lines.Add($"{EntityCommands.PathOf(f.transform)} [{f.FsmName}]: back to {state}");
            } catch (Exception e) {
                lines.Add($"{f.FsmName}: undo failed: {e.Message}");
            }
        }

        _restoreUndo.Clear();
        return new JObject { ["reverted"] = lines.Count, ["lines"] = lines };
    }
}
