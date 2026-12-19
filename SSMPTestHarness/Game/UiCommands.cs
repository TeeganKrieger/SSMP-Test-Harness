using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SSMPTestHarness.Game;

/// <summary>
/// Generic UI access by text: lists visible clickable UI elements (UnityEngine.UI Selectables, e.g. Buttons and the
/// game's MenuButtons, plus anything with an EventTrigger that reacts to clicks, which is how SSMP's own
/// ButtonComponent and its main menu "Start Multiplayer" button are built) and clicks them by text.
/// </summary>
internal sealed class UiCommands {
    private static readonly Regex RichText = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    private sealed class Element {
        public GameObject Go = null!;
        public string Text = "";
        public string Kind = "";
        public bool Interactable;
        public bool Visible;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("ui/list",
            "List clickable UI elements with their text. Args: all=false (include hidden/non-interactable), " +
            "filter? (case-insensitive substring).",
            req => {
                var all = req.Bool("all") ?? false;
                var filter = req.Str("filter");
                var list = Collect(all);
                if (!string.IsNullOrEmpty(filter)) list = list.Where(e => Contains(e.Text, filter!)).ToList();
                var arr = new JArray();
                for (var i = 0; i < list.Count; i++) arr.Add(Describe(list[i], i));
                return new JObject { ["count"] = list.Count, ["elements"] = arr };
            });
        d.RegisterSync("ui/click",
            "Click a visible interactable UI element by its text. Args: text, exact=false (whole text, " +
            "case-insensitive; otherwise substring), index? (pick among several matches, 0-based). Sends pointer " +
            "enter/down/up/click/exit like a mouse click; falls back to Button.onClick / submit.",
            req => {
                var text = req.Str("text");
                var exact = req.Bool("exact") ?? false;
                var index = req.Int("index");
                var list = Collect(false);
                List<Element> matches;
                if (string.IsNullOrEmpty(text)) {
                    if (!index.HasValue) throw new HarnessException("bad_args", "ui/click needs 'text' (or 'index' into ui/list)");
                    matches = list;
                } else {
                    matches = list.Where(e => exact ? Equal(e.Text, text!) : Contains(e.Text, text!)).ToList();
                    // A whole-text match wins over substring matches ("Host" vs "Host settings").
                    if (!exact && !index.HasValue && matches.Count > 1) {
                        var whole = matches.Where(e => Equal(e.Text, text!)).ToList();
                        if (whole.Count == 1) matches = whole;
                    }
                }

                if (matches.Count == 0) {
                    throw new HarnessException("not_found", $"No visible interactable UI element matches '{text}'",
                        Candidates(list));
                }

                Element target;
                if (index.HasValue) {
                    if (index.Value < 0 || index.Value >= matches.Count) {
                        throw new HarnessException("not_found",
                            $"index {index.Value} out of range ({matches.Count} match(es))", Candidates(matches));
                    }

                    target = matches[index.Value];
                } else if (matches.Count > 1) {
                    throw new HarnessException("ambiguous",
                        $"{matches.Count} UI elements match '{text}'; pass exact=true or index", Candidates(matches));
                } else {
                    target = matches[0];
                }

                var how = Click(target.Go);
                var result = Describe(target, index ?? 0);
                result.Remove("index");
                result["clickedVia"] = how;
                return result;
            });
    }

    private static JObject Candidates(List<Element> list) => new() {
        ["candidates"] = new JArray(list.Take(50).Select((e, i) => (JToken) new JObject {
            ["index"] = i, ["text"] = e.Text, ["path"] = PathOf(e.Go)
        }))
    };

    private static JObject Describe(Element e, int index) {
        var o = new JObject {
            ["index"] = index,
            ["text"] = e.Text,
            ["kind"] = e.Kind,
            ["path"] = PathOf(e.Go)
        };
        if (!e.Interactable) o["interactable"] = false;
        if (!e.Visible) o["visible"] = false;
        if (e.Go.transform is RectTransform rt) {
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            var canvas = e.Go.GetComponentInParent<Canvas>();
            var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
            var center = RectTransformUtility.WorldToScreenPoint(cam, (corners[0] + corners[2]) / 2f);
            o["screen"] = new JArray(Mathf.RoundToInt(center.x), Mathf.RoundToInt(center.y));
        }

        return o;
    }

    private static List<Element> Collect(bool includeHidden) {
        var seen = new HashSet<GameObject>();
        var result = new List<Element>();

        foreach (var sel in UnityEngine.Object.FindObjectsByType<Selectable>(FindObjectsSortMode.None)) {
            if (sel == null || !sel.isActiveAndEnabled || !seen.Add(sel.gameObject)) continue;
            // Input fields, sliders and scrollbars are not "clickable by text" in a useful way.
            if (sel is InputField or Slider or Scrollbar) continue;
            Add(result, sel.gameObject, sel.GetType().Name, sel.IsInteractable(), includeHidden);
        }

        foreach (var trigger in UnityEngine.Object.FindObjectsByType<EventTrigger>(FindObjectsSortMode.None)) {
            if (trigger == null || !trigger.isActiveAndEnabled || seen.Contains(trigger.gameObject)) continue;
            var clickable = trigger.triggers.Any(t => t.eventID is EventTriggerType.PointerClick
                or EventTriggerType.PointerUp or EventTriggerType.Submit);
            if (!clickable) continue;
            seen.Add(trigger.gameObject);
            Add(result, trigger.gameObject, "EventTrigger", true, includeHidden);
        }

        // Stable order: top of the screen first, then left to right.
        return result.OrderByDescending(e => ScreenY(e.Go)).ThenBy(e => ScreenX(e.Go)).ToList();
    }

    private static void Add(List<Element> result, GameObject go, string kind, bool interactable, bool includeHidden) {
        var visible = IsVisible(go, ref interactable);
        var text = TextOf(go);
        if (!includeHidden && (!visible || !interactable || text.Length == 0)) return;
        result.Add(new Element { Go = go, Text = text, Kind = kind, Interactable = interactable, Visible = visible });
    }

    private static bool IsVisible(GameObject go, ref bool interactable) {
        var canvas = go.GetComponentInParent<Canvas>();
        if (canvas != null && !canvas.enabled) return false;
        foreach (var group in go.GetComponentsInParent<CanvasGroup>()) {
            if (group.alpha <= 0.01f) return false;
            if (!group.interactable) interactable = false;
            if (group.ignoreParentGroups) break;
        }

        return true;
    }

    private static float ScreenY(GameObject go) => go.transform.position.y;
    private static float ScreenX(GameObject go) => go.transform.position.x;

    /// <summary>Visible text of an element: UnityEngine.UI.Text and TextMeshPro components in its children.</summary>
    internal static string TextOf(GameObject go) {
        var parts = new List<string>();
        foreach (var c in go.GetComponentsInChildren<Component>(false)) {
            if (c == null) continue;
            string? t = null;
            if (c is Text uiText) {
                if (uiText.isActiveAndEnabled) t = uiText.text;
            } else {
                var type = c.GetType();
                if (type.Name.StartsWith("TextMeshPro", StringComparison.Ordinal) ||
                    type.Name.StartsWith("TMP_Text", StringComparison.Ordinal)) {
                    if (c is Behaviour { isActiveAndEnabled: false }) continue;
                    t = type.GetProperty("text")?.GetValue(c) as string;
                }
            }

            if (string.IsNullOrWhiteSpace(t)) continue;
            var clean = Spaces.Replace(RichText.Replace(t!, ""), " ").Trim();
            if (clean.Length > 0 && !parts.Contains(clean)) parts.Add(clean);
        }

        var sb = new StringBuilder();
        foreach (var p in parts) {
            if (sb.Length > 0) sb.Append(" | ");
            sb.Append(p);
        }

        return sb.ToString();
    }

    private static string PathOf(GameObject go) {
        var names = new List<string>();
        for (var t = go.transform; t != null && names.Count < 6; t = t.parent) names.Add(t.name);
        names.Reverse();
        return string.Join("/", names);
    }

    private static bool Equal(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string haystack, string needle) =>
        haystack.IndexOf(needle.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// Click like a mouse: enter, down, up, click, exit. SSMP's ButtonComponent fires on PointerUp while hovered,
    /// Unity Buttons and EventTrigger(PointerClick) on click. Falls back to onClick/submit if nothing handled it.
    /// </summary>
    private static string Click(GameObject go) {
        var es = EventSystem.current;
        var data = new PointerEventData(es) { button = PointerEventData.InputButton.Left, clickCount = 1 };
        if (go.transform is RectTransform rt) {
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            data.position = (corners[0] + corners[2]) / 2f;
        }

        data.pointerEnter = go;
        data.pointerPress = go;
        data.rawPointerPress = go;
        data.pointerClick = go;
        data.eligibleForClick = true;

        ExecuteEvents.Execute(go, data, ExecuteEvents.pointerEnterHandler);
        ExecuteEvents.Execute(go, data, ExecuteEvents.pointerDownHandler);
        var up = ExecuteEvents.Execute(go, data, ExecuteEvents.pointerUpHandler);
        var clicked = ExecuteEvents.Execute(go, data, ExecuteEvents.pointerClickHandler);
        ExecuteEvents.Execute(go, data, ExecuteEvents.pointerExitHandler);
        if (clicked) return "pointerClick";
        if (up && go.GetComponent<EventTrigger>() != null) return "pointerUp";

        var button = go.GetComponent<Button>();
        if (button != null) {
            button.onClick.Invoke();
            return "onClick";
        }

        if (ExecuteEvents.Execute(go, new BaseEventData(es), ExecuteEvents.submitHandler)) return "submit";
        throw new HarnessException("not_clickable", $"'{PathOf(go)}' did not handle the click");
    }
}
