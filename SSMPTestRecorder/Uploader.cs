using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SSMPTestRecorder;

/// <summary>
/// Optional live copy of the recording. Sends only: of the answer nothing but the status code is looked at, the body is
/// never read and redirects are not followed.
/// </summary>
internal sealed class Uploader {
    private const int MaxQueued = 5000;
    private const int MaxBatchChars = 200_000;

    private readonly ConcurrentQueue<string> _lines = new();
    private readonly HttpClient _http;
    private readonly Uri _url;
    private int _busy;
    private DateTime _notBefore;

    public Uploader(string baseUrl, string token, string session) {
        _url = new Uri(baseUrl.TrimEnd('/') + "/record/upload?session=" + session);
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.Add("X-Record-Token", token);
    }

    public void Add(string line) {
        if (_lines.Count < MaxQueued) _lines.Enqueue(line);
    }

    public void Send() {
        if (_lines.IsEmpty || DateTime.UtcNow < _notBefore || Interlocked.Exchange(ref _busy, 1) == 1) return;
        var batch = new StringBuilder();
        while (batch.Length < MaxBatchChars && _lines.TryDequeue(out var line)) batch.Append(line).Append('\n');
        Task.Run(async () => {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Post, _url) {
                    Content = new StringContent(batch.ToString(), Encoding.UTF8, "text/plain")
                };
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode) _notBefore = DateTime.UtcNow.AddSeconds(30);
            } catch (Exception) {
                // No connection: the local file has everything.
                _notBefore = DateTime.UtcNow.AddSeconds(30);
            } finally {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }
}
