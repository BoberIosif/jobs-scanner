using System.Net;

namespace JobsScanner.Sources;

// Retries a request that failed for a transient reason (network error, timeout, 5xx, 429) up to
// two more times with a short pause. 403 / 404 and other client errors are final: retrying a
// Cloudflare block or a wrong URL only adds load.
// Each attempt has its own timeout (HttpClient.Timeout covers all attempts together, so set it higher).
public sealed class RetryHandler(HttpMessageHandler inner, int retries = 2, TimeSpan? pause = null, TimeSpan? attemptTimeout = null)
    : DelegatingHandler(inner)
{
    private readonly TimeSpan _pause = pause ?? TimeSpan.FromSeconds(3);
    private readonly TimeSpan _attemptTimeout = attemptTimeout ?? TimeSpan.FromSeconds(30);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Content of a POST is consumed by the first send; buffer it so a retry can resend it
            if (request.Content != null) await request.Content.LoadIntoBufferAsync(ct);
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(_attemptTimeout);
                var response = await base.SendAsync(request, attemptCts.Token);
                if (attempt >= retries || !IsTransient(response.StatusCode)) return response;
                response.Dispose();
            }
            catch (Exception ex) when (attempt < retries && ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // fall through to the pause and the next attempt
            }
            await Task.Delay(_pause * (attempt + 1), ct);
        }
    }

    private static bool IsTransient(HttpStatusCode code) =>
        code is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)code >= 500;
}
