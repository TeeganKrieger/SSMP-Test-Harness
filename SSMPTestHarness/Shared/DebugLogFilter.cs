using System;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Runtime switch (selftested) that lets BepInEx log lines of SSMP at Debug level (not pushed to the daemon by default: Events.PushLogs
/// forwards Warnings and above) into the event stream when their text matches a regex, e.g. "Tool '.*' FSM path". Off by default. A line that matches
/// is tagged `debugMatch` by the log listener, and the agent link then forwards it whatever Events.PushLogs says (and without the repeat limiter).
/// A hard rate cap per second protects the connection from a regex that matches a flood.
/// </summary>
internal sealed class DebugLogFilter {
    public const int MaxPerSecond = 200;
    private const int RegexTimeoutMs = 20;

    private readonly object _lock = new();
    private Regex? _match;
    private Regex? _source;
    private string? _matchText;
    private string? _sourceText;
    private bool _anyLevel;
    private long _forwarded;
    private long _capped;
    private double _windowStart = double.NegativeInfinity;
    private int _inWindow;

    public bool Enabled {
        get { lock (_lock) return _match != null; }
    }

    /// <summary>Starts forwarding lines whose message matches <paramref name="pattern"/> (regex, case-insensitive; a glob with * ? is accepted) from log sources matching <paramref name="sourcePattern"/> (default: SSMP). Debug level only unless <paramref name="anyLevel"/>.</summary>
    public void Set(string pattern, string? sourcePattern = null, bool anyLevel = false) {
        if (string.IsNullOrWhiteSpace(pattern)) throw new ArgumentException("pattern is empty (use Off to switch the capture off)");
        var rx = Build(pattern);
        var src = string.IsNullOrWhiteSpace(sourcePattern) ? "^SSMP$" : sourcePattern!;
        var srx = Build(src);
        lock (_lock) {
            _match = rx;
            _matchText = pattern;
            _source = srx;
            _sourceText = src;
            _anyLevel = anyLevel;
            _forwarded = 0;
            _capped = 0;
            _windowStart = double.NegativeInfinity;
            _inWindow = 0;
        }
    }

    public void Off() {
        lock (_lock) {
            _match = null;
            _matchText = null;
            _source = null;
            _sourceText = null;
        }
    }

    private static Regex Build(string pattern) {
        try {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(RegexTimeoutMs));
        } catch (ArgumentException) when (pattern.IndexOfAny(['*', '?']) >= 0) {
            return new Regex(MatchPattern.GlobToRegex(pattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(RegexTimeoutMs));
        }
    }

    /// <summary>True if this log line is to be forwarded to the event stream. <paramref name="nowSec"/> = a monotonic clock in seconds.</summary>
    public bool Matches(string? source, string? level, string? message, double nowSec) {
        Regex? rx;
        Regex? srx;
        bool any;
        lock (_lock) {
            rx = _match;
            srx = _source;
            any = _anyLevel;
        }

        if (rx == null || message == null) return false;
        if (!any && !string.Equals(level, "Debug", StringComparison.OrdinalIgnoreCase)) return false;
        try {
            if (srx != null && !srx.IsMatch(source ?? "")) return false;
            if (!rx.IsMatch(message)) return false;
        } catch (RegexMatchTimeoutException) {
            return false;
        }

        lock (_lock) {
            if (nowSec - _windowStart >= 1) { _windowStart = nowSec; _inWindow = 0; }
            if (_inWindow >= MaxPerSecond) { _capped++; return false; }
            _inWindow++;
            _forwarded++;
            return true;
        }
    }

    /// <summary>State for the events/debug-log command.</summary>
    public (bool enabled, string? match, string? source, bool anyLevel, long forwarded, long capped) Status() {
        lock (_lock) return (_match != null, _matchText, _sourceText, _anyLevel, _forwarded, _capped);
    }
}
