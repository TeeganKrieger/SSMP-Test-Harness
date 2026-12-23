using System;
using System.Collections;
using System.Diagnostics;
using BepInEx.Logging;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Core;

/// <summary>Releases the game's single-instance mutex at start (and once more 5 s later if it was not there yet) and keeps what happened for the event.</summary>
internal static class SingleInstanceLock {
    public static JObject Release(ManualLogSource log, int attempt) {
        var r = SingleInstance.Close();
        var data = new JObject {
            ["found"] = r.Found, ["closed"] = r.Closed, ["name"] = r.Name, ["mutants"] = new JArray(r.Mutants), ["error"] = r.Error,
            ["attempt"] = attempt, ["secondsAfterStart"] = SecondsAfterStart()
        };
        log.LogInfo("single_instance_lock: " + data.ToString(Newtonsoft.Json.Formatting.None));
        return data;
    }

    private static double? SecondsAfterStart() {
        try {
            return Math.Round((DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds, 1);
        } catch {
            return null;
        }
    }

    public static IEnumerator Again(ManualLogSource log, Action<JObject> done) {
        yield return new WaitForSecondsRealtime(5f);
        done(Release(log, 2));
    }
}
