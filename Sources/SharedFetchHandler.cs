using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace JobsScanner.Sources;

// Remembers successful answers for a short time, so the same search of several profiles (or a preview
// followed by the first scan) asks the site once. Failures are not remembered.
public sealed class SharedFetchHandler(HttpMessageHandler inner, TimeSpan ttl) : DelegatingHandler(inner)
{
    private sealed record Entry(DateTime Until, byte[] Body, string? ContentType);

    private readonly ConcurrentDictionary<string, Entry> _cache = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var old in _cache.Where(kv => kv.Value.Until < now)) _cache.TryRemove(old.Key, out _);

        var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var key = $"{request.Method} {request.RequestUri?.AbsoluteUri} {Convert.ToHexString(SHA256.HashData(body))}";
        if (_cache.TryGetValue(key, out var hit)) return Respond(hit, request);

        using var response = await base.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return new HttpResponseMessage(response.StatusCode) { ReasonPhrase = response.ReasonPhrase, RequestMessage = request };
        var entry = new Entry(now + ttl, await response.Content.ReadAsByteArrayAsync(ct), response.Content.Headers.ContentType?.ToString());
        // robota.ua reports errors with status 200; those must be asked again
        if (!Encoding.UTF8.GetString(entry.Body.AsSpan(0, Math.Min(200, entry.Body.Length))).Contains("\"errors\""))
            _cache[key] = entry;
        return Respond(entry, request);
    }

    private static HttpResponseMessage Respond(Entry e, HttpRequestMessage request)
    {
        var content = new ByteArrayContent(e.Body);
        if (e.ContentType != null) content.Headers.TryAddWithoutValidation("Content-Type", e.ContentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
    }

    public static HttpClient CreateClient()
    {
        var http = new HttpClient(new SharedFetchHandler(new RetryHandler(new HttpClientHandler()), TimeSpan.FromMinutes(10)));
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36");
        http.Timeout = TimeSpan.FromSeconds(150); // all retries of one request together; each attempt has 30 s
        return http;
    }

    public static Dictionary<string, IJobSource> AllSources() =>
        new IJobSource[] { new RobotaSource(), new WorkSource(), new DouSource(), new DjinniSource() }.ToDictionary(s => s.Id);
}
