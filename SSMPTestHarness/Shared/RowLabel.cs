using System;
using System.Collections.Generic;
using System.Linq;

namespace SSMPTestHarness.Shared;

/// <summary>A text near a UI element: its horizontal extent and vertical centre (any consistent space).</summary>
internal readonly struct RowText {
    public readonly string Text;
    public readonly float Left;
    public readonly float Right;
    public readonly float CenterY;

    public RowText(string text, float left, float right, float centerY) {
        Text = text;
        Left = left;
        Right = right;
        CenterY = centerY;
    }
}

/// <summary>
/// Row context for a clickable element (pure logic, no Unity; shared with the CLI's selftest).
/// A typical stepper row is "Name  [&lt;]  Value  [&gt;]": the label is the leftmost text of the row (by x, within a
/// y tolerance), the value is the text between the row's buttons (the nearest non-label text to the element).
/// </summary>
internal static class RowLabel {
    public sealed class Result {
        public string? Label;
        public string? Value;
        public string? Row;
    }

    /// <param name="elemLeft">Element's left edge.</param>
    /// <param name="elemRight">Element's right edge.</param>
    /// <param name="elemCenterY">Element's vertical centre.</param>
    /// <param name="tolerance">Max vertical distance of a row text's centre (e.g. half the element height).</param>
    /// <param name="texts">Candidate texts (not belonging to the element or other clickables).</param>
    public static Result Pick(float elemLeft, float elemRight, float elemCenterY, float tolerance, IEnumerable<RowText> texts) {
        var row = texts.Where(t => t.Text.Length > 0 && Math.Abs(t.CenterY - elemCenterY) <= tolerance)
            .GroupBy(t => t.Text).Select(g => g.First())
            .OrderBy(t => t.Left).ToList();
        var result = new Result();
        if (row.Count == 0) return result;
        result.Row = string.Join(" | ", row.Select(t => t.Text));
        result.Label = row[0].Text;
        if (row.Count > 1) {
            var center = (elemLeft + elemRight) / 2f;
            var value = row.Skip(1).OrderBy(t => Gap(t, elemLeft, elemRight, center)).First();
            result.Value = value.Text;
        }

        return result;
    }

    /// <summary>Horizontal distance between a text and the element (0 if they overlap).</summary>
    private static float Gap(RowText t, float left, float right, float center) {
        if (t.Right < left) return left - t.Right;
        if (t.Left > right) return t.Left - right;
        return Math.Abs((t.Left + t.Right) / 2f - center) * 0.001f;
    }
}
