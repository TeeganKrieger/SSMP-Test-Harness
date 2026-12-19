using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace SSMPTestHarness.Game;

/// <summary>`scenes/list`: every scene name the running game knows (build settings and the map's GameMapScene objects).</summary>
internal sealed class SceneListCommands {
    private readonly HarnessPlugin _plugin;

    public SceneListCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    /// <summary>Scenes that are not ordinary rooms (menus, cutscenes, memories, boss rush / arena only).</summary>
    private static readonly Regex Excluded = new(
        @"^(Menu_|Pre_Menu|Quit_To_Menu|Cinematic|Cutscene|Intro|Opening|End_|Credits|Memory_|GG_|BossRush|Boss_Rush|Challenge_|Demo|Title)|_Memory$",
        RegexOptions.IgnoreCase);

    private static HashSet<string>? _loadable;
    private static string? _loadableError;

    /// <summary>
    /// Real loadable scenes: Addressables keys "Scenes/NAME" that resolve to a SceneInstance location (the same address
    /// GameManager/SceneLoad use). Null when the catalog cannot be enumerated (then scene/load does not validate).
    /// </summary>
    public static HashSet<string>? LoadableScenes() {
        if (_loadable != null && _loadable.Count > 0) return _loadable;
        try {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var loc in Addressables.ResourceLocators) {
                foreach (var key in loc.Keys) {
                    if (key is not string k || !k.StartsWith("Scenes/", StringComparison.Ordinal)) continue;
                    if (!loc.Locate(k, typeof(SceneInstance), out var locs) || locs == null) continue;
                    foreach (var l in locs) {
                        if (l != null && l.ResourceType == typeof(SceneInstance)) { set.Add(k.Substring(7)); break; }
                    }
                }
            }
            _loadableError = set.Count == 0 ? "no Scenes/* SceneInstance keys found" : null;
            return _loadable = set.Count > 0 ? set : null;
        } catch (Exception e) {
            _loadableError = e.Message;
            return null;
        }
    }

    /// <summary>Throws scene_not_found when the Addressables catalog is readable and does not contain the scene.</summary>
    public static void RequireLoadable(string scene) {
        var set = LoadableScenes();
        if (set != null && !set.Contains(scene)) {
            throw new HarnessException("scene_not_found", $"'{scene}' is not a loadable scene (no Addressables key Scenes/{scene}; {set.Count} loadable scenes known; see scenes/list source=addressables)");
        }
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("scenes/list",
            "Scene names known to the game. source=all (default): build settings + the map's GameMapScene objects, each with 'loadable' (in the Addressables scene set, null if unknown); " +
            "source=addressables: only the real loadable scenes (Addressables keys Scenes/NAME resolving to a SceneInstance). Result: scenes [{name, sources, excluded, reason, loadable}]. " +
            "Args: includeExcluded=true, source=all|addressables|map.",
            List);
    }

    private JToken List(CommandRequest req) {
        var includeExcluded = req.Bool("includeExcluded") ?? true;
        var source = (req.Str("source") ?? "all").ToLowerInvariant();
        var found = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var loadable = LoadableScenes();
        if (source == "addressables" && loadable == null) throw new HarnessException("unavailable", "Addressables scene set unavailable: " + _loadableError);

        void Add(string? name, string source) {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (!found.TryGetValue(name!, out var s)) found[name!] = s = new HashSet<string>();
            s.Add(source);
        }

        if (loadable != null) foreach (var n0 in loadable) Add(n0, "addressables");
        if (source != "addressables") try {
            var n = SceneManager.sceneCountInBuildSettings;
            for (var i = 0; i < n; i++) {
                var path = SceneUtility.GetScenePathByBuildIndex(i);
                Add(System.IO.Path.GetFileNameWithoutExtension(path), "build");
            }
        } catch (Exception e) {
            _plugin.Log.LogWarning("scenes/list build settings: " + e.Message);
        }

        if (source != "addressables") try {
            foreach (var s in UnityEngine.Object.FindObjectsByType<GameMapScene>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                if (s != null) Add(s.Name, "map");
            }
        } catch (Exception e) {
            _plugin.Log.LogWarning("scenes/list map scenes: " + e.Message);
        }

        var list = new JArray();
        foreach (var name in found.Keys.OrderBy(k => k, StringComparer.Ordinal)) {
            var ex = Excluded.IsMatch(name);
            if (ex && !includeExcluded) continue;
            list.Add(new JObject {
                ["name"] = name, ["sources"] = new JArray(found[name].OrderBy(x => x)), ["excluded"] = ex, ["loadable"] = loadable == null ? null : loadable.Contains(name),
                ["reason"] = ex ? "menu/cutscene/memory/boss-rush by name" : null
            });
        }

        return new JObject { ["count"] = list.Count, ["scenes"] = list, ["activeScene"] = SceneManager.GetActiveScene().name, ["loadableKnown"] = loadable != null, ["loadableCount"] = loadable?.Count };
    }
}
