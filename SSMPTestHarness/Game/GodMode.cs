using System;
using System.Linq;
using GlobalEnums;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// hero/godmode: the game's own debug invincibility, CheatManager.Invincibility = FullInvincible (a static, not part of
/// the save, unlike PlayerData.isInvincible). From the game (build 1.1.33404): HeroController.CanTakeDamage() and
/// TakeDamage() refuse damage while it is FullInvincible; hazards (spikes, pits) still cause a hazard respawn.
/// HeroController.TakeDamage is still entered, so SSMP's own hooks there still run and log; a Harmony prefix adds a
/// harness event "damage_prevented" (amount, hazardType, source) for every hit god mode swallowed, so tests can tell
/// "no damage because god" from "no damage because of a bug". Not every health loss goes through the cheat check, so god
/// mode is also enforced at PlayerData.TakeHealth / HeroController.TakeHealth (skipped, event with via + caller chain) and by
/// a per-frame health watch (health that dropped without TakeHealth, e.g. a PlayMaker PlayerData action or a direct write,
/// is restored; event via=health-watch with the last TakeDamage call for context).
/// </summary>
internal static class GodMode {
    private static EventLog? _events;
    public static string? PatchError { get; private set; }
    public static bool On => CheatManager.Invincibility == CheatManager.InvincibilityStates.FullInvincible;
    public static int Prevented { get; private set; }

    public static void Patch(Harmony harmony, EventLog events) {
        _events = events;
        try {
            var m = AccessTools.GetDeclaredMethods(typeof(HeroController))
                .FirstOrDefault(x => x.Name == nameof(HeroController.TakeDamage) && x.GetParameters().Length >= 4);
            if (m == null) throw new MissingMethodException("HeroController.TakeDamage");
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(GodMode), nameof(TakeDamagePrefix)));
        } catch (Exception e) {
            PatchError = e.Message;
        }

        // Every health loss funnels into PlayerData.TakeHealth (HeroController.TakeDamage hits, DoSpecialDamage, CriticalDamage,
        // HeroController.TakeHealth): refuse it while god mode is on, whatever path (or SSMP hook) led there.
        try {
            var ptp = typeof(PlayerData).GetMethod(nameof(PlayerData.TakeHealth), new[] { typeof(int), typeof(bool), typeof(bool) });
            if (ptp != null) harmony.Patch(ptp, prefix: new HarmonyMethod(typeof(GodMode), nameof(PlayerDataTakeHealthPrefix)));
            var htp = typeof(HeroController).GetMethod(nameof(HeroController.TakeHealth), new[] { typeof(int) });
            if (htp != null) harmony.Patch(htp, prefix: new HarmonyMethod(typeof(GodMode), nameof(HeroTakeHealthPrefix)));
        } catch (Exception e) {
            PatchError = (PatchError == null ? "" : PatchError + "; ") + "TakeHealth: " + e.Message;
        }
    }

    private static string? _lastHit;
    private static float _lastHitTime;
    private static int _lastHealth = -1;
    private static float _allowUntil;
    public static int WatchRestored { get; private set; }

    /// <summary>The harness itself changes health on purpose (hero/set health, refill): do not undo it for a moment.</summary>
    public static void AllowHealthChange() {
        _allowUntil = Time.realtimeSinceStartup + 1f;
        _lastHealth = -1;
    }

    // ReSharper disable once InconsistentNaming
    private static bool PlayerDataTakeHealthPrefix(PlayerData __instance, int amount) {
        if (!On || amount <= 0 || Time.realtimeSinceStartup < _allowUntil) return true;
        Report("PlayerData.TakeHealth", amount, __instance.health);
        return false;
    }

    private static bool HeroTakeHealthPrefix(int amount) {
        if (!On || amount <= 0 || Time.realtimeSinceStartup < _allowUntil) return true;
        Report("HeroController.TakeHealth", amount, PlayerData.instance?.health ?? -1);
        return false;
    }

    private static void Report(string path, int amount, int hp) {
        Prevented++;
        string caller;
        try {
            var frames = new System.Diagnostics.StackTrace(2, false).GetFrames() ?? Array.Empty<System.Diagnostics.StackFrame>();
            caller = string.Join(" < ", frames.Select(f => f.GetMethod()).Where(m => m?.DeclaringType != null &&
                    !m.DeclaringType.FullName!.StartsWith("HarmonyLib") && !m.DeclaringType.FullName.StartsWith("MonoMod") && !m.DeclaringType.FullName.StartsWith("System.Reflection") &&
                    !m.Name.StartsWith("DMD<") && !m.Name.StartsWith("Hook<"))
                .Take(5).Select(m => m!.DeclaringType!.Name + "." + m.Name));
        } catch {
            caller = "?";
        }

        Emit(path, caller, amount, hp, null);
    }

    // damage_prevented is aggregated: one event per second per (via, source) with count and summed amount (a hazard can fire 100+/min).
    private sealed class Agg { public string Via = "", Source = ""; public int Count, Amount, Hp; public string? LastHit, Hazard; public float First; }
    private static readonly System.Collections.Generic.Dictionary<string, Agg> Pending = new();

    private static void Emit(string via, string? source, int amount, int hp, string? hazard) {
        if (_events == null) return;
        var key = via + "|" + source + "|" + hazard;
        if (!Pending.TryGetValue(key, out var a)) {
            a = Pending[key] = new Agg { Via = via, Source = source ?? "", Hazard = hazard, First = Time.realtimeSinceStartup };
        }
        a.Count++; a.Amount += amount; a.Hp = hp; a.LastHit = LastHit();
    }

    private static void Flush(bool force = false) {
        if (Pending.Count == 0 || _events == null) return;
        var now = Time.realtimeSinceStartup;
        foreach (var kv in Pending.ToList()) {
            var a = kv.Value;
            if (!force && now - a.First < 1f) continue;
            Pending.Remove(kv.Key);
            _events.Add(new JObject {
                ["kind"] = "harness", ["name"] = "damage_prevented",
                ["data"] = new JObject {
                    ["via"] = a.Via, ["source"] = a.Source, ["hazardType"] = a.Hazard, ["count"] = a.Count, ["amount"] = a.Amount,
                    ["windowMs"] = (int) ((now - a.First) * 1000), ["hp"] = a.Hp, ["lastHit"] = a.LastHit, ["scene"] = GameCommands.CurrentScene()
                }
            });
        }
    }

    private static string? LastHit() => _lastHit == null ? null : $"{_lastHit} ({Time.realtimeSinceStartup - _lastHitTime:0.0}s ago)";

    /// <summary>
    /// Called every frame: health that dropped while god mode is on without going through TakeHealth (a field written directly,
    /// a PlayMaker PlayerData action, a network sync) is put back and reported as damage_prevented via "health-watch".
    /// </summary>
    public static void Tick() {
        var pd = PlayerData.instance;
        Flush();
        if (!On || pd == null || _events == null) { _lastHealth = -1; return; }
        if (Time.realtimeSinceStartup < _allowUntil) { _lastHealth = pd.health; return; }
        if (_lastHealth > 0 && pd.health < _lastHealth && pd.health > 0 && !(HeroController.UnsafeInstance?.cState.dead ?? false)) {
            var amount = _lastHealth - pd.health;
            WatchRestored++;
            pd.health = _lastHealth;
            try { EventRegister.SendEvent(EventRegisterEvents.HealthUpdate); } catch { /* HUD refresh is best effort */ }
            Prevented++;
            Emit("health-watch (health field changed without TakeHealth)", "unknown: direct write / PlayMaker / sync", amount, pd.health, null);
        }

        _lastHealth = pd.health;
    }

    // ReSharper disable once InconsistentNaming
    private static void TakeDamagePrefix(HeroController __instance, GameObject go, int damageAmount, HazardType hazardType) {
        if (!On || _events == null) return;
        _lastHit = $"TakeDamage {go?.name} amount={damageAmount} hazard={hazardType}";
        _lastHitTime = Time.realtimeSinceStartup;
        try {
            // Would the hit have counted without god mode? (CanTakeDamage with the cheat temporarily off.)
            CheatManager.Invincibility = CheatManager.InvincibilityStates.Off;
            bool wouldCount;
            try {
                wouldCount = __instance.CanTakeDamage();
            } finally {
                CheatManager.Invincibility = CheatManager.InvincibilityStates.FullInvincible;
            }

            if (!wouldCount) return;
            Prevented++;
            Emit("HeroController.TakeDamage", go != null ? go.name : null, damageAmount, PlayerData.instance?.health ?? -1, hazardType.ToString());
        } catch {
            // never break damage handling
        }
    }

    public static JObject Set(bool on) {
        CheatManager.Invincibility = on ? CheatManager.InvincibilityStates.FullInvincible : CheatManager.InvincibilityStates.Off;
        _events?.AddState("hero.godmode", new JObject { ["on"] = on });
        return Status();
    }

    public static JObject Status() => new() {
        ["god"] = On, ["invincibility"] = CheatManager.Invincibility.ToString(), ["damagePrevented"] = Prevented, ["healthWatchRestored"] = WatchRestored,
        ["patchError"] = PatchError
    };
}
