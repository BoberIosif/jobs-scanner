using System.Globalization;
using JobsScanner.Sources;

namespace JobsScanner.Tests;

// Parsing of each source's response format, with canned responses instead of the network
public class SourceParsingTests
{
    private static string Rss(params (string Title, string Link, string Description)[] items) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><rss version=\"2.0\"><channel>" +
        string.Concat(items.Select(i =>
            $"<item><title>{i.Title}</title><link>{i.Link}</link>" +
            $"<description>{System.Security.SecurityElement.Escape(i.Description)}</description>" +
            "<pubDate>Tue, 10 Nov 2026 12:00:00 +0200</pubDate></item>")) +
        "</channel></rss>";

    [Fact]
    public async Task Dou_splits_title_into_role_company_salary_and_location()
    {
        var feed = Rss(
            ("Senior .NET Developer в Acme, від&amp;nbsp;$6000, Київ, віддалено",
             "https://jobs.dou.ua/companies/acme/vacancies/1/?utm_source=jobsrss", "<p>Опис</p>"),
            ("R&amp;amp;D Engineer в Beta", "https://jobs.dou.ua/companies/beta/vacancies/2/", "Надаємо бронювання"));
        var reservedFeed = Rss(("Senior .NET Developer в Acme", "https://jobs.dou.ua/companies/acme/vacancies/1/", ""));
        var (http, fake) = FakeHttp.Create((req, _) =>
            Uri.UnescapeDataString(req.RequestUri!.Query).Contains("бронювання") ? reservedFeed : feed);
        var profile = new Profile { Id = "p", Remote = true, Dou = new DouOptions { Categories = [".NET"] } };

        var result = await new DouSource().FetchAsync(profile, http);

        Assert.Equal(2, fake.Requests.Count); // main feed + the same query with "бронювання"
        var a = result[0];
        Assert.Equal("Senior .NET Developer", a.Title);
        Assert.Equal("Acme", a.Company);
        Assert.Equal("від $6000", a.Salary);
        Assert.Equal("Київ, віддалено", a.Location);
        Assert.Equal("https://jobs.dou.ua/companies/acme/vacancies/1/", a.Url);
        Assert.True(a.Reservation); // from the reserved feed
        Assert.True(a.RemoteFetch);

        var b = result[1];
        Assert.Equal("R&D Engineer", b.Title);
        Assert.Equal("Beta", b.Company);
        Assert.Equal("", b.Location);
        Assert.True(b.Reservation); // from the description text
    }

    [Fact]
    public async Task Dou_with_reservation_profile_asks_once_and_marks_everything()
    {
        var feed = Rss(("QA в Acme", "https://jobs.dou.ua/companies/acme/vacancies/3/", ""));
        var (http, fake) = FakeHttp.Create((_, _) => feed);
        var profile = new Profile { Id = "p", Reservation = true };

        var result = await new DouSource().FetchAsync(profile, http);

        Assert.Single(fake.Requests);
        Assert.Contains("search=бронювання", fake.Requests[0]);
        Assert.True(result.Single().Reservation);
    }

    [Fact]
    public async Task Djinni_splits_role_and_company()
    {
        var feed = Rss(
            ("Senior .NET Developer at Acme", "https://djinni.co/jobs/1-senior-net/", "<p>Text</p>"),
            ("Middle C# розробник в Бета", "https://djinni.co/jobs/2-middle/", "бронювання надаємо"),
            ("Lead Engineer", "https://djinni.co/jobs/3-lead/", ""));
        var (http, _) = FakeHttp.Create((_, _) => feed);
        var profile = new Profile { Id = "p", Remote = true, Djinni = new DjinniOptions { PrimaryKeywords = [".NET"] } };

        var result = await new DjinniSource().FetchAsync(profile, http);

        Assert.Equal(("Senior .NET Developer", "Acme"), (result[0].Title, result[0].Company));
        Assert.Equal(("Middle C# розробник", "Бета"), (result[1].Title, result[1].Company));
        Assert.Equal(("Lead Engineer", ""), (result[2].Title, result[2].Company));
        Assert.True(result[1].Reservation);
        Assert.Equal("віддалено", result[0].Location);
    }

    [Fact(Skip = "Known issue (docs/redesign-plan.md, audit): a company name containing \" at \" is cut")]
    public async Task Djinni_keeps_company_names_containing_at()
    {
        var feed = Rss(("Developer at Look at Me", "https://djinni.co/jobs/4/", ""));
        var (http, _) = FakeHttp.Create((_, _) => feed);

        var v = (await new DjinniSource().FetchAsync(new Profile { Id = "p" }, http)).Single();

        Assert.Equal(("Developer", "Look at Me"), (v.Title, v.Company));
    }

    [Fact]
    public async Task Robota_builds_urls_salary_rubrics_and_reservation()
    {
        const string json = """
            {"data":{"publishedVacancies":{"totalCount":2,"items":[
              {"id":"111","title":"Пайщик","company":{"id":"42","name":" ТОВ Дрон "},"city":{"name":"Київ"},
               "salary":{"amount":0,"amountFrom":30000,"amountTo":40000},"firstPublishedAt":"2026-11-10T10:00:00+02:00",
               "badges":[{"name":"Бронирование сотрудников"}],"fullDescription":"<p>Навчаємо</p>",
               "subrubrics":[{"rubric":{"name":"Виробництво - Монтажники"}},{"rubric":{"name":"Виробництво - Збирачі"}}]},
              {"id":"222","title":".NET Developer","company":null,"city":null,
               "salary":{"amount":0,"amountFrom":0,"amountTo":0},"firstPublishedAt":null,
               "badges":[],"fullDescription":"","subrubrics":[]}
            ]}}}
            """;
        var (http, fake) = FakeHttp.Create((_, _) => json);
        var profile = new Profile { Id = "p", Robota = new RobotaOptions { Keywords = ["пайщик"], RegionId = "1" } };

        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // the server container runs invariant
        try
        {
            var result = await new RobotaSource().FetchAsync(profile, http);

            Assert.Single(fake.Requests); // 2 items < 40 -> no second page
            var a = result[0];
            Assert.Equal("https://robota.ua/company42/vacancy111", a.Url);
            Assert.Equal("ТОВ Дрон", a.Company);
            Assert.Equal("Київ", a.Location);
            Assert.Equal("30,000–40,000 грн", a.Salary);
            Assert.Equal(["Виробництво"], a.Rubrics);
            Assert.True(a.Reservation);
            Assert.Equal(" Навчаємо ", a.Text);

            var b = result[1];
            Assert.Equal("https://robota.ua/vacancy222", b.Url);
            Assert.Equal("", b.Salary);
            Assert.Null(b.Published);
            Assert.False(b.Reservation);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Robota_reports_graphql_errors()
    {
        var (http, _) = FakeHttp.Create((_, _) => """{"errors":[{"message":"bad filter"}]}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new RobotaSource().FetchAsync(new Profile { Id = "p" }, http));

        Assert.Contains("bad filter", ex.Message);
    }

    [Fact]
    public async Task Work_parses_cards()
    {
        const string html = """
            <html><body>
            <div class="card card-hover">
              <h2><a href="/jobs/7944789/" title="Пайщик, вакансія від 15 липня 2026">Пайщик &amp; збирач</a></h2>
              <div><span class="glyphicon glyphicon-hryvnia"></span><span class="strong-600">30&nbsp;000 – 40&nbsp;000 грн</span></div>
              <div><span class="glyphicon glyphicon-company"></span><span class="strong-600">ТОВ Дрон</span> <span>Київ,</span></div>
            </div>
            <div class="card">
              <h2><a href="/ru/jobs/123/" title="QA">QA</a></h2>
            </div>
            <h2><a href="/employer/1/">Not a job</a></h2>
            </body></html>
            """;
        var (http, fake) = FakeHttp.Create((_, _) => html);
        var profile = new Profile { Id = "p", Work = new WorkOptions { Keywords = "пайщик" } };

        var result = await new WorkSource().FetchAsync(profile, http);

        Assert.Equal("https://www.work.ua/jobs-пайщик/", fake.Requests.Single());
        Assert.Equal(2, result.Count);
        var a = result[0];
        Assert.Equal("https://www.work.ua/jobs/7944789/", a.Url);
        Assert.Equal("Пайщик & збирач", a.Title);
        Assert.Equal("ТОВ Дрон", a.Company);
        Assert.Equal("Київ", a.Location);
        Assert.Equal(new SalaryInfo(30000, 40000, "UAH"), SalaryParser.Parse(a.Salary));
        Assert.Equal(new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.FromHours(2)), a.Published);
        Assert.Null(a.Reservation); // list page doesn't say

        Assert.Equal("https://www.work.ua/jobs/123/", result[1].Url);
        Assert.Null(result[1].Published);
    }
}
