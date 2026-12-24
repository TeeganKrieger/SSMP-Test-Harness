using Newtonsoft.Json.Linq;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Watches SSMP's test events after a connect or host request and tells as soon as it cannot succeed any more (selftested). Events of the server side
/// (a host logs why it refused somebody else) are not this game's failure.
/// </summary>
public sealed class ConnectFailure {
    private string? _clientVersion, _serverVersion;
    private bool _unanswered;

    public string? Reason { get; private set; }

    /// <summary>One "ssmp-test" event (name and data). True = the request has failed, see <see cref="Reason"/>.</summary>
    public bool Add(string? name, JObject? data) {
        if (Reason != null) return true;
        if ((string?) data?["side"] == "server") return false;
        switch (name) {
            case "login_version_mismatch":
                _serverVersion = (string?) data?["serverVersion"];
                _clientVersion = (string?) data?["clientVersion"];
                break;
            case "connect_unanswered":
                _unanswered = true;
                break;
            case "connect_failed":
                Reason = (string?) data?["reason"] ?? "unknown";
                break;
            case "save_swap_required" when data != null && (bool?) data["ok"] == false:
                Reason = "save_folder_" + ((string?) data?["reason"] ?? "refused");
                break;
            case "host_failed":
                Reason = "host_failed_" + ((string?) data?["stage"] ?? "start") + ((string?) data?["message"] is { } m ? ": " + m.Replace('\n', ' ') : "");
                break;
        }

        return Reason != null;
    }

    private string Explanation() => Reason switch {
        "UsernameTaken" => "username already taken",
        "InvalidVersion" => "version mismatch",
        "InvalidAddons" => "the addons differ from the server's",
        "TimedOut" => _unanswered ? "timed out: the server sent something but never answered the handshake" : "timed out: no answer from the server",
        "SocketException" or "IOException" => "network error",
        "Other" => "refused by the server",
        "save_folder_not_at_main_menu" => "SSMP only connects from the main menu",
        _ => ""
    };

    /// <param name="ownVersion">The mod version of this game.</param>
    /// <param name="shown">What SSMP's menu says about it, if anything.</param>
    public (string Message, JObject Details) Describe(string what, string? ownVersion, string? shown) {
        var client = _clientVersion ?? ownVersion;
        var explanation = Explanation();
        var text = $"{what} failed: {Reason}{(explanation.Length > 0 ? $" ({explanation})" : "")}; client {client ?? "unknown"}, server {_serverVersion ?? "not reported"}";
        if (!string.IsNullOrWhiteSpace(shown)) text += $"; SSMP says: {shown!.Replace('\n', ' ').Trim()}";
        return (text, new JObject {
            ["reason"] = Reason, ["clientVersion"] = client, ["serverVersion"] = _serverVersion, ["shown"] = string.IsNullOrWhiteSpace(shown) ? null : shown
        });
    }
}
