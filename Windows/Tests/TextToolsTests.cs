using Kright.Services;
using Xunit;

namespace Kright.Tests;

public class TextToolsTests
{
    private static string Clean(string s) => TextCleaner.Clean(s, typography: true, trackers: true);

    [Theory]
    [InlineData("\u00abКиїв\u00bb \u2014 \u201cstolytsia\u201d", "\"Київ\" \u2013 \"stolytsia\"")]
    [InlineData("м\u2019ясо, сім\u02bcя", "м'ясо, сім'я")]
    [InlineData("10\u00a0000  грн \u200b", "10 000 грн ")]
    [InlineData("    код  тут   \r\n\tдалі", "    код тут\r\n\tдалі")]                 // indentation stays
    [InlineData("a\t\tb", "a\t\tb")]                                                    // empty cells stay
    [InlineData("{ \"name\": \"ТОВ \u00abНетпік\u00bb\" }", "{ \"name\": \"ТОВ \u00abНетпік\u00bb\" }")] // JSON stays valid
    [InlineData("<img alt=\"ТОВ \u00abНетпік\u00bb\" src=\"a.png\">", "<img alt=\"ТОВ \u00abНетпік\u00bb\" src=\"a.png\">")]
    [InlineData("<b>\u00abтак\u00bb</b>", "<b>\"так\"</b>")]
    public void Typography(string s, string expected) => Assert.Equal(expected, Clean(s));

    [Theory]
    [InlineData("https://a.ua/x?utm_source=fb&utm_medium=cpc", "https://a.ua/x")]
    [InlineData("https://a.ua/x?page=2&utm_source=fb&sort=price#top", "https://a.ua/x?page=2&sort=price#top")]
    [InlineData("https://a.ua/x?utm_source=fb&amp;page=2", "https://a.ua/x?page=2")]
    [InlineData("Дивись https://a.ua/x?srsltid=Afm.", "Дивись https://a.ua/x.")]
    [InlineData("\u00abhttps://a.ua/?gclid=1\u00bb", "\"https://a.ua/\"")]
    [InlineData("https://a.ua/x?q=utm_source", "https://a.ua/x?q=utm_source")]
    public void Trackers(string s, string expected) => Assert.Equal(expected, Clean(s));

    [Fact]
    public void Options_CanBeOff()
        => Assert.Equal("\u00abа\u00bb https://a.ua/?utm_source=x",
            TextCleaner.Clean("\u00abа\u00bb  https://a.ua/?utm_source=x", typography: false, trackers: false));

    // ---- letter case ----

    [Fact]
    public void Case_GoesRound_AndKeepsBrands()
    {
        Assert.Equal(new[] { "Купити iPhone та SEO", "купити iphone та seo", "КУПИТИ IPHONE ТА SEO" },
            CaseCycle.Forms("купити iPhone Та SEO"));
        Assert.Equal(new[] { "привіт", "ПРИВІТ", "Привіт" }, CaseCycle.Forms("Привіт"));
        Assert.Equal(new[] { "Великі літери. Далі", "великі літери. далі", "ВЕЛИКІ ЛІТЕРИ. ДАЛІ" },
            CaseCycle.Forms("ВЕЛИКІ ЛІТЕРИ. ДАЛІ"));
        Assert.Equal(new[] { "Привіт", "ПРИВІТ", "привіт" }, CaseCycle.Forms("привіт"));
        Assert.Equal("Один\nДва 2.0 тест", CaseCycle.Forms("один\nдва 2.0 Тест")[0]);
        Assert.Single(CaseCycle.Forms("123"));
    }

    // ---- can anything be selected? ----

    [Fact]
    public void Selection_IsRuledOut_AfterTypingAndPlainClicks()
    {
        var g = new SelectionGuess();
        Assert.True(g.Possible);                 // just started: unknown
        g.Key('A', false, false); Assert.False(g.Possible);
        g.Key('A', false, true); Assert.True(g.Possible);    // Ctrl+A
        g.Key('C', false, true); Assert.True(g.Possible);    // copying keeps it
        g.Key(0x25, false, false); Assert.False(g.Possible); // Left
        g.Key(0x25, true, true); Assert.True(g.Possible);    // Ctrl+Shift+Left

        g.MouseDown(10, 10, 5000, false); g.MouseUp(11, 10);
        Assert.False(g.Possible);
        g.MouseDown(10, 10, 5300, false); g.MouseUp(10, 10); // double click
        Assert.True(g.Possible);
        g.MouseDown(10, 10, 9000, false); g.MouseUp(90, 10); // drag
        Assert.True(g.Possible);
        g.MouseDown(10, 10, 15000, false); g.MouseUp(10, 10);
        g.MenuOpened(); g.MouseDown(40, 90, 17000, false); g.MouseUp(40, 90); // right click, "Select all"
        Assert.True(g.Possible);
        g.MouseDown(10, 10, 20000, true); g.MouseUp(10, 10); // Shift+click
        Assert.True(g.Possible);
    }
}
