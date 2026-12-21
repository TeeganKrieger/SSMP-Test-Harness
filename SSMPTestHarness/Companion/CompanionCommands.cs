using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;

namespace SSMPTestHarness.Companion;

/// <summary>companion/start, companion/stop, companion/status: the AI companion on this instance (see README "AI companion").</summary>
internal sealed class CompanionCommands {
    private readonly CompanionController _c;

    public CompanionCommands(CompanionController controller) {
        _c = controller;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("companion/start",
            "Start the AI companion: this player follows another player, wanders while they are idle and fights enemies and bosses with real inputs. " +
            "Args: player? (username; default the only other player), aggressiveness=0.5 (0..1 or low|medium|high), teleport=true (fallback when stuck / far; " +
            "needs AllowCheats), invulnerable=false (god mode), wander=true, wanderRadius=9, leash? (fight distance from the player; bosses: the arena). " +
            "Refused unless SSMP's multiplayer save folder is active and a session is joined. Defaults come from the Companion config section.",
            req => _c.Start(req.Args));
        d.RegisterSync("companion/stop", "Stop the AI companion and release every input.", _ => _c.Stop("stopped by command"));
        d.RegisterSync("companion/status", "State, target, options and counters (hits, deaths, teleports, stuck recoveries, weak spots) of the AI companion.", _ => _c.Status());
    }
}
