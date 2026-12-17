using System.Net;
using Microsoft.AspNetCore.Http;

namespace JobsScanner.Tests;

public class SecurityTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Throttle_blocks_after_the_limit_and_forgets_after_the_window()
    {
        var t = new Throttle(3, TimeSpan.FromMinutes(15));
        for (var i = 0; i < 3; i++) Assert.True(t.TryHit("owner", T0));
        Assert.True(t.IsBlocked("owner", T0));
        Assert.False(t.IsBlocked("owner", T0.AddMinutes(16)));
    }

    [Fact]
    public void A_flood_of_made_up_keys_does_not_reset_a_running_counter()
    {
        var t = new Throttle(3, TimeSpan.FromMinutes(15), maxKeys: 100);
        for (var i = 0; i < 3; i++) t.Hit("owner", T0);
        for (var i = 0; i < 1000; i++) t.Hit("fake" + i, T0);

        Assert.True(t.IsBlocked("owner", T0));
        Assert.True(t.IsBlocked("someone-new", T0)); // full of live keys: new ones wait

        // Once the window passes, the expired keys make room again
        Assert.False(t.IsBlocked("someone-new", T0.AddMinutes(16)));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("172.18.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("::ffff:172.18.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public void Forwarded_for_is_trusted_only_from_a_proxy_address(string remote, bool trusted)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4, 5.6.7.8";

        Assert.Equal(trusted ? "5.6.7.8" : IPAddress.Parse(remote).ToString(), Throttle.ClientAddress(ctx));
    }

    [Theory]
    [InlineData("https://jobs.dou.ua/companies/x/vacancies/1/", true)]
    [InlineData("http://example.com/job", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("JaVaScRiPt:alert(1)", false)]
    [InlineData("data:text/html,<script>", false)]
    [InlineData("/jobs/1", false)]
    [InlineData("", false)]
    public void Only_web_links_are_kept(string url, bool kept)
    {
        Assert.Equal(kept, ScanPipeline.IsWebUrl(url));
        var v = new Vacancy { Source = "dou", Url = url, Title = "t", Company = "c", Location = "Київ", Salary = "" };
        Assert.Equal(kept ? 1 : 0, ScanPipeline.Filter(new Profile { Id = "p", Title = "p", Sources = ["dou"] }, [v]).Count());
    }
}
