using System.Collections;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Game;
using UnityEngine;

namespace SSMPTestHarness.Ssmp;

/// <summary>Commands that drive SSMP (all fail with ssmp_not_present when SSMP is not installed).</summary>
internal sealed class SsmpCommands {
    private readonly HarnessPlugin _plugin;
    private SsmpBridge Ssmp => _plugin.Ssmp;

    public SsmpCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("ssmp/status", "SSMP presence, connection, scene host flag.", _ => Ssmp.Status());
        d.RegisterSync("ssmp/players", "Remote players known to this client (local player excluded).", _ =>
            new JObject {
                ["connected"] = Ssmp.Present && SafeConnected(),
                ["players"] = Ssmp.Players(),
                ["localScene"] = GameCommands.CurrentScene(),
                ["localPosition"] = HeroController.instance != null
                    ? GameCommands.Vec(HeroController.instance.transform.position)
                    : null
            });
        d.RegisterSync("ssmp/command",
            "Submit a chat line as the local player (e.g. '/tp host'). Args: text. " +
            "Client commands run locally; anything else is sent to the server as chat, where server commands run.",
            req => {
                var text = req.RequireStr("text");
                Ssmp.SubmitChat(text);
                return new JObject { ["submitted"] = text, ["lastEventSeq"] = _plugin.Events.LastSeq };
            });
        d.Register("ssmp/connect",
            "Connect to an SSMP server like the multiplayer menu does. Args: address, port=26960, username, " +
            "transport=Udp, wait=true, skipIfConnected=true, slot? (save slot to load when SSMP asks for one, i.e. server " +
            "without full sync).",
            Connect);
        d.Register("ssmp/host",
            "Host an SSMP server in this game and connect to it. Args: port=26960, username, transport=Udp, " +
            "slot? (when at the main menu: load this save first, as SSMP's host flow does), fullSync? (set SSMP's " +
            "'full synchronisation' mod setting first; entity sync needs it), wait=true, skipIfConnected=true.",
            Host);
        d.RegisterSync("ssmp/disconnect", "Disconnect the SSMP client.", _ => {
            Ssmp.Disconnect();
            return new JObject { ["disconnected"] = true };
        });
    }

    private bool SafeConnected() {
        try {
            return Ssmp.IsConnected();
        } catch (HarnessException) {
            return false;
        }
    }

    private IEnumerator WaitConnected(CommandRequest req) {
        while (!req.Cancelled && !SafeConnected()) yield return null;
    }

    private IEnumerator Connect(CommandRequest req) {
        var address = req.RequireStr("address");
        var port = req.Int("port") ?? 26960;
        var username = req.RequireStr("username");
        var transport = req.Str("transport") ?? "Udp";
        var slot = req.Int("slot");

        if ((req.Bool("skipIfConnected") ?? true) && SafeConnected()) {
            var already = Ssmp.Status();
            already["alreadyConnected"] = true;
            req.Result = already;
            yield break;
        }

        Ssmp.Connect(address, port, username, transport);
        if (!(req.Bool("wait") ?? true)) {
            req.Result = new JObject { ["started"] = true };
            yield break;
        }

        yield return WaitConnected(req);

        // Without full synchronisation SSMP opens the save-slot menu after connecting; pick the slot if given.
        if (slot.HasValue && GameManager.instance != null && GameManager.instance.GameState == GameState.MAIN_MENU) {
            yield return new WaitForSecondsRealtime(0.5f);
            if (GameManager.instance.GameState == GameState.MAIN_MENU) {
                UIManager.instance.UIContinueGame(slot.Value);
            }
        }

        req.Result = Ssmp.Status();
    }

    private IEnumerator Host(CommandRequest req) {
        var port = req.Int("port") ?? 26960;
        var username = req.RequireStr("username");
        var transport = req.Str("transport") ?? "Udp";
        var slot = req.Int("slot");
        var gm = GameManager.instance;

        if ((req.Bool("skipIfConnected") ?? true) && SafeConnected()) {
            var already = Ssmp.Status();
            already["alreadyConnected"] = true;
            req.Result = already;
            yield break;
        }

        if (gm != null && gm.GameState == GameState.MAIN_MENU) {
            if (!slot.HasValue) {
                throw new HarnessException("bad_args", "At the main menu, ssmp/host needs 'slot' (save to host)");
            }

            // SSMP's UI starts the server when the save slot is chosen; mirror that order.
            UIManager.instance.UIContinueGame(slot.Value);
        }

        var fullSync = req.Bool("fullSync");
        if (fullSync.HasValue) Ssmp.SetFullSync(fullSync.Value);

        Ssmp.Host(port, username, transport);
        if (req.Bool("wait") ?? true) {
            yield return WaitConnected(req);
        }

        req.Result = Ssmp.Status();
    }
}
