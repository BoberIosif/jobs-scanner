namespace JobsScanner.Tests;

public class VacancyKeysTests
{
    [Theory]
    [InlineData("Senior .NET Developer", "seniornetdeveloper")]
    [InlineData("R&D Engineer", "rndengineer")]
    [InlineData("C#/.NET (Middle+)", "cnetmiddle")]
    [InlineData("  ", "")]
    public void Normalize_keeps_only_letters_and_digits(string input, string expected)
    {
        Assert.Equal(expected, VacancyKeys.Normalize(input));
    }

    [Theory]
    [InlineData("Senior C#/.NET Engineer (Remote)", "senior csharp dotnet developer")]
    [InlineData("Senior .NET Developer", "senior dotnet developer")]
    [InlineData("Sr. .NET розробник, віддалено", "senior dotnet developer")]
    [InlineData("C++ Programmer (Kyiv, hybrid)", "cpp developer")]
    [InlineData("Інженер-програміст STM32", "developer stm32")]
    [InlineData("Пайщик / збирач FPV", "пайщик збирач fpv")]
    public void TitleWords_folds_synonyms_and_drops_noise(string input, string expected)
    {
        Assert.Equal(expected, VacancyKeys.TitleWords(input));
    }

    [Theory]
    [InlineData("Middle Full-Stack Engineer (.Net + React)", "Middle Full-Stack Engineer (React and .Net)", true)]
    [InlineData("Агент підтримки відеочат", "Агент відео-чат підтримки", true)]
    [InlineData("Молодший спеціаліст з обліку", "Спеціаліст з обліку", false)]
    [InlineData("Провідний інженер-технолог", "Інженер-технолог", false)]
    [InlineData("Support Engineer (4745)", "Support Engineer (4747)", false)]
    [InlineData("Senior .NET Developer", "Lead .NET Developer", false)]
    public void SameLevelAndNumbers_guards_fuzzy_matches(string a, string b, bool expected)
    {
        Assert.Equal(expected, VacancyKeys.SameLevelAndNumbers(VacancyKeys.TitleWords(a), VacancyKeys.TitleWords(b)));
    }

    [Theory]
    [InlineData("ТОВ «Дрон»", "дрон")]
    [InlineData("Дрон LLC", "дрон")]
    [InlineData("SoftServe Inc.", "softserve")]
    [InlineData("Acme Sp. z o.o.", "acme")]
    [InlineData("ФОП Іваненко", "іваненко")]
    [InlineData("ТОВ", "тов")]   // nothing but a legal form: keep it rather than an empty key
    [InlineData("", "")]
    public void CompanyKey_drops_legal_forms(string input, string expected)
    {
        Assert.Equal(expected, VacancyKeys.CompanyKey(input));
    }
}
