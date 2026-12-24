using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HarnessCli.Daemon;

/// <summary>
/// POST /record/upload?session=HEX with X-Record-Token: appends JSON lines to one file per session. Nothing else: no
/// listing, no reading, no commands; the token is not accepted by any other endpoint and no other token works here.
/// </summary>
public sealed class RecordIngest(Hub hub, Func<string?> token, Func<string> directory) {
    public const int MaxBody = 1024 * 1024;
    public long MaxFileBytes = 200L * 1024 * 1024;
    public long MaxTotalBytes = 2000L * 1024 * 1024;
    private static readonly Regex Session = new("^[0-9a-f]{16,64}$");
    private readonly object _lock = new();

    public static string TokenFile => Path.Combine(Path.GetDirectoryName(TokenStore.FilePath)!, "record-token");

    public static string? ReadToken() {
        var env = Environment.GetEnvironmentVariable("HARNESS_RECORD_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        try {
            var t = File.Exists(TokenFile) ? File.ReadAllText(TokenFile).Trim() : "";
            return t.Length > 0 ? t : null;
        } catch (IOException) {
            return null;
        }
    }

    public static string CreateToken(bool regenerate) {
        if (!regenerate && ReadToken() is { } existing) return existing;
        var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(TokenFile)!);
        File.WriteAllText(TokenFile, value + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(TokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return value;
    }

    public async Task<System.Text.Json.Nodes.JsonObject> Handle(HttpListenerRequest req, string path) {
        var expected = token();
        // A record token that equals the plugin token would open the whole daemon: treated as not configured.
        if (expected == null || hub.CheckToken(expected)) throw new HubException(503, "disabled", "Live upload of recordings is not enabled");
        var given = Encoding.UTF8.GetBytes(req.Headers["X-Record-Token"] ?? "");
        if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(expected))) {
            throw new HubException(401, "unauthorized", "Missing or wrong X-Record-Token");
        }

        if (path != "/record/upload" || req.HttpMethod != "POST") throw new HubException(404, "not_found", "Not found");
        var session = req.QueryString["session"] ?? "";
        if (!Session.IsMatch(session)) throw new HubException(400, "bad_session", "Bad session id");

        var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await req.InputStream.ReadAsync(chunk)) > 0) {
            if (buffer.Length + n > MaxBody) throw new HubException(413, "too_large", "Request body too large");
            buffer.Write(chunk, 0, n);
        }

        var keep = new StringBuilder();
        foreach (var line in Encoding.UTF8.GetString(buffer.ToArray()).Split('\n')) {
            if (line.Length == 0) continue;
            try {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            } catch (JsonException) {
                continue;
            }

            keep.Append(line.TrimEnd('\r')).Append('\n');
        }

        lock (_lock) {
            var dir = directory();
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"live-{session}.jsonl");
            var size = File.Exists(file) ? new FileInfo(file).Length : 0;
            var total = new DirectoryInfo(dir).GetFiles().Sum(f => f.Length);
            var add = Encoding.UTF8.GetByteCount(keep.ToString());
            if (size + add > MaxFileBytes || total + add > MaxTotalBytes) throw new HubException(507, "full", "Recording storage limit reached");
            File.AppendAllText(file, keep.ToString());
        }

        return new System.Text.Json.Nodes.JsonObject { ["ok"] = true };
    }
}
