using System;
using System.Collections.Generic;
using System.Linq;
using InControl;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.LowLevel;

namespace SSMPTestRecorder;

/// <summary>
/// While the feedback window is open, keeps the keyboard, the mouse and the controller away from the game and from the
/// multiplayer mod, and gives everything back afterwards. It switches off, for that time only: the game's input system
/// (all actions, also the mod's keys, keyboard and controller), the game's input handler (pause, cutscene skip), the
/// menus' input module, and it empties Unity's own key states before any script reads them. The game is not paused.
/// What was already off is left alone.
/// </summary>
internal sealed class InputHold {
    private readonly List<Behaviour> _off = new();
    private bool _inControl;
    private bool _cursorVisible;
    private CursorLockMode _cursorLock;
    private bool _hooked;

    public bool Active { get; private set; }

    /// <summary>Puts a step before all scripts' Update of each frame; it does nothing while the window is closed.</summary>
    public void Install() {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        var groups = loop.subSystemList;
        for (var i = 0; i < groups.Length; i++) {
            if (groups[i].type != typeof(UnityEngine.PlayerLoop.Update)) continue;
            var systems = groups[i].subSystemList.Where(s => s.type != typeof(InputHold)).ToList();
            systems.Insert(0, new PlayerLoopSystem { type = typeof(InputHold), updateDelegate = EmptyKeys });
            groups[i].subSystemList = systems.ToArray();
            loop.subSystemList = groups;
            PlayerLoop.SetPlayerLoop(loop);
            _hooked = true;
            return;
        }
    }

    private void EmptyKeys() {
        if (Active) Input.ResetInputAxes();
    }

    public void Begin() {
        if (Active) return;
        _cursorVisible = Cursor.visible;
        _cursorLock = Cursor.lockState;
        Active = true;
        Apply();
    }

    /// <summary>Every frame while open: a new scene or the game itself may have switched something on again.</summary>
    public void Apply() {
        if (!Active) return;
        if (!_hooked) Input.ResetInputAxes();
        if (InputManager.Enabled) {
            _inControl = true;
            InputManager.Enabled = false;
        }

        Off(InputHandler.UnsafeInstance);
        var events = EventSystem.current;
        if (events != null) {
            foreach (var module in events.GetComponents<BaseInputModule>()) Off(module);
        }

        ShowCursor();
    }

    public void ShowCursor() {
        if (!Active) return;
        Cursor.visible = true;
        Cursor.lockState = CursorLockMode.None;
    }

    private void Off(Behaviour? behaviour) {
        if (behaviour == null || !behaviour.enabled) return;
        behaviour.enabled = false;
        if (!_off.Contains(behaviour)) _off.Add(behaviour);
    }

    /// <summary>Gives everything back; each step on its own, so that one failure does not keep the others off.</summary>
    public void End(Action<string> failed) {
        if (!Active) return;
        Active = false;
        Try(() => {
            if (_inControl) InputManager.Enabled = true;
            _inControl = false;
        }, failed);
        foreach (var behaviour in _off) {
            Try(() => {
                if (behaviour != null) behaviour.enabled = true;
            }, failed);
        }

        _off.Clear();
        Try(() => {
            Cursor.lockState = _cursorLock;
            Cursor.visible = _cursorVisible;
        }, failed);
    }

    private static void Try(Action action, Action<string> failed) {
        try {
            action();
        } catch (Exception e) {
            failed(e.GetType().Name);
        }
    }
}
