using System.Text.Encodings.Web;
using System.Text.Json;

namespace HarnessCli;

/// <summary>Shared serializer options: readable output (no \u0022 escapes).</summary>
public static class Json {
    public static readonly JsonSerializerOptions Pretty = new() {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly JsonSerializerOptions Compact = new() {
        WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
