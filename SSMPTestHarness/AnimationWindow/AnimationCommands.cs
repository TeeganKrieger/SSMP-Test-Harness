// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;

namespace SSMPTestHarness.AnimationWindow;

/// <summary>The window's doings as harness commands.</summary>
internal static class AnimationCommands {
    public static void Register(AnimationPanel panel, CommandDispatcher d) {
        d.RegisterSync("animation/window",
            "Open or close the animation window (as F8). Args: open (bool; omit to toggle).",
            req => {
                if (req.Bool("open") != panel.Open) panel.Toggle();
                return panel.Status();
            });
        d.RegisterSync("animation/status", "What the animation window shows now.", _ => panel.Status());
        d.RegisterSync("animation/play", "Play one clip of Hornet. Args: name (a clip's name or library/clip key).",
            req => Said(panel, "play", req.RequireStr("name")));
        d.RegisterSync("animation/stop", "Stop what is played; she is given back.", _ => Said(panel, "stop"));
        d.RegisterSync("animation/sequence",
            "The window's sequence. Args: action=play|stop|copy|clear|add, line (for add, as a copied line).",
            req => Said(panel, "sequence", req.RequireStr("action"), req.Str("line")));
    }

    private static JObject Said(AnimationPanel panel, params string?[] words) {
        var arguments = new List<string>();
        foreach (var word in words) {
            if (word != null) arguments.Add(word);
        }

        var said = new JArray();
        panel.Command(arguments.ToArray(), line => said.Add(line));
        var status = panel.Status();
        status["said"] = said;
        return status;
    }
}
