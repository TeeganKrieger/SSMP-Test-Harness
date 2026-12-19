using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>Enemy listing and damage via HealthManager.</summary>
internal sealed class EntityCommands {
    private readonly HarnessPlugin _plugin;

    public EntityCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("entities",
            "List HealthManager entities in loaded scenes. Args: includeInactive=false, includeDead=true, name? (substring filter).",
            List);
        d.RegisterSync("entities/damage",
            "Hit an entity. Target: instanceId | ssmpId | path | name (substring, first match). " +
            "Args: amount=1, attackType=Nail, method=hit|takeDamage|extra, direction=0, fromHero=true, ignoreInvulnerable=false.",
            Damage);
    }

    private static IEnumerable<HealthManager> Find(bool includeInactive) {
        return UnityEngine.Object.FindObjectsByType<HealthManager>(
                includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude,
                FindObjectsSortMode.None)
            .Where(hm => hm != null && hm.gameObject.scene.IsValid());
    }

    /// <summary>Scene-relative hierarchy path; comparable across game instances (unlike instance ids).</summary>
    public static string PathOf(Transform t) {
        var parts = new List<string>();
        while (t != null) {
            parts.Add(t.name);
            t = t.parent;
        }

        parts.Reverse();
        var sb = new StringBuilder();
        foreach (var p in parts) {
            if (sb.Length > 0) sb.Append('/');
            sb.Append(p);
        }

        return sb.ToString();
    }

    private JObject Describe(HealthManager hm, Dictionary<GameObject, (ushort id, string role, string type)> ssmp) {
        var go = hm.gameObject;
        var obj = new JObject {
            ["instanceId"] = go.GetInstanceID(),
            ["name"] = go.name,
            ["path"] = PathOf(go.transform),
            ["scene"] = go.scene.name,
            ["active"] = go.activeInHierarchy,
            ["position"] = GameCommands.Vec(go.transform.position),
            ["hp"] = hm.hp,
            ["initHp"] = hm.initHp,
            ["isDead"] = hm.isDead,
            ["invincible"] = SafeBool(() => hm.IsInvincible),
            ["enemyType"] = hm.enemyType.ToString(),
            // No reliable boss flag on HealthManager; heuristic only (name / boss scene object).
            ["isBossGuess"] = go.name.IndexOf("boss", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              go.GetComponentInParent<BossSceneController>() != null
        };

        // The entity can be the SSMP object itself or a child of it (health managers on sub-objects).
        var t = go.transform;
        while (t != null) {
            if (ssmp.TryGetValue(t.gameObject, out var info)) {
                obj["ssmpId"] = info.id;
                obj["ssmpRole"] = info.role;
                obj["ssmpType"] = info.type;
                break;
            }

            t = t.parent;
        }

        return obj;
    }

    private static bool? SafeBool(Func<bool> f) {
        try {
            return f();
        } catch {
            return null;
        }
    }

    private JToken List(CommandRequest req) {
        var includeInactive = req.Bool("includeInactive") ?? false;
        var includeDead = req.Bool("includeDead") ?? true;
        var nameFilter = req.Str("name");
        var ssmp = _plugin.Ssmp.EntityMap();
        var list = new JArray();
        foreach (var hm in Find(includeInactive)) {
            if (!includeDead && hm.isDead) continue;
            if (nameFilter != null && hm.gameObject.name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0) {
                continue;
            }

            list.Add(Describe(hm, ssmp));
        }

        return new JObject {
            ["scene"] = GameCommands.CurrentScene(),
            ["count"] = list.Count,
            ["entities"] = list,
            ["isSceneHost"] = SafeSceneHost()
        };
    }

    private bool? SafeSceneHost() {
        try {
            return _plugin.Ssmp.Present && _plugin.Ssmp.IsConnected() ? _plugin.Ssmp.IsSceneHost() : null;
        } catch (HarnessException) {
            return null;
        }
    }

    private HealthManager Resolve(CommandRequest req) {
        var all = Find(true).ToList();
        var instanceId = req.Int("instanceId");
        if (instanceId.HasValue) {
            return all.FirstOrDefault(h => h.gameObject.GetInstanceID() == instanceId.Value) ??
                   throw new HarnessException("not_found", $"No entity with instanceId {instanceId}");
        }

        var ssmpId = req.Int("ssmpId");
        if (ssmpId.HasValue) {
            var map = _plugin.Ssmp.EntityMap();
            // Prefer the active object (on a scene client the client object is the visible one).
            var matches = all.Where(h => {
                var t = h.transform;
                while (t != null) {
                    if (map.TryGetValue(t.gameObject, out var i) && i.id == ssmpId.Value) return true;
                    t = t.parent;
                }

                return false;
            }).OrderByDescending(h => h.gameObject.activeInHierarchy).ToList();
            return matches.FirstOrDefault() ??
                   throw new HarnessException("not_found", $"No entity with ssmpId {ssmpId}");
        }

        var path = req.Str("path");
        if (path != null) {
            return all.Where(h => PathOf(h.transform) == path).OrderByDescending(h => h.gameObject.activeInHierarchy)
                       .FirstOrDefault() ??
                   throw new HarnessException("not_found", $"No entity with path '{path}'");
        }

        var name = req.Str("name");
        if (name != null) {
            return all.Where(h => h.gameObject.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                       .OrderByDescending(h => h.gameObject.activeInHierarchy).ThenBy(h => h.isDead)
                       .FirstOrDefault() ??
                   throw new HarnessException("not_found", $"No entity matching name '{name}'");
        }

        throw new HarnessException("bad_args", "Specify instanceId, ssmpId, path or name");
    }

    private JToken Damage(CommandRequest req) {
        if (!_plugin.Settings.AllowCheats.Value) {
            throw new HarnessException("cheats_disabled", "AllowCheats is disabled in the harness config");
        }

        var hm = Resolve(req);
        var amount = req.Int("amount") ?? 1;
        if (amount <= 0) throw new HarnessException("bad_args", "amount must be > 0");
        var method = (req.Str("method") ?? "hit").ToLowerInvariant();
        var attackTypeName = req.Str("attackType") ?? "Nail";
        if (!Enum.TryParse<AttackTypes>(attackTypeName, true, out var attackType)) {
            throw new HarnessException("bad_args", $"Unknown attackType '{attackTypeName}'",
                new JArray(Enum.GetNames(typeof(AttackTypes)).Cast<object>().ToArray()));
        }

        var hero = HeroController.UnsafeInstance;
        var fromHero = req.Bool("fromHero") ?? true;
        var hit = new HitInstance {
            // SSMP treats hits whose source is the local hero (or unknown) as local hits that it synchronises.
            Source = fromHero && hero != null ? hero.gameObject : null!,
            AttackType = attackType,
            DamageDealt = amount,
            Multiplier = 1f,
            MagnitudeMultiplier = 1f,
            Direction = req.Float("direction") ?? 0f,
            IsFirstHit = true,
            IgnoreInvulnerable = req.Bool("ignoreInvulnerable") ?? false,
            IsHeroDamage = fromHero,
            IsManualTrigger = true
        };

        var before = hm.hp;
        var wasDead = hm.isDead;
        string? response = null;
        switch (method) {
            case "hit":
                response = hm.Hit(hit).ToString();
                break;
            case "takedamage":
                hm.TakeDamage(hit);
                break;
            case "extra":
                hm.ApplyExtraDamage(amount);
                break;
            default:
                throw new HarnessException("bad_args", "method must be hit, takeDamage or extra");
        }

        return new JObject {
            ["target"] = Describe(hm, _plugin.Ssmp.EntityMap()),
            ["method"] = method,
            ["hitResponse"] = response,
            ["hpBefore"] = before,
            ["hpAfter"] = hm.hp,
            ["wasDead"] = wasDead,
            ["isDead"] = hm.isDead
        };
    }
}
