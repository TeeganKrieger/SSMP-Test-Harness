using System;
using UnityEngine;

namespace SSMPTestRecorder;

/// <summary>
/// The small feedback window at the lower (or upper) edge, and the short "Noted" after it. Only drawing and the text;
/// what is written to the recording is up to the plugin.
/// </summary>
internal sealed class FeedbackWindow {
    public const int MaxLength = 1000;
    private const float DesignHeight = 720f, Width = 760f, Height = 270f;
    private const string FieldName = "ssmp-recorder-feedback";

    public static readonly (string Id, string Label)[] Kinds = {
        ("wrong", "Something is wrong"), ("odd", "Looks odd"), ("difficulty", "Too hard or too easy"), ("idea", "Idea")
    };

    public enum Choice { None, Send, Cancel }

    public bool Open { get; private set; }
    public string Text = "";
    /// <summary>Index into <see cref="Kinds"/>, -1 for none.</summary>
    public int Kind = -1;
    public int Number { get; private set; }
    public DateTime OpenedAt { get; private set; }
    public string Scene { get; private set; } = "";
    /// <summary>What the player chose; taken by the plugin in its Update.</summary>
    public Choice Chosen;

    /// <summary>For our own tests: characters still to be fed to the field as key presses.</summary>
    public string Typing = "";

    private bool _top, _unselect;
    private Vector2 _scroll;
    private int _length;
    private float _notedUntil;
    private Texture2D? _dark, _field, _button, _selected;
    private GUIStyle? _panel, _title, _small, _text, _plain, _picked;

    public void Show(int number, DateTime openedAt, string scene, bool top) {
        Number = number;
        OpenedAt = openedAt;
        Scene = scene;
        _top = top;
        Text = "";
        Kind = -1;
        Chosen = Choice.None;
        _scroll = Vector2.zero;
        _length = 0;
        _notedUntil = 0;
        _unselect = true;
        Typing = "";
        Open = true;
    }

    public void Close() {
        Open = false;
        Chosen = Choice.None;
        Text = "";
    }

    public void Noted() => _notedUntil = Time.realtimeSinceStartup + 2f;

    public bool Drawing => Open || Time.realtimeSinceStartup < _notedUntil;

    private bool _focused;

    public void Draw() {
        if (!Open && _focused) {
            // Or the next F8 would take the closed field for another one that is being typed in
            _focused = false;
            GUIUtility.keyboardControl = 0;
        }

        if (!Drawing) return;
        Styles();
        var matrix = GUI.matrix;
        var depth = GUI.depth;
        try {
            var scale = Mathf.Max(0.5f, Screen.height / DesignHeight);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            GUI.depth = -1000;
            var width = Screen.width / scale;
            var height = Screen.height / scale;
            // At the top it stands to the right: health and silk are at the top left
            if (Open) Panel(_top ? new Rect(width - Width - 12f, 12f, Width, Height) : new Rect((width - Width) / 2f, height - Height - 12f, Width, Height));
            else GUI.Label(new Rect((width - 120f) / 2f, height - 44f, 120f, 32f), "Noted", _panel);
        } finally {
            GUI.matrix = matrix;
            GUI.depth = depth;
        }
    }

    private void Panel(Rect r) {
        _focused = true;
        Keys();
        GUI.Box(r, GUIContent.none, _panel);
        float x = r.x + 16f, w = r.width - 32f;
        GUI.Label(new Rect(x, r.y + 8f, w, 26f), "Feedback", _title);
        GUI.Label(new Rect(x, r.y + 34f, w, 20f), "Saved into your recording. The game goes on while you type.", _small);
        GUI.Label(new Rect(x, r.y + 52f, w, 20f), "Your keyboard and controller do nothing in the game until you close this.", _small);

        var each = (w - 3 * 6f) / 4f;
        for (var i = 0; i < Kinds.Length; i++) {
            if (GUI.Button(new Rect(x + i * (each + 6f), r.y + 78f, each, 28f), $"{i + 1}  {Kinds[i].Label}", Kind == i ? _picked : _plain)) {
                Kind = Kind == i ? -1 : i;
            }
        }

        Field(new Rect(x, r.y + 114f, w, 108f));

        GUI.Label(new Rect(x, r.y + 226f, w - 240f, 36f),
            $"Enter: new line    Ctrl+Enter: send    Esc: cancel\nCtrl+1 to 4: kind (optional)    {Text.Length}/{MaxLength}", _small);
        if (GUI.Button(new Rect(r.xMax - 16f - 226f, r.y + 230f, 108f, 30f), "Cancel", _plain)) Chosen = Choice.Cancel;
        if (GUI.Button(new Rect(r.xMax - 16f - 108f, r.y + 230f, 108f, 30f), "Send", _plain)) Chosen = Choice.Send;
    }

    /// <summary>The window's own keys, taken before the text field sees them.</summary>
    private void Keys() {
        var e = Event.current;
        // Once there is text, the player may select it: with the mouse, Ctrl+A or Shift and a cursor key
        if (Text.Length > 0 && (e.type == EventType.MouseDown || e.type == EventType.KeyDown &&
                ((e.control || e.command) && e.keyCode == KeyCode.A ||
                 e.shift && e.keyCode is >= KeyCode.UpArrow and <= KeyCode.PageDown))) _unselect = false;
        if (e.type != EventType.KeyDown) return;
        var control = (e.control || e.command) && !e.alt; // AltGr is Ctrl+Alt on Windows and types letters
        var enter = e.keyCode is KeyCode.Return or KeyCode.KeypadEnter || e.character is '\n' or '\r';
        if (e.keyCode == KeyCode.Escape) {
            Chosen = Choice.Cancel;
        } else if (control && enter) {
            // Two events arrive for one press: the key and the character
            Chosen = Choice.Send;
        } else if (control && e.keyCode >= KeyCode.Alpha1 && e.keyCode <= KeyCode.Alpha4) {
            var kind = e.keyCode - KeyCode.Alpha1;
            Kind = Kind == kind ? -1 : kind;
        } else if (control && e.keyCode >= KeyCode.Keypad1 && e.keyCode <= KeyCode.Keypad4) {
            var kind = e.keyCode - KeyCode.Keypad1;
            Kind = Kind == kind ? -1 : kind;
        } else if (e.character != '\t' && e.keyCode != KeyCode.Tab) {
            return;
        }

        e.Use();
    }

    private void Field(Rect area) {
        var inner = area.width - 18f;
        var content = Mathf.Max(area.height, _text!.CalcHeight(new GUIContent(Text + "\n"), inner));
        _scroll = GUI.BeginScrollView(area, _scroll, new Rect(0, 0, inner, content));
        GUI.SetNextControlName(FieldName);
        if (Typing.Length > 0 && Event.current.type == EventType.Repaint) {
            // One key press a frame through the real text field, in place of this frame's drawing
            var real = Event.current;
            Event.current = new Event { type = EventType.KeyDown, character = Typing[0] };
            Typing = Typing.Substring(1);
            try {
                Text = GUI.TextArea(new Rect(0, 0, inner, content), Text, MaxLength, _text);
            } finally {
                Event.current = real;
            }
        } else {
            Text = GUI.TextArea(new Rect(0, 0, inner, content), Text, MaxLength, _text);
        }

        Unselect();
        // Keep the line being written in view
        if (Text.Length != _length && Event.current.type == EventType.Repaint &&
            GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is TextEditor editor) {
            _length = Text.Length;
            var y = editor.graphicalCursorPos.y;
            _scroll.y = Mathf.Clamp(_scroll.y, y + 26f - area.height, y);
        }

        GUI.EndScrollView();
        // The field has the keyboard all the time, also after a click elsewhere. Only when it is lost: focusing anew can
        // select the whole text
        if (GUI.GetNameOfFocusedControl() != FieldName) GUI.FocusControl(FieldName);
    }

    /// <summary>
    /// The engine selects the whole text once, when the first text appears in a field that was focused by name: the next
    /// letter would replace it. That one selection is taken back; a selection the player makes is left alone.
    /// </summary>
    private void Unselect() {
        if (!_unselect || Text.Length == 0 ||
            GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is not TextEditor editor) return;
        if (Math.Min(editor.cursorIndex, editor.selectIndex) != 0 || Math.Max(editor.cursorIndex, editor.selectIndex) < Text.Length) return;
        editor.cursorIndex = editor.selectIndex = Text.Length;
        _unselect = false;
    }

    private static Texture2D Colour(float r, float g, float b, float a) {
        var texture = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
        texture.SetPixel(0, 0, new Color(r, g, b, a));
        texture.Apply();
        return texture;
    }

    private void Styles() {
        if (_dark != null && _panel != null) return;
        _dark = Colour(0.05f, 0.05f, 0.07f, 0.92f);
        _field = Colour(0.13f, 0.13f, 0.16f, 1f);
        _button = Colour(0.2f, 0.2f, 0.24f, 1f);
        _selected = Colour(0.75f, 0.75f, 0.8f, 1f);
        var white = new Color(0.93f, 0.93f, 0.93f);
        _panel = new GUIStyle { alignment = TextAnchor.MiddleCenter, fontSize = 18, normal = { background = _dark, textColor = white } };
        _title = new GUIStyle { fontSize = 20, fontStyle = FontStyle.Bold, normal = { textColor = white } };
        _small = new GUIStyle { fontSize = 14, normal = { textColor = new Color(0.7f, 0.7f, 0.72f) } };
        _text = new GUIStyle {
            fontSize = 18, wordWrap = true, richText = false, padding = new RectOffset(8, 8, 6, 6),
            normal = { background = _field, textColor = white }, focused = { background = _field, textColor = white },
            hover = { background = _field, textColor = white }
        };
        _plain = new GUIStyle {
            fontSize = 14, alignment = TextAnchor.MiddleCenter,
            normal = { background = _button, textColor = white }, hover = { background = _field, textColor = Color.white }
        };
        _picked = new GUIStyle(_plain) {
            normal = { background = _selected, textColor = Color.black }, hover = { background = _selected, textColor = Color.black }
        };
    }
}
