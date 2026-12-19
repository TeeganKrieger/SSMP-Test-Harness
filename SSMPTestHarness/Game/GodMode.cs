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
/// "no damage because god" from "no damage because of a bug".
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
    }

    // ReSharper disable once InconsistentNaming
    private static void TakeDamagePrefix(HeroController __instance, GameObject go, int damageAmount, HazardType hazardType) {
        if (!On || _events == null) return;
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
            _events.Add(new JObject {
                ["kind"] = "harness", ["name"] = "damage_prevented",
                ["data"] = new JObject {
                    ["amount"] = damageAmount, ["hazardType"] = hazardType.ToString(),
                    ["source"] = go != null ? go.name : null, ["scene"] = GameCommands.CurrentScene()
                }
            });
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
        ["god"] = On, ["invincibility"] = CheatManager.Invincibility.ToString(), ["damagePrevented"] = Prevented,
        ["patchError"] = PatchError
    };
}
