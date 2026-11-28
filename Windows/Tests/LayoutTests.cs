using Kright.Services;
using Xunit;

namespace Kright.Tests;

// Pure-logic tests — no Win32/UIA/keyboard-layout calls needed.

public class LayoutConverterTests
{
    [Theory]
    [InlineData('ש', true)]
    [InlineData('ת', true)]
    [InlineData('א', true)]
    [InlineData('a', false)]
    [InlineData('5', false)]
    public void IsHebrew_DetectsHebrewBlock(char c, bool expected)
        => Assert.Equal(expected, LayoutConverter.IsHebrew(c));

    [Theory]
    [InlineData('a', true)]
    [InlineData('z', true)]
    [InlineData('Z', true)]
    [InlineData('ש', false)]
    [InlineData('5', false)]
    [InlineData(' ', false)]
    public void IsLatin_DetectsAsciiLetters(char c, bool expected)
        => Assert.Equal(expected, LayoutConverter.IsLatin(c));
}

public class LanguageModelTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    [InlineData("ru")]
    [InlineData("uk")]
    [InlineData("bg")]
    [InlineData("sr")]
    [InlineData("mk")]
    [InlineData("el")]
    [InlineData("fa")]
    [InlineData("hy")]
    [InlineData("ka")]
    public void BundledModel_Exists(string code)
        => Assert.True(LanguageModelData.ByLang.ContainsKey(code));

    [Fact]
    public void Models_ScoreRealWordsHigherThanRandom()
    {
        var ru = BigramModel.FromEntry(LanguageModelData.ByLang["ru"]);
        Assert.True(ru.Score("мама") > ru.Score("ъыь"));

        var he = BigramModel.FromEntry(LanguageModelData.ByLang["he"]);
        Assert.True(he.Score("שלום") > he.Score("ךךךך"));
    }
}

// Hebrew final-form letters appear on the same physical keys as punctuation.
// IsHebrew must recognise them correctly so the conversion direction is set right.
public class LayoutConverterPunctuationTests
{
    [Theory]
    [InlineData('ף', true)]   // Final Pe   — semicolon key in Hebrew
    [InlineData('ת', true)]   // Tav        — comma key in Hebrew
    [InlineData('ץ', true)]   // Final Tsade — period key in Hebrew
    [InlineData('ם', true)]   // Final Mem  — O key in Hebrew
    [InlineData('ן', true)]   // Final Nun  — I key in Hebrew
    [InlineData('ך', true)]   // Final Kaf  — L key in Hebrew
    [InlineData('נ', true)]   // Nun        — B key in Hebrew
    public void IsHebrew_FinalLetters(char c, bool expected)
        => Assert.Equal(expected, LayoutConverter.IsHebrew(c));

    // ASCII punctuation produced by the same physical keys in the Hebrew layout
    // must NOT be detected as Hebrew — they indicate a layout mismatch, not Hebrew input.
    [Theory]
    [InlineData(',')]   // apostrophe key in Hebrew → comma (convert back to ')
    [InlineData('.')]   // slash key in Hebrew → period (convert back to /)
    [InlineData(';')]   // backtick key in Hebrew → semicolon (convert back to `)
    public void IsHebrew_AsciiPunctuation_IsFalse(char c)
        => Assert.False(LayoutConverter.IsHebrew(c));
}

public class LanguageManagerTests
{
    [Theory]
    [InlineData("en", true)]
    [InlineData("EN", true)]
    [InlineData("fr", true)]
    [InlineData("de", true)]
    [InlineData("es", true)]
    [InlineData("", true)]      // unknown → don't disrupt
    public void IsLatinLanguage_LatinScripts(string code, bool expected)
        => Assert.Equal(expected, LanguageManager.IsLatinLanguage(code));

    [Theory]
    [InlineData("he")]
    [InlineData("iw")]
    [InlineData("ar")]
    [InlineData("fa")]
    [InlineData("ru")]
    [InlineData("uk")]
    [InlineData("el")]
    [InlineData("hy")]
    [InlineData("ka")]
    [InlineData("zh")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("th")]
    [InlineData("hi")]
    public void IsLatinLanguage_NonLatinScripts(string code)
        => Assert.False(LanguageManager.IsLatinLanguage(code));
}

public class HotkeyNameTests
{
    [Theory]
    [InlineData(0u, 0x21u, "PageUp")]
    [InlineData(0u, 0x7Bu, "F12")]
    [InlineData(0x0003u, 0x4Bu, "Ctrl+Alt+K")] // MOD_ALT | MOD_CONTROL
    public void Describe_NamesKeys(uint mods, uint vk, string expected)
        => Assert.Equal(expected, HotkeyManager.Describe(mods, vk));

    [Theory]
    [InlineData(0x21u, true)]  // PageUp, as in dotSwitcher
    [InlineData(0x2Du, true)]  // Insert
    [InlineData(0x70u, true)]  // F1
    [InlineData(0x41u, false)] // A: would eat a letter
    [InlineData(0x20u, false)] // Space
    [InlineData(0x0Du, false)] // Enter
    public void AllowsNoModifier_OnlyNonTypingKeys(uint vk, bool expected)
        => Assert.Equal(expected, HotkeyManager.AllowsNoModifier(vk));
}

public class CaretWordTests
{
    [Theory]
    [InlineData("Gthtdshrf", "Gthtdshrf", "")]
    [InlineData("Gthtdshrf ", "Gthtdshrf", " ")]
    [InlineData("Привіт ghbdsn", "ghbdsn", "")]
    [InlineData("Привіт ghbdsn  ", "ghbdsn", "  ")]
    [InlineData("    rf;e", "rf;e", "")]           // ж typed as ';' stays inside the word
    public void SplitTail_TakesOnlyTheWordBeforeTheCaret(string line, string word, string trailing)
    {
        Assert.True(CaretWordFixer.SplitTail(line, out var w, out var t));
        Assert.Equal(word, w);
        Assert.Equal(trailing, t);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void SplitTail_NoWord(string line)
        => Assert.False(CaretWordFixer.SplitTail(line, out _, out _));
}
