using System.Net;
using JobsScanner.Sources;

namespace JobsScanner.Tests;

public class RetryHandlerTests
{
    private sealed class Scripted(params Func<HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
            return steps[Math.Min(Calls++, steps.Length - 1)]();
        }
    }

    private static HttpClient Client(HttpMessageHandler inner) => new(new RetryHandler(inner, retries: 2, pause: TimeSpan.Zero));

    [Fact]
    public async Task Retries_server_errors_and_resends_the_body()
    {
        var inner = new Scripted(
            () => new HttpResponseMessage(HttpStatusCode.BadGateway),
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });

        var r = await Client(inner).PostAsync("http://x/", new StringContent("{\"q\":1}"));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.All(inner.Bodies, b => Assert.Equal("{\"q\":1}", b));
    }

    [Fact]
    public async Task Retries_network_errors()
    {
        var inner = new Scripted(
            () => throw new HttpRequestException("reset"),
            () => new HttpResponseMessage(HttpStatusCode.OK));

        var r = await Client(inner).GetAsync("http://x/");

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task Does_not_retry_forbidden()
    {
        var inner = new Scripted(() => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var r = await Client(inner).GetAsync("http://x/");

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Gives_up_after_the_retries()
    {
        var inner = new Scripted(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var r = await Client(inner).GetAsync("http://x/");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal(3, inner.Calls);
    }
}
