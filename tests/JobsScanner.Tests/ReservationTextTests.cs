namespace JobsScanner.Tests;

public class ReservationTextTests
{
    [Theory]
    [InlineData("Надаємо бронювання працівників від мобілізації")]
    [InlineData("Можливе бронювання для критично важливих посад")]
    [InlineData("Офіційне працевлаштування, бронь")]
    [InlineData("Забронюємо від мобілізації")]
    [InlineData("Предоставляем бронирование сотрудников")]
    [InlineData("We offer reservation from mobilization")]
    [InlineData("Military deferment is available")]
    [InlineData("<p>Компанія <b>надає бронювання</b></p>")]
    public void Detects_offer(string text)
    {
        Assert.True(ReservationText.Mentions(text));
    }

    [Theory]
    [InlineData("Бронювання готелів та квитків для відряджень")]
    [InlineData("Не надаємо бронювання")]
    [InlineData("Робота без бронювання")]
    [InlineData("Бронювання не передбачене")]
    [InlineData("Бронювання відсутнє")]
    [InlineData("Збирання броньованих автомобілів")]
    [InlineData("Ремонт броньованої техніки")]
    [InlineData("Звичайна вакансія без згадок")]
    [InlineData("")]
    [InlineData(null)]
    public void Ignores_booking_negation_and_armor(string? text)
    {
        Assert.False(ReservationText.Mentions(text));
    }

    [Fact]
    public void Plain_strips_double_encoded_html_and_collapses_whitespace()
    {
        var plain = ReservationText.Plain("&amp;lt;p&amp;gt;Hello&amp;lt;/p&amp;gt;\n\n  <b>world</b>&nbsp;!");

        Assert.Equal(" Hello world !", plain);
    }
}
