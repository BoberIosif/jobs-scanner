namespace JobsScanner.Tests;

public class FilterRulesTests
{
    private const string Md = """
        # Filter rules
        Intro for humans, not sent anywhere.

        ## global
        User context.

        ## ai
        Keep easy AI jobs.

        ## drones
        Keep soldering.

        ## empty
        """;

    [Fact]
    public void Parses_global_and_profile_sections()
    {
        var r = FilterRules.Parse(Md);

        Assert.Equal("User context.", r.Global);
        Assert.Equal(["ai", "drones"], r.Profiles.Keys.Order());
        Assert.Equal("Keep easy AI jobs.", r.Profiles["ai"]);
        Assert.False(r.Has("empty"));
        Assert.False(r.Has("browse"));
    }

    [Fact]
    public void Version_changes_only_for_the_edited_profile()
    {
        var a = FilterRules.Parse(Md);
        var b = FilterRules.Parse(Md.Replace("Keep soldering.", "Keep soldering and assembly."));
        var c = FilterRules.Parse(Md.Replace("User context.", "Other context."));

        Assert.Equal(12, a.VersionOf("ai").Length);
        Assert.Equal(a.VersionOf("ai"), b.VersionOf("ai"));
        Assert.NotEqual(a.VersionOf("drones"), b.VersionOf("drones"));
        Assert.NotEqual(a.VersionOf("ai"), c.VersionOf("ai")); // global applies to everyone
    }

    [Fact]
    public void Version_does_not_depend_on_line_endings()
    {
        var lf = FilterRules.Parse(Md.Replace("\r\n", "\n"));
        var crlf = FilterRules.Parse(Md.Replace("\r\n", "\n").Replace("\n", "\r\n"));

        Assert.Equal(lf.VersionOf("ai"), crlf.VersionOf("ai"));
        Assert.DoesNotContain('\r', crlf.Global);
    }

    [Fact]
    public void Repository_rules_file_has_every_reported_profile()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, FilterRules.FileName))) dir = Path.GetDirectoryName(dir)!;

        var r = FilterRules.Load(dir);

        Assert.NotEmpty(r.Global);
        foreach (var id in new[] { "dotnet-all", "ai", "embedded" }) Assert.True(r.Has(id), id);
    }
}
