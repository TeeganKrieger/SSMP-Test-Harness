using System;
using System.Collections.Generic;
using System.Linq;
using HutongGames.PlayMaker;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// arena/state: read-only picture of every arena of the loaded scenes, for comparing two games (HarnessCli/Flows/ArenaSync.cs): each BattleScene with its private
/// progress, its gates and camera locks; the gate FSMs that belong to no BattleScene; and what is left of the dead (corpses, plus objects named like the boss) with
/// the animation they play. Nothing is changed.
/// </summary>
internal static class ArenaState {
    private const int MaxGates = 40;
    private const int MaxCorpses = 30;

    public static void Register(CommandDispatcher d) {
        d.RegisterSync("arena/state",
            "Read-only arena state: battleScenes[] (path, active, started, completed, currentWave, currentEnemies, enemiesToNext, waves = childCount per wave, " +
            "trigger {enabled, bounds}, camLocks {active, bounds[]}, gates[]), gates[] = gate FSMs without a BattleScene, gate = {path, x, y, fsm, state, closed " +
            "(null = unknown), active}; corpses[] (path, name, x, y, drawn, clip, playing, state): only what is drawn of objects named Corpse* (with name=BOSS also those starting with it) " +
            "and of their copies; hero {x, y}.",
            Read);
    }

    private static object? Field(object o, string name) => HarmonyLib.AccessTools.Field(o.GetType(), name)?.GetValue(o);

    /// <summary>World rectangle of a collider from its own shape: <c>Collider2D.bounds</c> is empty while it is disabled or inactive (a running battle's trigger).</summary>
    private static JObject? ShapeRect(Collider2D? c) {
        if (c == null) return null;
        var pts = new List<Vector2>();
        switch (c) {
            case BoxCollider2D b:
                var h = b.size / 2f;
                pts.AddRange(new[] { new Vector2(-h.x, -h.y), new Vector2(h.x, -h.y), new Vector2(h.x, h.y), new Vector2(-h.x, h.y) }.Select(p => p + b.offset));
                break;
            case PolygonCollider2D p:
                pts.AddRange(p.points.Select(x => x + p.offset));
                break;
            default:
                if (!c.enabled || !c.gameObject.activeInHierarchy) return null;
                pts.Add(c.transform.InverseTransformPoint(c.bounds.min));
                pts.Add(c.transform.InverseTransformPoint(c.bounds.max));
                break;
        }

        if (pts.Count == 0) return null;
        var w = pts.Select(x => (Vector2) c.transform.TransformPoint(x)).ToList();
        return new JObject {
            ["minX"] = Geometry.R(w.Min(v => v.x)), ["maxX"] = Geometry.R(w.Max(v => v.x)),
            ["minY"] = Geometry.R(w.Min(v => v.y)), ["maxY"] = Geometry.R(w.Max(v => v.y))
        };
    }

    private static bool IsGate(PlayMakerFSM f) {
        if (f.FsmName == "BG Control") return true;
        try {
            return f.FsmGlobalTransitions.Concat(f.FsmStates.SelectMany(s => s.Transitions))
                    .Any(t => t.EventName is "BG CLOSE" or "BG OPEN" or "BG QUICK CLOSE" or "BG QUICK OPEN");
        } catch (Exception) {
            return false;
        }
    }

    private static JObject Gate(PlayMakerFSM f) {
        var state = f.ActiveStateName;
        return new JObject {
            ["path"] = EntityCommands.PathOf(f.transform), ["x"] = Geometry.R(f.transform.position.x), ["y"] = Geometry.R(f.transform.position.y),
            ["fsm"] = f.FsmName, ["state"] = state, ["closed"] = GateStates.Closed(state), ["active"] = f.gameObject.activeInHierarchy
        };
    }

    private static JObject Battle(BattleScene bs, HashSet<PlayMakerFSM> used) {
        var o = new JObject {
            ["path"] = EntityCommands.PathOf(bs.transform), ["active"] = bs.isActiveAndEnabled,
            ["started"] = Field(bs, "started") as bool?, ["completed"] = Field(bs, "completed") as bool?,
            ["currentWave"] = bs.currentWave, ["currentEnemies"] = bs.currentEnemies, ["enemiesToNext"] = bs.enemiesToNext,
            ["waves"] = new JArray((bs.waves ?? new List<BattleWave>()).Select(w => w != null ? w.transform.childCount : -1))
        };
        var trigger = (Collider2D?) bs.GetComponent<BoxCollider2D>() ?? bs.GetComponent<PolygonCollider2D>();
        if (trigger != null) o["trigger"] = new JObject { ["enabled"] = trigger.enabled, ["bounds"] = ShapeRect(trigger) };
        if (bs.camLocks != null)
            o["camLocks"] = new JObject {
                ["active"] = bs.camLocks.activeInHierarchy,
                ["bounds"] = new JArray(bs.camLocks.GetComponentsInChildren<CameraLockArea>(true)
                    .Select(a => ShapeRect(a.GetComponent<Collider2D>() ?? a.GetComponentInChildren<Collider2D>(true))).Where(r => r != null).Take(8))
            };
        var gates = new JArray();
        if (bs.gates != null)
            foreach (Transform child in bs.gates.transform) {
                var fsms = child.GetComponents<PlayMakerFSM>();
                var f = fsms.FirstOrDefault(IsGate) ?? fsms.FirstOrDefault();
                if (f == null) continue;
                foreach (var x in fsms) used.Add(x);
                gates.Add(Gate(f));
            }

        o["gates"] = gates;
        return o;
    }

    /// <summary>A sprite a player can see: active, its renderer on, alpha above 0. Particles, lines and bare meshes do not count.</summary>
    private static bool Drawn(Renderer r) {
        if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) return false;
        if (r is SpriteRenderer s) return s.sprite != null && s.color.a > 0f;
        return r.TryGetComponent<tk2dBaseSprite>(out var tk) && tk.color.a > 0f;
    }

    private static Transform? DrawnPart(Transform t) => t.GetComponentsInChildren<Renderer>(false).FirstOrDefault(Drawn)?.transform;

    private static string Original(string name) => name.Replace("(Clone)", "").Trim();

    /// <summary>
    /// What is seen of the dead: the objects named Corpse* or like the boss, those in a holder ("Corpses", "Corpse Projectiles") one by one, and the copies
    /// ("name(Clone)", outside the holder) that stand for any of them on the other player's game.
    /// </summary>
    private static IEnumerable<JObject> Seen(string? boss) {
        var all = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).Where(t => t != null).ToList();
        var roots = all.Where(t => t.name.StartsWith("Corpse", StringComparison.Ordinal) ||
                                   (!string.IsNullOrEmpty(boss) && t.name.StartsWith(boss, StringComparison.OrdinalIgnoreCase))).ToList();
        var inside = new HashSet<string>(roots.SelectMany(t => t.GetComponentsInChildren<Transform>(true))
            .Where(c => c.TryGetComponent<Renderer>(out _)).Select(c => Original(c.name)), StringComparer.Ordinal);
        var copies = all.Where(t => t.name.EndsWith("(Clone)", StringComparison.Ordinal) && inside.Contains(Original(t.name)));
        var listed = new HashSet<Transform>();
        foreach (var t in roots.Concat(copies)) {
            var holder = !t.TryGetComponent<Renderer>(out _) && Original(t.name).EndsWith("s", StringComparison.Ordinal);
            foreach (var o in holder ? t.Cast<Transform>() : new[] { t }) {
                if (!o.gameObject.activeInHierarchy || DrawnPart(o) is not { } part || !listed.Add(part)) continue;
                yield return Remains(o, part);
            }
        }
    }

    private static JObject Remains(Transform t, Transform part) {
        var tk = part.GetComponent<tk2dSpriteAnimator>() ?? t.GetComponentsInChildren<tk2dSpriteAnimator>(false).FirstOrDefault();
        var fsm = t.GetComponent<PlayMakerFSM>();
        // a holder without a sprite of its own says nothing about where it is seen
        var at = t.TryGetComponent<Renderer>(out _) ? t : part;
        return new JObject {
            ["path"] = EntityCommands.PathOf(t), ["name"] = t.name, ["x"] = Geometry.R(at.position.x), ["y"] = Geometry.R(at.position.y), ["drawn"] = true,
            ["clip"] = tk != null ? tk.CurrentClip?.name : null, ["playing"] = tk != null && tk.Playing,
            ["state"] = fsm != null && fsm.enabled ? fsm.ActiveStateName : null
        };
    }

    private static JToken Read(CommandRequest req) {
        var used = new HashSet<PlayMakerFSM>();
        var battles = new JArray(UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .Where(b => b != null && b.gameObject.scene.IsValid()).Select(b => Battle(b, used)));
        var gates = new JArray(UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .Where(f => f != null && f.gameObject.scene.IsValid() && !used.Contains(f) && IsGate(f)).Take(MaxGates).Select(Gate));
        var boss = req.Str("name");
        var corpses = new JArray(Seen(boss).Take(MaxCorpses));
        var result = new JObject { ["scene"] = GameCommands.CurrentScene(), ["battleScenes"] = battles, ["gates"] = gates, ["corpses"] = corpses };
        var hc = HeroController.UnsafeInstance;
        if (hc != null) result["hero"] = new JObject { ["x"] = Geometry.R(hc.transform.position.x), ["y"] = Geometry.R(hc.transform.position.y) };
        return result;
    }
}
