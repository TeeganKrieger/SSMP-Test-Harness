using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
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
        public string? Label;
        public string? Value;
        public string? Row;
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
        d.Register("ui/wait",
            "Wait until the clickable UI has settled: the set of visible elements (texts and paths) is unchanged for " +
            "stableMs=400 and, if given, an element matching anyText (array of substrings) / text is present. " +
            "Returns the final list. Fails with timeout after the call's timeoutMs.",
            WaitSettled);
        d.RegisterSync("ui/click",
            "Click a visible interactable UI element by its text. Args: text, exact=false (whole text, " +
            "case-insensitive; otherwise substring), label? (substring of the element's row label/row text, e.g. " +
            "label='Damage dealt', text='>'), index? (pick among several matches, 0-based). Sends pointer " +
            "enter/down/up/click/exit like a mouse click; falls back to Button.onClick / submit.",
            req => {
                var text = req.Str("text");
                var exact = req.Bool("exact") ?? false;
                var index = req.Int("index");
                var label = req.Str("label");
                var list = Collect(false);
                if (!string.IsNullOrEmpty(label)) {
                    list = list.Where(e => (e.Label != null && Contains(e.Label, label!)) ||
                                           (e.Row != null && Contains(e.Row, label!))).ToList();
                }

                List<Element> matches;
                if (string.IsNullOrEmpty(text)) {
                    if (!index.HasValue && string.IsNullOrEmpty(label)) {
                        throw new HarnessException("bad_args", "ui/click needs 'text' and/or 'label' (or 'index' into ui/list)");
                    }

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
                    throw new HarnessException("not_found",
                        $"No visible interactable UI element matches text '{text}'{(label != null ? $" in row '{label}'" : "")}",
                        Candidates(label != null ? Collect(false) : list));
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
                        $"{matches.Count} UI elements match '{text}'; pass label, exact=true or index", Candidates(matches));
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

    private IEnumerator WaitSettled(CommandRequest req) {
        var stableMs = Mathf.Max(50, req.Int("stableMs") ?? 400);
        var wanted = new List<string>();
        if (req.Args["anyText"] is JArray arr) wanted.AddRange(arr.Select(t => (string?) t).OfType<string>());
        if (req.Str("text") is { } single) wanted.Add(single);
        string? lastSignature = null;
        var stableSince = Time.realtimeSinceStartup;
        List<Element> list;
        while (true) {
            list = Collect(false);
            var signature = string.Join("\n", list.Select(e => e.Text + "@" + PathOf(e.Go)));
            if (signature != lastSignature) {
                lastSignature = signature;
                stableSince = Time.realtimeSinceStartup;
            }

            var hasWanted = wanted.Count == 0 || list.Any(e => wanted.Any(w => Contains(e.Text, w)));
            if (hasWanted && (Time.realtimeSinceStartup - stableSince) * 1000f >= stableMs) break;
            if (req.Cancelled) yield break;
            yield return new WaitForSecondsRealtime(0.05f);
        }

        var result = new JArray();
        for (var i = 0; i < list.Count; i++) result.Add(Describe(list[i], i));
        req.Result = new JObject { ["count"] = list.Count, ["elements"] = result };
    }

    private static JObject Candidates(List<Element> list) => new() {
        ["candidates"] = new JArray(list.Take(50).Select((e, i) => (JToken) new JObject {
            ["index"] = i, ["text"] = e.Text, ["label"] = e.Label, ["value"] = e.Value, ["path"] = PathOf(e.Go)
        }))
    };

    private static JObject Describe(Element e, int index) {
        var o = new JObject {
            ["index"] = index,
            ["text"] = e.Text,
            ["kind"] = e.Kind,
            ["path"] = PathOf(e.Go)
        };
        if (e.Label != null) o["label"] = e.Label;
        if (e.Value != null) o["value"] = e.Value;
        if (e.Row != null && e.Row != e.Label) o["row"] = e.Row;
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

        foreach (var e in result) FindRowLabel(e);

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

    /// <summary>
    /// Row context for an element: non-clickable texts whose vertical centre is within the element's height, found
    /// under its parents (up to 4 levels, so the row's name text is reached even when the buttons and the value sit
    /// in a nested container). Label = leftmost (row name), Value = the nearest other text (e.g. a stepper's value
    /// between "&lt;" and "&gt;"), Row = all of them. See Shared/RowLabel.cs.
    /// </summary>
    private static void FindRowLabel(Element e) {
        if (e.Go.transform is not RectTransform rt) return;
        var corners = new Vector3[4];
        rt.GetWorldCorners(corners);
        var cy = (corners[0].y + corners[2].y) / 2f;
        var half = Mathf.Max(Mathf.Abs(corners[2].y - corners[0].y) / 2f, 1f);
        var texts = new List<RowText>();
        var seen = new HashSet<Text>();
        var top = e.Go.transform.parent;
        for (var level = 0; level < 3 && top != null && top.parent != null; level++) top = top.parent;
        if (top == null) return;
        foreach (var t in top.GetComponentsInChildren<Text>(false)) {
            if (t == null || !t.isActiveAndEnabled || !seen.Add(t) || t.transform.IsChildOf(e.Go.transform)) continue;
            if (BelongsToOtherClickable(t.transform, top)) continue;
            var clean = Spaces.Replace(RichText.Replace(t.text ?? "", ""), " ").Trim();
            if (clean.Length == 0) continue;
            var tc = new Vector3[4];
            t.rectTransform.GetWorldCorners(tc);
            // Use the rendered text width where possible (rects of labels are often wider than their text).
            var left = tc[0].x;
            var right = tc[2].x;
            var pref = t.preferredWidth * t.rectTransform.lossyScale.x;
            if (pref > 0 && pref < right - left) {
                switch (t.alignment) {
                    case TextAnchor.UpperRight or TextAnchor.MiddleRight or TextAnchor.LowerRight:
                        left = right - pref;
                        break;
                    case TextAnchor.UpperCenter or TextAnchor.MiddleCenter or TextAnchor.LowerCenter:
                        var mid = (left + right) / 2f;
                        left = mid - pref / 2f;
                        right = mid + pref / 2f;
                        break;
                    default:
                        right = left + pref;
                        break;
                }
            }

            texts.Add(new RowText(clean, left, right, (tc[0].y + tc[2].y) / 2f));
        }

        var picked = RowLabel.Pick(corners[0].x, corners[2].x, cy, half, texts);
        e.Label = picked.Label;
        e.Value = picked.Value;
        e.Row = picked.Row;
    }

    private static bool BelongsToOtherClickable(Transform t, Transform stopAt) {
        for (var p = t; p != null && p != stopAt; p = p.parent) {
            if (p.GetComponent<Selectable>() != null) return true;
            var trig = p.GetComponent<EventTrigger>();
            if (trig != null && trig.triggers.Any(x => x.eventID is EventTriggerType.PointerClick
                    or EventTriggerType.PointerUp or EventTriggerType.Submit)) return true;
        }

        return false;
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
