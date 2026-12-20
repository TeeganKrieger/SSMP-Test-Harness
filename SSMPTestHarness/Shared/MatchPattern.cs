using System;
using System.Text;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>
/// `match` arguments are regular expressions; globs ("*irate*", "defeated?") are accepted too: a pattern with * or ? that is not a valid
/// regex ("*irate*" is not) is read as a glob, and `glob=PATTERN` forces glob reading. Case-insensitive.
/// </summary>
public static class MatchPattern {
    public static string GlobToRegex(string glob) {
        var sb = new StringBuilder("^");
        foreach (var c in glob) sb.Append(c == '*' ? ".*" : c == '?' ? "." : Regex.Escape(c.ToString()));
        return sb.Append('$').ToString();
    }

    /// <summary>Regex for a `match` value: valid regex as is; invalid with * or ? = glob; otherwise the ArgumentException.</summary>
    public static Regex Make(string pattern) {
        try {
            return new Regex(pattern, RegexOptions.IgnoreCase);
        } catch (ArgumentException) when (pattern.IndexOfAny(['*', '?']) >= 0) {
            return new Regex(GlobToRegex(pattern), RegexOptions.IgnoreCase);
        }
    }
}
