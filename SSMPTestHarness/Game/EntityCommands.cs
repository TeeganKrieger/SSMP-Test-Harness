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
            "List HealthManager entities in loaded scenes. Args: includeInactive=false, includeDead=true, name? (case-insensitive; a name equal to an object name (ignoring (Clone)) selects ONLY those objects, otherwise substring), exact=false (force whole-name match), " +
            "Every entity carries live (true = the copy simulated/shown on this player: the clone on a client, the original on the scene host; false = the stale twin): lookups by ssmpId/name must use live=true. " +
            "details=false (components, fsms, parent, baseName per entity), spawns=false (with details: what the entity can summon: FSM spawn/fling/create actions with fsm, state, action, prefab, mechanism).",
            List);
        d.RegisterSync("entities/damage",
            "Hit an entity. Target: instanceId | ssmpId | path | name (substring, first match). " +
            "Args: amount=1, attackType=Nail, method=hit|takeDamage|extra, direction=0, fromHero=true, ignoreInvulnerable=false, ignoreBlock (default: = ignoreInvulnerable).",
            Damage);
    }

    /// <summary>"X(Clone)(Clone)" -> "X": SSMP's client-side copies carry the (Clone) suffix.</summary>
    internal static string StripClone(string n) => SSMPTestHarness.Shared.EntityLive.StripClone(n);

    /// <summary>
    /// true = only objects whose name (without (Clone)) equals the filter, case-insensitive. Chosen when exact=true was given, or when such
    /// an object exists at all: the filter "Splinter Queen" must not also return "Splinter Queen Spike (3)" and a boss name must not match
    /// its summons. Without any exact match the filter stays a substring match (discovery).
    /// </summary>
    internal static bool NameMatchMode(IEnumerable<string> names, string? filter, bool forceExact) =>
        filter != null && (forceExact || names.Any(n => string.Equals(StripClone(n), filter.Trim(), StringComparison.OrdinalIgnoreCase)));

    internal static bool NameMatches(string name, string filter, bool exact) =>
        exact ? string.Equals(StripClone(name), filter.Trim(), StringComparison.OrdinalIgnoreCase) : name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool PartOfEntity(Transform t, System.Collections.Generic.Dictionary<GameObject, (ushort id, string role, string type)> entities, string filter) {
        for (var p = t; p != null; p = p.parent)
            if (entities.TryGetValue(p.gameObject, out var e) && SSMPTestHarness.Shared.EntityLive.IsEntityNamed(p.name, e.type, filter)) return true;
        return false;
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

    private static readonly System.Text.RegularExpressions.Regex IdleState = new(
        @"^\s*(away|idle( \d+)?|dormant.*|in roof|roof|pre[- ]?(fight|battle).*|inactive|sleep.*|asleep|init.*|wait(ing)?( for.*)?|rest|resting|pause[d]?|none|dummy|hidden|hiding|hibernat.*|disabled)\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex BrainName = new(
        @"^(control|behaviou?r|boss control|boss|brain|ai|attack control|attacks|phase control|phases?|battle control|fight control|main)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex HelperName = new(
        @"(effect|protect|audio|sound|flash|shake|damage|hit|death|die|corpse|lowpass|vent|spawn|fx|shadow|light|glow|particle|hero|lava|steam|camera|music|reaction|stun|bounce|recoil|flip|face|check|detect|proxy|receiver|drop|blood)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Enabled brain FSMs of the entity (own object first, then parents): Control/Behaviour/... by name, else any non-helper FSM. Preferred names first.</summary>
    private static List<PlayMakerFSM> BrainFsms(GameObject go) {
        var all = go.GetComponents<PlayMakerFSM>().Concat(go.GetComponentsInParent<PlayMakerFSM>(true)).Where(f => f != null).Distinct().ToList();
        var named = all.Where(f => BrainName.IsMatch(f.FsmName ?? "")).ToList();
        if (named.Count > 0) return named.OrderBy(f => string.Equals(f.FsmName, "Control", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        return all.Where(f => !HelperName.IsMatch(f.FsmName ?? "")).ToList();
    }

    private static readonly Dictionary<int, double> FirstSeenZ = new();

    private static double FirstZ(GameObject go) {
        var id = go.GetInstanceID();
        if (!FirstSeenZ.TryGetValue(id, out var z)) FirstSeenZ[id] = z = Math.Round(go.transform.position.z, 4);
        return z;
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
            // Transform world z (position carries x/y only) and the z first seen for this object by the harness (approximates the scene-file z).
            ["z"] = Math.Round(go.transform.position.z, 4),
            ["z0"] = FirstZ(go),
            ["hp"] = hm.hp,
            ["initHp"] = hm.initHp,
            ["isDead"] = hm.isDead,
            // hasSpecialDeath enemies reach hp<=0 first and die later through their FSM ("ZERO HP"): isDead stays false meanwhile. Stop hitting, wait for isDead/disappearance.
            ["dying"] = !hm.isDead && hm.hp <= 0,
            ["invincible"] = SafeBool(() => hm.IsInvincible),
            ["enemyType"] = hm.enemyType.ToString(),
            // No reliable boss flag on HealthManager; heuristic only (name / boss scene object).
            ["isBossGuess"] = go.name.IndexOf("boss", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              go.GetComponentInParent<BossSceneController>() != null
        };

        // Boss detection, FSM-name agnostic: the entity's brain FSM(s) (Control, Behaviour, Boss Control, ... on the entity or its parents) and whether any is
        // out of its idle/dormant state. Effect/helper FSMs (Protect From Below, Control Invincible Effect, Death, ...) are ignored.
        var brains = BrainFsms(go);
        if (brains.Count > 0) {
            // fsmStates: by FSM name (backward compatible; a second FSM of the same name gets " (2)" instead of overwriting the first);
            // fsmStatesByPath: "gameobject path [fsm name]" -> state, unambiguous (two 'Control' FSMs: boss + Boss Scene).
            var states = new JObject();
            var byPath = new JObject();
            foreach (var f in brains) {
                var nm = f.FsmName ?? "";
                var key = nm;
                for (var i = 2; states.ContainsKey(key); i++) key = $"{nm} ({i})";
                states[key] = f.ActiveStateName ?? "";
                byPath[$"{PathOf(f.transform)} [{nm}]"] = f.ActiveStateName ?? "";
            }

            obj["fsmStates"] = states;
            obj["fsmStatesByPath"] = byPath;
            // The boss's own Control FSM = the brain on the HealthManager's object (Control preferred); a parent's FSM (Boss Scene 'Control') only as a fallback.
            var main = brains.Where(f => f.gameObject == go).FirstOrDefault() ?? brains[0];
            var st = main.ActiveStateName ?? "";
            obj["controlState"] = st;
            obj["controlFsm"] = main.FsmName;
            obj["controlPath"] = PathOf(main.transform);
            obj["fightActive"] = go.activeInHierarchy && !hm.isDead && brains.Any(f => { var n = f.ActiveStateName ?? ""; return n.Length > 0 && !IdleState.IsMatch(n); });
        }

        // The entity can be the SSMP object itself or a child of it (health managers on sub-objects).
        var t = go.transform;
        while (t != null) {
            if (ssmp.TryGetValue(t.gameObject, out var info)) {
                obj["ssmpId"] = info.id;
                obj["ssmpRole"] = info.role;
                obj["ssmpType"] = info.type;
                // true = this HealthManager sits on the SSMP entity object itself (the entity root), false = a sub-part of it.
                obj["ssmpRoot"] = t == go.transform;
                break;
            }

            t = t.parent;
        }

        return obj;
    }

    private static readonly HashSet<string> BoringComponents = new(StringComparer.Ordinal) {
        "Transform", "RectTransform", "SpriteRenderer", "MeshRenderer", "MeshFilter", "Rigidbody2D", "BoxCollider2D",
        "CircleCollider2D", "PolygonCollider2D", "CapsuleCollider2D", "EdgeCollider2D", "Animator", "AudioSource",
        "tk2dSprite", "tk2dSpriteAnimator", "HealthManager", "PlayMakerFSM", "PlayMakerUnity2DProxy"
    };

    /// <summary>details=true: the object's own component types (minus common Unity/rendering ones), its FSM names and
    /// the nearest named ancestor, to guess what kind of enemy an unsynced HealthManager is.</summary>
    private static void AddDetails(HealthManager hm, JObject d, bool spawns) {
        var go = hm.gameObject;
        var comps = new JArray();
        foreach (var c in go.GetComponents<Component>()) {
            if (c == null) continue;
            var n = c.GetType().Name;
            if (!BoringComponents.Contains(n) && !comps.Any(x => (string?) x == n)) comps.Add(n);
        }

        d["components"] = comps;
        d["fsms"] = new JArray(go.GetComponents<PlayMakerFSM>().Where(f => f != null).Select(f => f.FsmName).Distinct());
        if (spawns) d["spawns"] = SpawnScan.Scan(go);
        d["parent"] = go.transform.parent != null ? go.transform.parent.name : null;
        d["baseName"] = BaseName(go.name);
        d["activeSelf"] = go.activeSelf;
        // Parent chain (nearest first): which ancestor keeps the entity inactive (save-state / scripted activation), for "not-active-on-host" triage.
        var chain = new JArray();
        for (var p = go.transform.parent; p != null; p = p.parent) chain.Add(new JObject { ["name"] = p.name, ["activeSelf"] = p.gameObject.activeSelf });
        d["parents"] = chain;
        // Animation: every tk2dSpriteAnimator under the entity (also inactive children); "anim" stays the old single field (first ACTIVE animator's clip).
        try {
            var animators = new JArray();
            foreach (var tk in go.GetComponentsInChildren<tk2dSpriteAnimator>(true)) {
                if (tk == null) continue;
                animators.Add(new JObject {
                    ["path"] = PathOf(tk.transform),
                    ["activeSelf"] = tk.gameObject.activeSelf,
                    ["activeInHierarchy"] = tk.gameObject.activeInHierarchy,
                    ["clip"] = tk.CurrentClip?.name,
                    ["isPlaying"] = SafeBool(() => tk.Playing),
                    ["clipCount"] = tk.Library != null && tk.Library.clips != null ? tk.Library.clips.Length : (int?) null
                });
            }

            d["animators"] = animators;
            var single = go.GetComponentInChildren<tk2dSpriteAnimator>();
            if (single != null && single.CurrentClip != null) d["anim"] = single.CurrentClip.name;
            // The animator SSMP syncs: the root's own animator if present, else the first child animator whose gameObject is activeSelf (same rule as SSMP).
            var sync = go.GetComponent<tk2dSpriteAnimator>();
            if (sync == null) sync = go.GetComponentsInChildren<tk2dSpriteAnimator>(true).FirstOrDefault(a => a != null && a.transform != go.transform && a.gameObject.activeSelf);
            if (sync != null) d["animSync"] = new JObject { ["path"] = PathOf(sync.transform), ["clip"] = sync.CurrentClip?.name, ["isPlaying"] = SafeBool(() => sync.Playing) };
        } catch {
            // best effort
        }
    }

    /// <summary>Object name without Unity's clone/duplicate suffixes: "Mosscreep (3)(Clone)" -> "Mosscreep".</summary>
    internal static string BaseName(string name) {
        var n = name.Replace("(Clone)", "").Trim();
        while (true) {
            var m = System.Text.RegularExpressions.Regex.Match(n, @"^(.*?)\s*\(\d+\)$");
            if (!m.Success) break;
            n = m.Groups[1].Value.Trim();
        }

        return n;
    }

    private static bool? SafeBool(Func<bool> f) {
        try {
            return f();
        } catch {
            return null;
        }
    }

    /// <summary>Last description of every entity listed or damaged (by instance id), to report entities that
    /// were destroyed since (killed enemies are often deactivated or destroyed right away).</summary>
    private static readonly Dictionary<int, JObject> LastSeen = new();

    private static JObject RememberAndReturn(JObject described) {
        Remember(described);
        return described;
    }

    private static void Remember(JObject described) {
        if (LastSeen.Count > 2000) LastSeen.Clear();
        LastSeen[(int) described["instanceId"]!] = (JObject) described.DeepClone();
    }

    private JToken List(CommandRequest req) {
        var includeInactive = req.Bool("includeInactive") ?? false;
        var includeDead = req.Bool("includeDead") ?? true;
        var nameFilter = req.Str("name");
        var details = req.Bool("details") ?? false;
        var bossMinHp = req.Int("bossMinHp") ?? 120;
        var ssmp = _plugin.Ssmp.EntityMap();
        var list = new JArray();
        var present = new HashSet<int>();
        // Always search inactive objects too: a killed enemy is usually deactivated, and includeDead (default true)
        // should still show it. Inactive living objects only with includeInactive.
        var candidates = Find(true).ToList();
        var nameMode = NameMatchMode(candidates.Select(h => h.gameObject.name), nameFilter, req.Bool("exact") ?? false);
        // no health object is called like that: the synced entity it is part of may be (a boss whose health sits on a child, e.g. Wisp Pyre Effigy / FatherOfTheFlame)
        var byEntity = nameFilter != null && !candidates.Any(h => NameMatches(h.gameObject.name, nameFilter, nameMode));
        foreach (var hm in candidates) {
            present.Add(hm.gameObject.GetInstanceID());
            var active = hm.gameObject.activeInHierarchy;
            if (!includeDead && hm.isDead) continue;
            if (!active && !includeInactive && !(includeDead && hm.isDead)) continue;
            if (nameFilter != null && !(byEntity ? PartOfEntity(hm.transform, ssmp, nameFilter) : NameMatches(hm.gameObject.name, nameFilter, nameMode))) {
                continue;
            }

            var d = Describe(hm, ssmp);
            d["bossLike"] = (bool?) d["isBossGuess"] == true || hm.initHp >= bossMinHp;
            if (details) AddDetails(hm, d, req.Bool("spawns") ?? false);
            Remember(d);
            list.Add(d);
        }

        MarkLive(list);

        // Previously seen entities (matching the filter) whose objects no longer exist: destroyed, typically killed.
        var destroyed = new JArray();
        if (includeDead) {
            foreach (var kv in LastSeen.ToList()) {
                if (present.Contains(kv.Key)) continue;
                var name = (string?) kv.Value["name"] ?? "";
                if (nameFilter != null && !NameMatches(name, nameFilter, nameMode || NameMatchMode([name], nameFilter, false))) continue;
                var copy = (JObject) kv.Value.DeepClone();
                copy["destroyed"] = true;
                destroyed.Add(copy);
            }
        }

        var battle = BattleSceneActive();
        var result = new JObject {
            ["scene"] = GameCommands.CurrentScene(),
            ["count"] = list.Count,
            ["entities"] = list,
            // Only real bosses count: boss-like (name/BossSceneController) or hp >= bossMinHp (default 120), or an explicit name filter.
            ["fightActiveCount"] = list.Count(e => (bool?) e["fightActive"] == true && ((bool?) e["bossLike"] == true || nameFilter != null)) + (battle ? 1 : 0),
            ["battleSceneActive"] = battle,
            ["activeNonBossCount"] = list.Count(e => (bool?) e["fightActive"] == true && (bool?) e["bossLike"] != true && nameFilter == null),
            ["isSceneHost"] = SafeSceneHost()
        };
        if (destroyed.Count > 0) result["destroyed"] = destroyed;
        return result;
    }

    /// <summary>
    /// "live" on every listed entity: true for the copy that is simulated/shown on this player (the clone on a client, the original on the scene host); false for the stale twin
    /// (deactivated original with an old hp). Copies of one ssmpId compete (<see cref="SSMPTestHarness.Shared.EntityLive.Rank"/>); entities without ssmpId are live when active.
    /// A lookup by ssmpId or name takes the entry with live=true.
    /// </summary>
    private void MarkLive(JArray list) {
        var liveRole = SSMPTestHarness.Shared.EntityLive.LiveRole(SafeSceneHost());
        foreach (var e in list.OfType<JObject>()) e["live"] = e["ssmpId"] == null && (bool?) e["active"] != false;
        foreach (var g in list.OfType<JObject>().Where(e => e["ssmpId"] != null).GroupBy(e => (int) e["ssmpId"]!)) {
            // the entity root first (health managers on sub-parts share the id), then the best-ranked copy
            var best = g.OrderByDescending(e => (bool?) e["ssmpRoot"] != false)
                .ThenBy(e => SSMPTestHarness.Shared.EntityLive.Rank((bool?) e["active"] != false, (string?) e["ssmpRole"], liveRole)).First();
            var bestRank = SSMPTestHarness.Shared.EntityLive.Rank((bool?) best["active"] != false, (string?) best["ssmpRole"], liveRole);
            foreach (var e in g) e["live"] = SSMPTestHarness.Shared.EntityLive.Rank((bool?) e["active"] != false, (string?) e["ssmpRole"], liveRole) == bestRank && (bool?) e["ssmpRoot"] == (bool?) best["ssmpRoot"];
        }
    }

    private static readonly System.Text.RegularExpressions.Regex BattleDone = new(
        @"^\s*(idle|init|inactive|dormant|wait.*|none|end|ended|complete[d]?|done|finished|dead|disabled|activated|check.*complete.*)\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>True when a "Battle Scene" FSM in a loaded scene is in a running state (not idle/finished).</summary>
    private static bool BattleSceneActive() {
        try {
            foreach (var f in UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) {
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                if (!f.FsmName.Equals("Battle Scene", StringComparison.OrdinalIgnoreCase) && !f.FsmName.Equals("Boss Scene", StringComparison.OrdinalIgnoreCase)) continue;
                var st = f.ActiveStateName ?? "";
                if (st.Length > 0 && !BattleDone.IsMatch(st)) return true;
            }
        } catch {
            // best effort
        }

        return false;
    }

    /// <summary>Forget entities of unloaded scenes (called on scene change).</summary>
    internal static void ForgetDestroyed() => LastSeen.Clear();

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
            var found = all.Select(h => {
                var t = h.transform;
                while (t != null) {
                    if (map.TryGetValue(t.gameObject, out var i) && i.id == ssmpId.Value) return (h, role: i.role, ok: true);
                    t = t.parent;
                }

                return (h, role: "", ok: false);
            }).Where(x => x.ok).ToList();
            // The live object is the clone ("client" role) on every player but the scene host and the original ("host" role) on the scene host. Active objects first, then the
            // preferred role: a dead clone is still preferred over the inactive original (hitting that one is what hit 'Lilypad Fly' instead of the clone). The other role's
            // object is used only when it is active; an inactive other-role object is never hit.
            var preferred = SSMPTestHarness.Shared.EntityLive.LiveRole(SafeSceneHost());
            var matches = found.OrderBy(x => SSMPTestHarness.Shared.EntityLive.Rank(x.h.gameObject.activeInHierarchy, x.role, preferred));
            var pick = matches.FirstOrDefault();
            if (pick.h == null) throw new HarnessException("not_found", $"No entity with ssmpId {ssmpId}");
            if (!pick.h.gameObject.activeInHierarchy && pick.role != preferred)
                throw new HarnessException("not_found", $"ssmpId {ssmpId}: only the inactive {pick.role} object '{pick.h.gameObject.name}' is left (the live '{preferred}' object is gone)");
            return pick.h;
        }

        var path = req.Str("path");
        if (path != null) {
            return all.Where(h => PathOf(h.transform) == path).OrderByDescending(h => h.gameObject.activeInHierarchy)
                       .FirstOrDefault() ??
                   throw new HarnessException("not_found", $"No entity with path '{path}'");
        }

        var name = req.Str("name");
        if (name != null) {
            var pool = all.ToList();
            var mode = NameMatchMode(pool.Select(h => h.gameObject.name), name, req.Bool("exact") ?? false);
            // Active first (SSMP's inactive twin never takes damage), then alive, then the main body: highest max hp (summons/spikes are tiny).
            return pool.Where(h => NameMatches(h.gameObject.name, name, mode))
                       .OrderByDescending(h => h.gameObject.activeInHierarchy).ThenBy(h => h.isDead)
                       .ThenByDescending(h => h.initHp)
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
            // A blocking / invincible boss (lostlace sat invincible at hp 1348) blocks hits unless IgnoreBlock is set too; follows ignoreInvulnerable unless given.
            IgnoreBlock = req.Bool("ignoreBlock") ?? (req.Bool("ignoreInvulnerable") ?? false),
            IsHeroDamage = fromHero,
            IsManualTrigger = true
        };

        var before = hm.hp;
        var wasDead = hm.isDead;
        string? response = null;
        SoundCommands.HarnessHit();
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
            ["target"] = RememberAndReturn(Describe(hm, _plugin.Ssmp.EntityMap())),
            ["method"] = method,
            ["hitResponse"] = response,
            ["hpBefore"] = before,
            ["hpAfter"] = hm.hp,
            // What the hit really took off (difficulty multipliers turn 1 raw into 2 applied): expected hp elsewhere = hpBefore - appliedDamage.
            ["appliedDamage"] = before - hm.hp,
            ["lethal"] = hm.hp <= 0,
            ["wasDead"] = wasDead,
            ["isDead"] = hm.isDead
        };
    }
}
