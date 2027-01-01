using Kright.Services;
using Xunit;

namespace Kright.Tests;

public class HelpTests
{
    [Theory]
    [InlineData("хоткей", "hotkey")]
    [InlineData("гра", "games")]
    [InlineData("в іграх", "games")]
    [InlineData("utm", "paste")]
    [InlineData("лапки", "paste")]
    [InlineData("без форматування", "paste")]
    [InlineData("скасувати", "undo")]
    [InlineData("пароль", "english")]
    [InlineData("excel", "sheets")]
    [InlineData("pdf", "pdf")]
    [InlineData("склеїти рядки", "pdf")]
    [InlineData("таблиця", "sheets")]
    [InlineData("автозапуск", "startup")]
    [InlineData("словник", "dict")]
    [InlineData("великі літери", "case")]
    [InlineData("виділений текст", "selection")]
    [InlineData("shift", "doubleshift")]
    [InlineData("приватність", "privacy")]
    [InlineData("прокрутка", "scroll")]
    [InlineData("адміністратор", "admin")]
    [InlineData("оновити", "update")]
    [InlineData("не виправляє", "notfixed")]
    public void Search_PutsTheRightTopicNearTheTop(string query, string id)
        => Assert.Contains(id, HelpContent.Search(query).Take(3).Select(t => t.Id));

    [Fact]
    public void Search_EveryWordMustMatch_EmptyShowsAll()
    {
        Assert.Empty(HelpContent.Search("хоткей абракадабра"));
        Assert.Equal(HelpContent.Topics.Count, HelpContent.Search("  ").Count);
    }

    [Fact]
    public void Topics_AreWellFormed()
    {
        var pages = new[] { "overview", "autofix", "dict", "apps", "layout", "text", "scroll", "system" };
        Assert.Equal(HelpContent.Topics.Count, HelpContent.Topics.Select(t => t.Id).Distinct().Count());
        foreach (var t in HelpContent.Topics)
        {
            Assert.True(t.Page is null || pages.Contains(t.Page), t.Id);
            Assert.DoesNotContain('\u2014', t.Title + t.Body);
            Assert.True(t.Body.Count(c => c == '`') % 2 == 0, t.Id);
            // Words inside backticks or braces must be known placeholders.
            string rest = t.Body.Replace("{hotkey}", "").Replace("{paste}", "").Replace("{case}", "");
            Assert.DoesNotContain('{', rest);
        }
        // A group is one block in the menu, not several.
        var groups = HelpContent.Topics.Select(t => t.Group).ToList();
        Assert.Equal(groups.Distinct().Count(), 1 + groups.Zip(groups.Skip(1)).Count(p => p.First != p.Second));
        foreach (var page in pages.Append("detect"))
            Assert.Contains(HelpContent.Topics, t => t.Id == HelpContent.ForPage(page));
    }
}
