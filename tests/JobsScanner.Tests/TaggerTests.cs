namespace JobsScanner.Tests;

public sealed class TaggerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"tags-{Guid.NewGuid():N}.json");

    public TaggerTests()
    {
        File.WriteAllText(_path, """
            {
              "tags": [
                { "id": "sales", "label": "продажі", "kind": "bad", "title": ["продаж", "sales"], "text": [] },
                { "id": "calls", "label": "дзвінки", "kind": "bad", "title": [], "text": ["холодн\\w*\\s+дзвінк"] },
                { "id": "english", "label": "англ", "kind": "info", "latin": true }
              ]
            }
            """);
    }

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void Title_rules_look_at_the_title_only()
    {
        var tagger = Tagger.Load(_path);

        Assert.Equal(["sales"], tagger.Tag(V("Менеджер з продажу", "Опис")));
        Assert.Empty(tagger.Tag(V("Оператор", "Знання продажів буде плюсом")));
    }

    [Fact]
    public void Text_rules_look_at_title_and_description()
    {
        var tagger = Tagger.Load(_path);

        Assert.Contains("calls", tagger.Tag(V("Оператор", "Робота: холодні дзвінки по базі")));
    }

    [Fact]
    public void Latin_rule_tags_english_titles_but_not_short_or_cyrillic_ones()
    {
        var tagger = Tagger.Load(_path);

        Assert.Contains("english", tagger.Tag(V("Customer Support Specialist", "")));
        Assert.DoesNotContain("english", tagger.Tag(V("QA", "")));
        Assert.DoesNotContain("english", tagger.Tag(V("Розробник .NET (C#)", "")));
    }

    [Fact]
    public void Missing_file_means_no_tags()
    {
        var tagger = Tagger.Load(_path + ".missing");

        Assert.Empty(tagger.Rules);
        Assert.Empty(tagger.Tag(V("Sales manager", "")));
    }

    private static Vacancy V(string title, string text) =>
        new() { Source = "test", Url = "https://x", Title = title, Text = text };
}
