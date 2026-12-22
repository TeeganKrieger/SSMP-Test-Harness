using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;
using GM = GameManager;

namespace SSMPTestHarness.Game;

/// <summary>
/// The check in front of every harness path that loads a scene or leaves for the menu (see <see cref="TransitionGuardPolicy"/>). Everything runs on the main thread:
/// when <see cref="Wait"/> returns, the caller starts its load in the same frame.
/// </summary>
internal static class TransitionGuard {
    public static (string Code, string Why)? Check(bool includeTransition = true) {
        var gm = GM.UnsafeInstance;
        var cs = HeroController.UnsafeInstance?.cState;
        return TransitionGuardPolicy.Blocked(cs?.dead == true, cs?.hazardDeath == true, cs?.hazardRespawning == true,
            gm != null && gm.RespawningHero, gm != null && gm.IsInSceneTransition, includeTransition);
    }

    /// <summary>
    /// Waits (at most <see cref="TransitionGuardPolicy.TimeoutSeconds"/>) until a load may start, then returns; on timeout or a cancelled request it throws, so nothing
    /// is loaded. <paramref name="proceedOnTimeout"/>: for the rescue tools (force-menu, disconnect, /unstick), which must still work on a game that is already hung.
    /// </summary>
    public static IEnumerator Wait(CommandRequest req, bool includeTransition = true, bool proceedOnTimeout = false) {
        var end = Time.realtimeSinceStartup + TransitionGuardPolicy.TimeoutSeconds;
        while (Check(includeTransition) is { } blocked) {
            if (req.Cancelled) throw new HarnessException(blocked.Code, $"{req.Command}: not started, {blocked.Why}");
            if (Time.realtimeSinceStartup >= end) {
                if (proceedOnTimeout) {
                    Debug.LogWarning($"[SSMP-Test-Harness] {req.Command}: {blocked.Why} for {TransitionGuardPolicy.TimeoutSeconds:0} s: going on (rescue tool)");
                    yield break;
                }

                throw new HarnessException(blocked.Code, $"{req.Command}: not started, {blocked.Why} after waiting {TransitionGuardPolicy.TimeoutSeconds:0} s",
                    new JObject { ["scene"] = GameCommands.CurrentScene(), ["hero"] = GameCommands.HeroStatus() });
            }

            yield return null;
        }
    }
}
