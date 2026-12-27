// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using InControl;

namespace SSMPTestHarness.AnimationWindow;

/// <summary>
/// Keeps what is typed or clicked in the window away from the game and from the mod's keys (as its chat): both read
/// InControl actions, so those are switched off meanwhile.
/// </summary>
internal sealed class KeyboardBlock {
    private readonly List<PlayerAction> _muted = [];
    private readonly bool _mouseOnly;

    public KeyboardBlock(bool mouseOnly) => _mouseOnly = mouseOnly;

    public bool Active => _muted.Count > 0;

    /// <summary>The action sets of everybody: the game's, the menus', the mod's.</summary>
    private static IEnumerable<PlayerAction> Actions() {
        var sets = typeof(InputManager).GetField("playerActionSets", BindingFlags.NonPublic | BindingFlags.Static)
                                      ?.GetValue(null) as IEnumerable<PlayerActionSet>;
        if (sets != null) return sets.SelectMany(s => s.Actions);

        return InputHandler.Instance == null ? [] : InputHandler.Instance.inputActions.Actions;
    }

    public void Mute() {
        foreach (var action in Actions()) {
            if (!action.Enabled ||
                _mouseOnly && action.Bindings.All(b => b.BindingSourceType != BindingSourceType.MouseBindingSource)) {
                continue;
            }

            action.Enabled = false;
            _muted.Add(action);
        }
    }

    public void Unmute() {
        foreach (var action in _muted) action.Enabled = true;
        _muted.Clear();
    }
}
