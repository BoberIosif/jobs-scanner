using System.Net;
using JobsScanner.Sources;

namespace JobsScanner.Tests;

public class ProfileFormTests
{
    private static ProfileForm Form(Action<ProfileForm>? change = null)
    {
        var f = new ProfileForm { Direction = "other", Keywords = ["пайщик"], Where = "remote", Sources = ["robota", "dou", "djinni"] };
        change?.Invoke(f);
        return f;
    }

    [Fact]
    public void A_category_without_words_searches_by_the_category()
    {
        var f = Form(x => { x.Direction = "dotnet"; x.Keywords = []; x.Where = "both"; x.Cities = ["Київ", "Ірпінь"]; });
        Assert.Empty(f.Normalize());
        var p = f.Build();

        Assert.Equal([".NET"], p.Dou!.Categories!);
        Assert.Null(p.Dou.Searches);
        Assert.Equal([".NET"], p.Djinni!.PrimaryKeywords!);
        Assert.Null(p.Djinni.TextFilter);
        Assert.True(p.Robota!.ItRubric);
        Assert.Equal("1", p.Robota.RegionId);
        Assert.True(p.AlsoRemote);
        Assert.False(p.Remote);
        Assert.Equal(["Київ", "Ірпінь"], p.CityWhitelist!);
    }

    [Fact]
    public void Non_it_words_never_fetch_the_whole_of_djinni()
    {
        var f = Form();
        Assert.Empty(f.Normalize());
        var p = f.Build();
        Assert.Equal(["robota", "dou"], p.Sources);
        Assert.Null(p.Djinni);

        Assert.NotEmpty(Form(x => x.Sources = ["djinni"]).Normalize());
    }

    [Fact]
    public void It_words_filter_the_djinni_feed_locally()
    {
        var f = Form(x => { x.Direction = "it"; x.Keywords = ["Go"]; });
        Assert.Empty(f.Normalize());
        var p = f.Build();
        Assert.Null(p.Djinni!.PrimaryKeywords);
        Assert.Equal(["Go"], p.Djinni.TextFilter!);
        Assert.True(DjinniSource.MentionsAny("Senior Go developer", ["Go"]));
        Assert.False(DjinniSource.MentionsAny("Good team", ["Go"]));
        Assert.True(DjinniSource.MentionsAny("C# / C++", ["c++"]));
    }

    [Fact]
    public void A_city_outside_the_kyiv_oblast_has_no_region_filter()
    {
        var f = Form(x => { x.Where = "city"; x.Cities = ["Львів"]; });
        Assert.Empty(f.Normalize());
        var p = f.Build();
        Assert.Null(p.Robota!.RegionId);
        Assert.True(p.OfficeOnly);
    }

    [Fact]
    public void Wrong_input_is_refused()
    {
        Assert.NotEmpty(Form(x => x.Keywords = []).Normalize());
        Assert.NotEmpty(Form(x => x.Keywords = ["a1", "a2", "a3", "a4", "a5", "a6"]).Normalize());
        Assert.NotEmpty(Form(x => x.Keywords = [new string('x', 41)]).Normalize());
        Assert.NotEmpty(Form(x => x.Where = "moon").Normalize());
        Assert.NotEmpty(Form(x => x.Where = "city").Normalize());
        Assert.NotEmpty(Form(x => x.Sources = ["work"]).Normalize());
        Assert.NotEmpty(Form(x => x.Direction = "nope").Normalize());
        Assert.NotEmpty(Form(x => { x.Keywords = null!; x.Cities = null!; x.Sources = null!; }).Normalize());
    }

    [Fact]
    public void Advanced_settings_are_limited()
    {
        var p = new Profile { Sources = ["work"], Work = new WorkOptions { Regions = ["kyiv/../admin"] } };
        Assert.NotEmpty(ProfileLimits.Validate(p, isOwner: true)); // goes into the URL path
        Assert.NotEmpty(ProfileLimits.Validate(new Profile { Sources = null! }, true));
        Assert.NotEmpty(ProfileLimits.Validate(new Profile { Sources = ["evil"] }, true));

        var big = new Profile { Sources = ["robota"], Robota = new RobotaOptions { Keywords = ["a", "b", "c"], Pages = 10 } };
        Assert.Equal(30, ProfileLimits.Requests(big));
        Assert.NotEmpty(ProfileLimits.Validate(big, isOwner: false));
        Assert.Empty(ProfileLimits.Validate(big, isOwner: true));
    }

    // The biggest thing the simple form can ask for must be allowed
    [Fact]
    public void The_largest_form_fits_the_limit()
    {
        var f = Form(x => { x.Direction = "it"; x.Keywords = ["aa", "bb", "cc", "dd", "ee"]; x.Where = "both"; x.Cities = ["Київ"]; });
        Assert.Empty(f.Normalize());
        Assert.Empty(ProfileLimits.Validate(f.Build(), isOwner: false));
    }

    [Theory]
    [InlineData("віддалено", true)]
    [InlineData("Київ, віддалено", false)]
    [InlineData("Київ", false)]
    [InlineData("", false)]
    public void Remote_only_locations(string location, bool expected) =>
        Assert.Equal(expected, ScanPipeline.IsRemoteOnly(new Vacancy { Source = "dou", Url = "u", Title = "t", Location = location }));

    private sealed class Counting(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(++Calls));
    }

    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    [Fact]
    public async Task The_same_request_goes_to_the_site_once()
    {
        var inner = new Counting(n => Ok("answer " + n));
        var http = new HttpClient(new SharedFetchHandler(inner, TimeSpan.FromMinutes(1)));

        Assert.Equal("answer 1", await http.GetStringAsync("https://x/a"));
        Assert.Equal("answer 1", await http.GetStringAsync("https://x/a"));
        Assert.Equal("answer 2", await http.GetStringAsync("https://x/b"));
        async Task<string> Post(string body) => await (await http.PostAsync("https://x/a", new StringContent(body))).Content.ReadAsStringAsync();
        Assert.Equal("answer 3", await Post("q1"));
        Assert.Equal("answer 4", await Post("q2"));
        Assert.Equal("answer 3", await Post("q1"));
        Assert.Equal(4, inner.Calls);
    }

    [Fact]
    public async Task Failures_are_asked_again()
    {
        var inner = new Counting(n => n switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.Forbidden), 2 => Ok("{\"errors\":[1]}"), _ => Ok("fine")
        });
        var http = new HttpClient(new SharedFetchHandler(inner, TimeSpan.FromMinutes(1)));

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("https://x/a"));
        Assert.Contains("errors", await http.GetStringAsync("https://x/a"));
        Assert.Equal("fine", await http.GetStringAsync("https://x/a"));
    }
}
