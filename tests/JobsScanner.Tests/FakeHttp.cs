using System.Net;
using System.Text;

namespace JobsScanner.Tests;

// HttpClient whose responses come from a function of the request; records every request made
public sealed class FakeHttp : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, string> _respond;

    public List<string> Requests { get; } = [];

    private FakeHttp(Func<HttpRequestMessage, string, string> respond) => _respond = respond;

    public static (HttpClient Client, FakeHttp Handler) Create(Func<HttpRequestMessage, string, string> respond)
    {
        var handler = new FakeHttp(respond);
        return (new HttpClient(handler), handler);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        Requests.Add(url);
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(_respond(request, body), Encoding.UTF8)
        };
    }
}
