// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System;
using System.Collections.Generic;
using System.Linq;
using InControl;
using UnityEngine;
using Newtonsoft.Json.Linq;

namespace SSMPTestHarness.AnimationWindow;

/// <summary>
/// The animation window (F8) at the left edge: every clip of Hornet to play and to name, what she plays
/// now, and a sequence of clips and effects to try an idea out.
/// </summary>
internal partial class AnimationPanel : MonoBehaviour {
    private const float Width = 390f, Height = 720f, RowHeight = 20f, ListHeight = 190f;
    private const KeyCode Key = KeyCode.F8;
    private const string SearchName = "harness-anim-search";

    private static readonly string[] Tabs = ["Clips", "Sequence", "Played now"];

    /// <summary>The search field has the keyboard: nothing typed is for the game or for other keys.</summary>
    private static bool Typing { get; set; }

    public AnimationPlayer Player = null!;

    private AnimationStore? _store;
    private List<SequenceStep> _sequence = [];
    private readonly List<(string Name, string Source, float At, float Seconds)> _history = [];
    private readonly List<Action> _pending = [];
    private readonly KeyboardBlock _mutedMouse = new(true), _mutedKeys = new(false);

    private IReadOnlyList<AnimationEntry> _all = [];
    private List<AnimationEntry> _shown = [];
    private string _search = "", _group = "all", _filtered = "";
    private AnimationEntry? _picked;
    private Vector2 _scroll, _sequenceScroll;
    private bool _small, _wasVisible, _scrollToPicked;
    private float _storeAt;
    private int _tab;

    public bool Open { get; private set; }

    public JObject Status() => new() {
        ["open"] = Open, ["clip"] = Player.Busy ? Player.Entry?.Key : null, ["holding"] = Player.Holding,
        ["step"] = Player.Step, ["steps"] = _sequence.Count, ["message"] = Player.Said
    };

    public void Toggle() {
        Open = !Open;
        if (Open) {
            EnsureStore();
            // Opening always gives the whole window
            _small = false;
            _wasVisible = Cursor.visible;
        } else {
            Close();
        }
    }

    private void EnsureStore() {
        if (_store != null) return;

        _store = AnimationStore.Load();
        _sequence = _store.Sequence.Select(SequenceStep.Parse).OfType<SequenceStep>().ToList();
    }

    private void Close() {
        Player.Release("closed");
        if (_storeAt > 0f) WriteStore();
        Cursor.visible = _wasVisible;
        Typing = false;
        _mutedMouse.Unmute();
        _mutedKeys.Unmute();
    }

    private static float Scale => Mathf.Max(0.5f, Screen.height / Height);

    private Rect Window => new(8f, 8f, _small ? 260f : Width, _small ? 390f : Height - 16f);

    private void OnDestroy() {
        if (Player != null && Open) Close();
        else Player?.Release("closed");
    }

    private void LateUpdate() {
        try {
            if (Input.GetKeyDown(Key)) Toggle();
            Watch();
            foreach (var action in _pending.ToList()) action();
            _pending.Clear();
            if (_storeAt > 0f && Time.unscaledTime >= _storeAt) WriteStore();
            Player.Tick();
            if (!Open) return;

            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
            var mouse = Input.mousePosition;
            var over = Window.Contains(new Vector2(mouse.x, Screen.height - mouse.y) / Scale);
            if (!over) _mutedMouse.Unmute();
            else if (!_mutedMouse.Active) _mutedMouse.Mute();

            if (Typing) {
                // Each frame: the mouse leaving the window gives some back
                _mutedKeys.Mute();
            } else if (_mutedKeys.Active && !Input.anyKey) {
                // Only once the key that left the field is up, or the game would take it
                _mutedKeys.Unmute();
            }

            _all = AnimationCatalog.All(HeroController.SilentInstance);
            Filter();
        } catch (Exception e) {
            Debug.LogError($"The animation window failed:\n{e}");
            _pending.Clear();
            if (Open) Toggle();
        }
    }

    /// <summary>Note what she plays in normal play.</summary>
    private void Watch() {
        var hero = HeroController.SilentInstance;
        if (hero == null || Player.Holding) return;

        var animator = hero.GetComponent<tk2dSpriteAnimator>();
        var clip = animator == null ? null : animator.CurrentClip;
        if (clip == null || clip == Player.Own || _history.Count > 0 && _history[0].Name == clip.name) return;

        if (_history.Count > 0) {
            var last = _history[0];
            _history[0] = (last.Name, last.Source, last.At, Time.unscaledTime - last.At);
        }

        var entry = AnimationCatalog.All(hero).FirstOrDefault(e => e.Clip == clip);
        _history.Insert(0, (clip.name, entry?.Source ?? "", Time.unscaledTime, -1f));
        if (_history.Count > 13) _history.RemoveAt(13);
    }

    private void Filter() {
        var key = $"{_search}|{_group}|{_all.Count}|{_store!.Favorites.Count}";
        if (key == _filtered) return;

        _filtered = key;
        var words = _search.Split([' '], StringSplitOptions.RemoveEmptyEntries);
        _shown = _all.Where(e => _group == "all" ||
                                 (_group == "favorites" ? _store.Favorites.Contains(e.Key) : e.Groups.Contains(_group)))
                     .Where(e => words.All(w =>
                         $"{e.Name} {e.Source} {e.Crest}".IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))
                     .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                     .ToList();
    }

    private AnimationEntry? Find(string key) => _all.FirstOrDefault(e => e.Key == key);

    private void Do(Action action) => _pending.Add(action);

    private void Pick(AnimationEntry entry) {
        _picked = entry;
        Player.Play(entry);
    }

    private void Choose(int step) {
        if (_shown.Count == 0) return;

        var index = _picked == null ? -1 : _shown.IndexOf(_picked);
        Pick(_shown[index < 0 ? 0 : Mathf.Clamp(index + step, 0, _shown.Count - 1)]);
        _scrollToPicked = true;
    }

    /// <summary>Written a moment later: a dragged slider changes it every frame.</summary>
    private void Store() => _storeAt = Time.unscaledTime + 0.6f;

    private void WriteStore() {
        _storeAt = 0f;
        _store!.Sequence = _sequence.Select(s => s.ToString()).ToList();
        _store.Save();
    }

    private void OnGUI() {
        if (!Open || _store == null) return;

        var before = GUI.matrix;
        try {
            GUI.matrix = Matrix4x4.Scale(new Vector3(Scale, Scale, 1f));
            var window = Window;
            Keys(window);
            GUI.Box(window, GUIContent.none);
            GUI.Box(window, "Animations (F8 closes)");
            GUILayout.BeginArea(new Rect(window.x + 8f, window.y + 24f, window.width - 16f, window.height - 30f));
            if (_small) Now(false);
            else Contents();
            GUILayout.EndArea();
        } catch (ArgumentException) {
            // The layout changed between two passes of the same frame
        } catch (Exception e) {
            Debug.LogWarning($"The animation window could not be drawn: {e.Message}");
        } finally {
            GUI.matrix = before;
        }
    }

    /// <summary>The keyboard of the search field and of the list, before a field takes the keys.</summary>
    private void Keys(Rect window) {
        var current = Event.current;
        if (current.type == EventType.MouseDown && !window.Contains(current.mousePosition)) GUI.FocusControl(null);
        if (current.type != EventType.KeyDown || !Typing) return;

        switch (current.keyCode) {
            case KeyCode.UpArrow:
                Do(() => Choose(-1));
                break;
            case KeyCode.DownArrow:
                Do(() => Choose(1));
                break;
            case KeyCode.Return or KeyCode.KeypadEnter:
                Do(() => {
                    if (_picked != null) Player.Play(_picked);
                });
                break;
            case KeyCode.Escape:
                GUI.FocusControl(null);
                break;
            default:
                return;
        }

        current.Use();
    }

    private void Contents() {
        var tab = GUILayout.Toolbar(_tab, Tabs);
        if (tab != _tab) Do(() => _tab = tab);
        if (_tab == 0) Clips();
        else if (_tab == 1) Sequence();
        else Now(true);

        // Which field has the keyboard is known once all are drawn
        if (Event.current.type == EventType.Repaint) Typing = GUI.GetNameOfFocusedControl() == SearchName;

        GUILayout.FlexibleSpace();
        GUILayout.Label(Player.Said.Length > 0 ? Player.Said :
            Player.Holding ? "She is held. Stop lets her go." : "");
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Stop")) Do(() => Player.Release("stopped"));
        if (GUILayout.Button("Turn left")) Do(() => Player.Turn(false));
        if (GUILayout.Button("Turn right")) Do(() => Player.Turn(true));
        if (GUILayout.Button("Only names")) {
            Do(() => {
                Player.Release("small");
                _small = true;
                Typing = false;
            });
        }

        GUILayout.EndHorizontal();
    }

    private void Clips() {
        GUILayout.BeginHorizontal();
        GUILayout.Label("Search", GUILayout.Width(50f));
        GUI.SetNextControlName(SearchName);
        var search = GUILayout.TextField(_search);
        if (search != _search) Do(() => _search = search);
        GUILayout.EndHorizontal();

        var groups = AnimationCatalog.Groups.Concat(
            _all.Where(e => e.Crest.Length > 0).Select(e => "crest " + e.Crest).Distinct()
        ).ToArray();
        var group = GUILayout.SelectionGrid(Array.IndexOf(groups, _group), groups, 3);
        if (group >= 0 && groups[group] != _group) Do(() => _group = groups[group]);

        List();

        if (_picked is not { } entry) {
            GUILayout.Label($"{_shown.Count} clips. Click one to play it.");
        } else {
            Details(entry);
        }

        GUILayout.BeginHorizontal();
        var mode = (PlayMode) GUILayout.Toolbar((int) Player.Mode, ["Once", "Loop", "Hold last"]);
        if (mode != Player.Mode) Player.Mode = mode;
        Player.Float = GUILayout.Toggle(Player.Float, "Float", GUILayout.Width(60f));
        GUILayout.EndHorizontal();
        Player.Speed = Slider("Speed", Player.Speed, 0.1f, 2f);

        GUILayout.BeginHorizontal();
        if (GUILayout.Button(Player.Paused ? "Go on" : "Pause")) Do(() => Player.Paused = !Player.Paused);
        if (GUILayout.Button("< frame")) Do(() => Player.Seek(Player.Frame - 1));
        if (GUILayout.Button("frame >")) Do(() => Player.Seek(Player.Frame + 1));
        GUILayout.EndHorizontal();
        if (_picked is { } shown && Player.Entry == shown && Player.Busy) {
            var frame = Mathf.RoundToInt(Slider("Frame", Player.Frame, 0f, shown.Clip.frames.Length - 1));
            if (frame != Player.Frame) Do(() => Player.Seek(frame));
        }

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Copy name") && _picked != null) GUIUtility.systemCopyBuffer = _picked.Name;
        if (GUILayout.Button("Copy all names")) {
            GUIUtility.systemCopyBuffer = string.Join("\n", _shown.Select(e =>
                $"{e.Source}\t{e.Name}\t{e.Clip.frames.Length} frames\t{e.Clip.fps:0.##} fps"));
        }

        if (GUILayout.Button("Add to sequence") && _picked != null) {
            var added = _picked;
            Do(() => {
                _sequence.Add(new SequenceStep {
                    Key = added.Key, From = 0, To = added.Clip.frames.Length - 1, Speed = 1f, Seconds = 0f
                });
                Store();
            });
        }

        GUILayout.EndHorizontal();
    }

    /// <summary>Only the rows that are seen are drawn: there are hundreds.</summary>
    private void List() {
        var area = GUILayoutUtility.GetRect(Width - 20f, ListHeight);
        var content = new Rect(0f, 0f, area.width - 18f, _shown.Count * RowHeight);
        if (_scrollToPicked && _picked != null && Event.current.type == EventType.Layout) {
            _scrollToPicked = false;
            var at = _shown.IndexOf(_picked) * RowHeight;
            _scroll.y = Mathf.Clamp(_scroll.y, at - ListHeight + RowHeight, at);
        }

        _scroll = GUI.BeginScrollView(area, _scroll, content);
        var first = Mathf.Max(0, (int) (_scroll.y / RowHeight));
        var last = Mathf.Min(_shown.Count, first + (int) (ListHeight / RowHeight) + 2);
        for (var i = first; i < last; i++) {
            var entry = _shown[i];
            var starred = _store!.Favorites.Contains(entry.Key);
            if (GUI.Button(new Rect(0f, i * RowHeight, 24f, RowHeight), starred ? "★" : "☆")) {
                Do(() => {
                    if (!_store.Favorites.Remove(entry.Key)) _store.Favorites.Add(entry.Key);
                    _store.Save();
                });
            }

            var label = entry.Effect != null ? $"{entry.Name}  [{entry.Source}]"
                : entry.Crest.Length > 0 ? $"{entry.Name}  ({entry.Crest})" : entry.Name;
            if (GUI.Button(
                    new Rect(26f, i * RowHeight, content.width - 26f, RowHeight),
                    entry == _picked ? $"> {label}" : label
                )) {
                Do(() => Pick(entry));
            }
        }

        GUI.EndScrollView();
    }

    private void Details(AnimationEntry entry) {
        var clip = entry.Clip;
        var big = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, wordWrap = true };
        GUILayout.Label(entry.Name, big);
        GUILayout.Label($"{(entry.Effect != null ? "effect of" : "library")}: {entry.Source}");
        GUILayout.Label(
            $"{clip.frames.Length} frames, {clip.fps:0.##} fps, {clip.frames.Length / Mathf.Max(0.01f, clip.fps):0.00} s, " +
            $"{clip.wrapMode}{(Player.Entry == entry && Player.Busy ? $", frame {Player.Frame}" : "")}"
        );
        var events = Enumerable.Range(0, clip.frames.Length).Where(i => clip.frames[i].triggerEvent)
                               .Select(i => {
                                   var f = clip.frames[i];
                                   return $"{i}: \"{f.eventInfo}\" {f.eventInt} {f.eventFloat:0.##}";
                               }).ToList();
        GUILayout.Label(events.Count == 0
            ? "No events."
            : $"Events (not run here) at frame: {string.Join("; ", events.Take(4))}");
    }

    private void Sequence() {
        var total = _sequence.Sum(s => AnimationPlayer.Length(s, Find(s.Key)));
        GUILayout.Label($"{_sequence.Count} steps, {total:0.00} s");
        _sequenceScroll = GUILayout.BeginScrollView(_sequenceScroll, GUILayout.Height(355f));
        for (var i = 0; i < _sequence.Count; i++) {
            var step = _sequence[i];
            var index = i;
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{(Player.Step == i ? "> " : "")}{i + 1}. {step.Label}");
            if (GUILayout.Button("up", GUILayout.Width(34f)) && index > 0) Do(() => Move(index, -1));
            if (GUILayout.Button("down", GUILayout.Width(44f)) && index < _sequence.Count - 1) {
                Do(() => Move(index, 1));
            }

            if (GUILayout.Button("x", GUILayout.Width(22f))) {
                Do(() => {
                    Player.Release("changed");
                    _sequence.RemoveAt(index);
                    Store();
                });
            }

            GUILayout.EndHorizontal();
            var was = step.ToString();
            if (step.Kind == SequenceKind.Clip) {
                var last = (Find(step.Key)?.Clip.frames.Length ?? 1) - 1;
                step.Speed = Slider("Speed", step.Speed, 0.1f, 2f);
                step.From = Mathf.RoundToInt(Slider("From", step.From, 0f, last));
                step.To = Mathf.RoundToInt(Slider("To", step.To, step.From, last));
                step.Seconds = Slider("Hold s", step.Seconds, 0f, 3f);
            } else {
                step.Seconds = Slider("Seconds", step.Seconds, 0.05f, 3f);
            }

            if (step.ToString() != was) Do(Store);
            GUILayout.EndVertical();
        }

        GUILayout.EndScrollView();

        var add = GUILayout.SelectionGrid(-1, [
            "+ Wait", "+ Black fade out", "+ Black fade in", "+ Cocoon breaks", "+ Shadow glows", "+ Threads fly to her"
        ], 2);
        if (add >= 0) {
            Do(() => {
                _sequence.Add(SequenceStep.Special(SequenceKind.Wait + add));
                Store();
            });
        }

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Play all")) Do(() => Player.PlaySequence(_sequence.ToList(), Find));
        Player.LoopSequence = GUILayout.Toggle(Player.LoopSequence, "Loop", GUILayout.Width(55f));
        if (GUILayout.Button("Copy sequence")) Do(() => GUIUtility.systemCopyBuffer = SequenceText());

        if (GUILayout.Button("Paste")) {
            var text = GUIUtility.systemCopyBuffer;
            Do(() => Paste(text));
        }

        GUILayout.EndHorizontal();
    }

    private void Move(int index, int by) {
        Player.Release("changed");
        (_sequence[index], _sequence[index + by]) = (_sequence[index + by], _sequence[index]);
        Store();
    }

    /// <summary>What she plays in play: the current clip and the last ones, a click picks one in the list.</summary>
    private void Now(bool full) {
        // At the top, where a long history cannot push it out
        if (!full && GUILayout.Button("Whole window")) Do(() => _small = false);
        if (_history.Count == 0) GUILayout.Label("Nothing seen yet.");
        for (var i = 0; i < _history.Count; i++) {
            var (name, source, at, seconds) = _history[i];
            var lasted = seconds < 0f ? Time.unscaledTime - at : seconds;
            var text = i == 0 ? $"NOW  {name}  {lasted:0.0} s" : $"{Time.unscaledTime - at:0} s ago  {name}  {lasted:0.00} s";
            if (GUILayout.Button(text)) {
                Do(() => {
                    _small = false;
                    _tab = 0;
                    _group = "all";
                    _search = "";
                    _picked = _all.FirstOrDefault(e => e.Name == name && (source.Length == 0 || e.Source == source));
                    _scrollToPicked = true;
                });
            }
        }
    }

    private static float Slider(string name, float value, float least, float most) {
        GUILayout.BeginHorizontal();
        GUILayout.Label($"{name} {value:0.##}", GUILayout.Width(90f));
        value = GUILayout.HorizontalSlider(value, least, most);
        GUILayout.EndHorizontal();
        return value;
    }
}
