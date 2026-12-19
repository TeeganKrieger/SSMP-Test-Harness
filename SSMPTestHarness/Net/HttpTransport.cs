using System;
using System.Collections;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace SSMPTestHarness.Net;

/// <summary>Outcome of one HTTP call. Filled from any thread; read on the main thread once <see cref="Done"/>.</summary>
internal sealed class HttpCall {
    private int _done;
    public long StatusCode { get; private set; }
    public string Text { get; private set; } = "";
    public string? Error { get; private set; }

    public bool Done => Volatile.Read(ref _done) == 1;
    public bool Success => Error == null && StatusCode >= 200 && StatusCode < 300;

    public void Complete(long status, string text, string? error) {
        StatusCode = status;
        Text = text ?? "";
        Error = error;
        Volatile.Write(ref _done, 1);
    }

    /// <summary>Coroutine that waits until the call is complete.</summary>
    public IEnumerator Wait() {
        while (!Done) yield return null;
    }
}

internal interface IHttpTransport {
    string Name { get; }
    HttpCall Send(string method, string url, string? jsonBody, string token, int timeoutSeconds);
}

/// <summary>
/// Transport based on UnityWebRequest. Uses the platform TLS stack (on Windows: the Windows certificate store),
/// optionally with a pinned certificate fingerprint instead.
/// </summary>
internal sealed class UnityWebRequestTransport : IHttpTransport {
    private readonly MonoBehaviour _host;
    private readonly string? _pinnedSha256;

    public UnityWebRequestTransport(MonoBehaviour host, string? pinnedSha256) {
        _host = host;
        _pinnedSha256 = string.IsNullOrWhiteSpace(pinnedSha256) ? null : pinnedSha256;
    }

    public string Name => "UnityWebRequest";

    public HttpCall Send(string method, string url, string? jsonBody, string token, int timeoutSeconds) {
        var call = new HttpCall();
        UnityWebRequest req;
        try {
            req = new UnityWebRequest(url, method) {
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = timeoutSeconds
            };
            if (jsonBody != null) {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
                req.SetRequestHeader("Content-Type", "application/json");
            }

            req.SetRequestHeader("X-Harness-Token", token);
            if (_pinnedSha256 != null) {
                req.certificateHandler = new PinnedCertificateHandler(_pinnedSha256);
                req.disposeCertificateHandlerOnDispose = true;
            }
        } catch (Exception e) {
            call.Complete(0, "", $"{e.GetType().Name}: {e.Message}");
            return call;
        }

        _host.StartCoroutine(Run(req, call));
        return call;
    }

    private static IEnumerator Run(UnityWebRequest req, HttpCall call) {
        UnityWebRequestAsyncOperation? op = null;
        try {
            op = req.SendWebRequest();
        } catch (Exception e) {
            // e.g. "Insecure connection not allowed" when the game's player settings forbid plain http.
            call.Complete(0, "", $"{e.GetType().Name}: {e.Message}");
            req.Dispose();
        }

        if (op == null) yield break;
        yield return op;

        try {
            var text = req.downloadHandler?.text ?? "";
            var error = req.result == UnityWebRequest.Result.ConnectionError ||
                        req.result == UnityWebRequest.Result.DataProcessingError
                ? req.error ?? req.result.ToString()
                : null;
            call.Complete(req.responseCode, text, error);
        } catch (Exception e) {
            call.Complete(0, "", $"{e.GetType().Name}: {e.Message}");
        } finally {
            req.Dispose();
        }
    }
}

/// <summary>
/// Accepts exactly the certificate whose SHA-256 (of the DER encoding) matches the configured fingerprint.
/// Used when the internal CA is not installed in the Windows certificate store.
/// </summary>
internal sealed class PinnedCertificateHandler : CertificateHandler {
    private readonly string _expected;

    public PinnedCertificateHandler(string fingerprint) {
        _expected = NormalizeFingerprint(fingerprint);
    }

    public static string NormalizeFingerprint(string fp) =>
        fp.Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();

    // Originally protected in Unity; the publicized reference assembly exposes it as public. Widening access on an
    // override is permitted by the runtime.
    public override bool ValidateCertificate(byte[] certificateData) {
        try {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(certificateData);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) sb.Append(b.ToString("X2"));
            return sb.ToString() == _expected;
        } catch {
            return false;
        }
    }
}

/// <summary>
/// Transport based on System.Net.Http.HttpClient (Mono). Used for plain http:// when the game's Unity player
/// settings refuse insecure UnityWebRequests. Its TLS validation under Unity Mono is less predictable, so
/// UnityWebRequest stays the default for https.
/// </summary>
internal sealed class DotNetHttpTransport : IHttpTransport {
    private readonly HttpClient _client;

    public DotNetHttpTransport() {
        _client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string Name => "HttpClient";

    public HttpCall Send(string method, string url, string? jsonBody, string token, int timeoutSeconds) {
        var call = new HttpCall();
        try {
            var msg = new HttpRequestMessage(new HttpMethod(method), url);
            msg.Headers.TryAddWithoutValidation("X-Harness-Token", token);
            if (jsonBody != null) {
                msg.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            _client.SendAsync(msg, cts.Token).ContinueWith(t => {
                try {
                    if (t.IsFaulted || t.IsCanceled) {
                        var ex = t.Exception?.GetBaseException();
                        call.Complete(0, "", ex != null ? $"{ex.GetType().Name}: {ex.Message}" : "request cancelled/timed out");
                        return;
                    }

                    var resp = t.Result;
                    resp.Content.ReadAsStringAsync().ContinueWith(rt => {
                        call.Complete((long) resp.StatusCode, rt.IsFaulted ? "" : rt.Result,
                            rt.IsFaulted ? rt.Exception?.GetBaseException().Message : null);
                        resp.Dispose();
                        cts.Dispose();
                    });
                } catch (Exception e) {
                    call.Complete(0, "", $"{e.GetType().Name}: {e.Message}");
                }
            });
        } catch (Exception e) {
            call.Complete(0, "", $"{e.GetType().Name}: {e.Message}");
        }

        return call;
    }
}
