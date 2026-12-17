namespace JobsScanner.Tests;

public class SalaryParserTests
{
    [Theory]
    // DOU
    [InlineData("$1500–2500", 1500, 2500, "USD")]
    [InlineData("від $6000", 6000, null, "USD")]
    [InlineData("до $5000", null, 5000, "USD")]
    [InlineData("від&nbsp;$6000", 6000, null, "USD")]
    [InlineData("$3k–4k", 3000, 4000, "USD")]
    // robota (FormatSalary output in invariant and uk-UA cultures)
    [InlineData("50,000–70,000 грн", 50000, 70000, "UAH")]
    [InlineData("50 000–70 000 грн", 50000, 70000, "UAH")]
    [InlineData("від 30 000 грн", 30000, null, "UAH")]
    [InlineData("35 000 грн", 35000, 35000, "UAH")]
    // work.ua
    [InlineData("30 000 – 40 000 грн", 30000, 40000, "UAH")]
    [InlineData("25 000 грн", 25000, 25000, "UAH")]
    // other currencies / spellings
    [InlineData("€2000–3000", 2000, 3000, "EUR")]
    [InlineData("up to 4000 USD", null, 4000, "USD")]
    public void Parses_known_formats(string text, int? min, int? max, string currency)
    {
        var s = SalaryParser.Parse(text);

        Assert.NotNull(s);
        Assert.Equal(min, (int?)s.Min);
        Assert.Equal(max, (int?)s.Max);
        Assert.Equal(currency, s.Currency);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("за домовленістю")]
    [InlineData("1500–2500")] // no currency
    [InlineData("$")]          // no number
    public void Returns_null_without_currency_and_number(string? text)
    {
        Assert.Null(SalaryParser.Parse(text));
    }

    [Fact]
    public void Range_is_ordered_even_when_written_backwards()
    {
        var s = SalaryParser.Parse("$2500–1500")!;

        Assert.Equal(1500, s.Min);
        Assert.Equal(2500, s.Max);
    }

    [Fact]
    public void Clean_normalizes_space_lookalikes()
    {
        Assert.Equal("від $6000", SalaryParser.Clean("  від&nbsp;$6000 "));
        Assert.Equal("1 000", SalaryParser.Clean("1 000"));
    }
}
