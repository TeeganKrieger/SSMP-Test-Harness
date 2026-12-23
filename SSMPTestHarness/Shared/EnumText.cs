using System;

namespace SSMPTestHarness.Shared;

/// <summary>Reads an enum value for playerdata/set and playerdata/undo: a member name (any case) or the number of a member.</summary>
public static class EnumText {
    public static bool TryParse(Type type, string? text, out object? value) {
        value = null;
        if (string.IsNullOrWhiteSpace(text) || text!.IndexOf(',') >= 0) return false;
        object parsed;
        try { parsed = Enum.Parse(type, text, true); } catch (ArgumentException) { return false; } catch (OverflowException) { return false; }
        if (!Enum.IsDefined(type, parsed)) return false;
        value = parsed;
        return true;
    }
}
