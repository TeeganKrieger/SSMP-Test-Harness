using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;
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

    public void Register(CommandDispatcher d) {
        d.RegisterSync("scenes/list",
            "Scene names known to the game: build settings + the map's GameMapScene objects (when loaded). Result: scenes [{name, sources, excluded, reason}]. " +
            "Args: includeExcluded=true.",
            List);
    }

    private JToken List(CommandRequest req) {
        var includeExcluded = req.Bool("includeExcluded") ?? true;
        var found = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        void Add(string? name, string source) {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (!found.TryGetValue(name!, out var s)) found[name!] = s = new HashSet<string>();
            s.Add(source);
        }

        try {
            var n = SceneManager.sceneCountInBuildSettings;
            for (var i = 0; i < n; i++) {
                var path = SceneUtility.GetScenePathByBuildIndex(i);
                Add(System.IO.Path.GetFileNameWithoutExtension(path), "build");
            }
        } catch (Exception e) {
            _plugin.Log.LogWarning("scenes/list build settings: " + e.Message);
        }

        try {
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
                ["name"] = name, ["sources"] = new JArray(found[name].OrderBy(x => x)), ["excluded"] = ex,
                ["reason"] = ex ? "menu/cutscene/memory/boss-rush by name" : null
            });
        }

        return new JObject { ["count"] = list.Count, ["scenes"] = list, ["activeScene"] = SceneManager.GetActiveScene().name };
    }
}
