using System.Collections;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// cutscene/skip: skips cutscenes through the game's own path instead of pressing buttons.
/// From the game (build 1.1.33404): InputHandler.CutsceneInput, on any key while gameState is CUTSCENE, looks at
/// InputHandler.SkipMode: SKIP_INSTANT → GameManager.SkipCutscene(); SKIP_PROMPT → first key shows the "skip"
/// prompt, a second key ≥ 0.3 s later calls GameManager.SkipCutscene(); NOT_SKIPPABLE_DUE_TO_LOADING → "loading"
/// prompt; NOT_SKIPPABLE → nothing. GameManager.SkipCutscene runs the first registered ISkippable's Skip() (e.g.
/// OpeningSequence.Skip: skips the current part of its chain; the next part becomes skippable once its skip charge
/// timer and level loading allow, which OpeningSequence reports through SkipMode), else sends the
/// CustomCutsceneSkip event (PlayMaker cutscenes). So: whenever SkipMode allows skipping and no skip is running
/// (InputHandler.skippingCutscene), call GameManager.SkipCutscene() like the second key press would; repeat until
/// the game leaves CUTSCENE.
/// </summary>
internal sealed class CutsceneCommands {
    public void Register(CommandDispatcher d) {
        d.Register("cutscene/skip",
            "Skip cutscenes via the game's own path (GameManager.SkipCutscene when InputHandler.SkipMode is SKIP_PROMPT or " +
            "SKIP_INSTANT), repeatedly, until gameState leaves CUTSCENE (or untilDone=false: one skip). Args: untilDone=true " +
            "(set the call's timeoutMs, e.g. 90000). Returns skips, modes seen, final scene/gameState.",
            Skip);
    }

    private static IEnumerator Skip(CommandRequest req) {
        var untilDone = req.Bool("untilDone") ?? true;
        var deadline = req.StartedRealtime + Mathf.Max(1f, req.TimeoutSeconds - 0.5f);
        var start = Time.realtimeSinceStartup;
        var skips = 0;
        var modes = new JObject();
        var lastSkip = -10f;
        var sawCutscene = false;
        while (!req.Cancelled && Time.realtimeSinceStartup < deadline) {
            var gm = GameManager.UnsafeInstance;
            var ih = gm != null ? gm.inputHandler : null;
            if (gm == null || ih == null) {
                yield return null;
                continue;
            }

            if (gm.GameState != GameState.CUTSCENE) {
                // Between parts the state can flicker; give it a moment once we skipped something.
                if (!sawCutscene || Time.realtimeSinceStartup - lastSkip > 2f || !untilDone) break;
                yield return null;
                continue;
            }

            sawCutscene = true;
            var mode = ih.SkipMode.ToString();
            modes[mode] = ((int?) modes[mode] ?? 0) + 1;
            if (ih.SkipMode is SkipPromptMode.SKIP_PROMPT or SkipPromptMode.SKIP_INSTANT && !ih.skippingCutscene &&
                Time.realtimeSinceStartup - lastSkip > 0.35f) {
                ih.skippingCutscene = true; // what InputHandler.CutsceneInput sets before skipping
                gm.SkipCutscene();
                skips++;
                lastSkip = Time.realtimeSinceStartup;
                if (!untilDone) {
                    yield return null;
                    break;
                }
            }

            yield return null;
        }

        var g = GameManager.UnsafeInstance;
        req.Result = new JObject {
            ["skips"] = skips,
            ["sawCutscene"] = sawCutscene,
            ["skipModeFrames"] = modes,
            ["gameState"] = g != null ? g.GameState.ToString() : null,
            ["scene"] = GameCommands.CurrentScene(),
            ["waitedMs"] = (int) ((Time.realtimeSinceStartup - start) * 1000),
            ["stillInCutscene"] = g != null && g.GameState == GameState.CUTSCENE
        };
    }
}
