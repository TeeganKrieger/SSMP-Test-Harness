using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// General rule of the boss defeat steps (s29 phantom): once the boss is in its defeat state, nothing may hit it any more. The old dying phase hit a Phantom that already sat in its end state
/// 'Get Control' (defeatState was not configured), and the hits restarted the whole fight. Besides the entity-based end states (Look.Done in DyingPhase / Parry) a step can be told two
/// signals that live outside the boss entity: the defeat flag turning true, and the scene logic FSM (belleater 'Centipede Control' = 'Bell Best Appear'). Either one counts as "defeated" for
/// every hitting step (parry, dying phase, partner dying phases).
/// </summary>
public static class DefeatGuard {
    /// <summary>The flag went from not-true (first look) to true. A flag that was already true at the first look is no signal (it is left over from an earlier kill or the save).</summary>
    public sealed class FlagWatch {
        private bool? _first;
        public bool Update(bool? now) {
            if (now == null) return false;
            _first ??= now.Value;
            return _first == false && now.Value;
        }
    }

    /// <summary>"Control=Disappear"-style end check on fsm/list rows: some row whose path matches (regex) is in the state.</summary>
    public static bool FsmRowsInState(JsonArray? fsms, string state) =>
        fsms != null && fsms.OfType<JsonObject>().Any(f => (string?) f["activeState"] == state);

    /// <summary>Exact object name selection for fsm/list `match` (regex over the object path): the LAST path segment equals the name ('Silk Boss' must not select 'Silk Boss WebStrand (7)').</summary>
    public static string ExactNameMatch(string name) => "(^|/)" + System.Text.RegularExpressions.Regex.Escape(name).Replace("\\ ", " ") + "$";

    /// <summary>Builds the optional "already defeated" probe for a step: defeat flag on <paramref name="inst"/> and/or the scene end FSM. Null when neither is configured.</summary>
    public static Func<Task<bool>>? Build(IHarnessBackend b, string inst, string? flag, string? endFsmMatch, string? endFsmState) {
        flag = Clean(flag); endFsmMatch = Clean(endFsmMatch); endFsmState = Clean(endFsmState);
        if (flag == null && (endFsmMatch == null || endFsmState == null)) return null;
        var watch = new FlagWatch();
        return async () => {
            try {
                if (flag != null) {
                    var r = await Hx.Call(b, inst, "playerdata/get", new JsonObject { ["names"] = new JsonArray(flag) }, 20000);
                    if (watch.Update(r["result"]?["values"]?[flag] is JsonValue v && v.TryGetValue<bool>(out var bv) ? bv : null)) return true;
                }

                if (endFsmMatch != null && endFsmState != null) {
                    var r = await Hx.Call(b, inst, "fsm/list", new JsonObject { ["match"] = endFsmMatch, ["includeInactive"] = false }, 20000);
                    if (FsmRowsInState(r["result"]?["fsms"] as JsonArray, endFsmState)) return true;
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) { }

            return false;
        };
    }

    private static string? Clean(string? s) => string.IsNullOrEmpty(s) || s == "__none__" ? null : s;
}
