using System.Runtime.InteropServices;
using Kright.Services;
using Xunit;
using InputLanguage = Kright.Services.InputLanguage;

namespace Kright.Tests;

// Russian as a third layout: which reading wins, and that nothing changes while it is off.
public class LayoutChooserTests
{
    private static readonly AutoFixOptions Opts =
        new(new HashSet<string>(), new HashSet<string>(), MinLettersUnknown: 5, MinConfidence: 0.85);

    private static string? Fix(string typed, string uk, string ru, string context)
    {
        var readings = new[] { ("uk", uk), ("ru", ru) }.Select(x => new Reading(x.Item1, x.Item2,
            WordDecider.Decide(typed, x.Item2, "en", x.Item1, Opts, WordRanks.Embedded))).ToList();
        int i = LayoutChooser.PickFix(readings, context, WordRanks.Embedded);
        return i < 0 ? null : readings[i].Lang;
    }

    [Theory]
    [InlineData("ghbdtn", "привет", "привет", "uk", "ru")]   // Russian word, Ukrainian context
    [InlineData("ghbdsn", "привіт", "привыт", "ru", "uk")]   // and the other way round
    [InlineData("hs,f", "ріба", "рыба", "uk", "ru")]
    [InlineData("hb,f", "риба", "риба", "ru", "uk")]
    [InlineData("nskmrb", "тільки", "тылькы", "ru", "uk")]
    [InlineData("ckjdj", "слово", "слово", "uk", "uk")]      // spelled alike: the context decides
    [InlineData("ckjdj", "слово", "слово", "ru", "ru")]
    public void PicksTheLanguageOfTheWord(string typed, string uk, string ru, string context, string expected)
        => Assert.Equal(expected, Fix(typed, uk, ru, context));

    [Fact]
    public void LeavesEnglishAlone() => Assert.Null(Fix("hello", "руддщ", "руддщ", "ru"));

    [Theory]
    [InlineData("руддщ", "hello", true)]
    [InlineData("привет", "ghbdtn", false)]
    [InlineData("рыба", "hs,f", false)]
    public void EnglishTypedOnRussian(string typed, string alt, bool fix)
        => Assert.Equal(fix, WordDecider.Decide(typed, alt, "ru", "en", Opts, WordRanks.Embedded).Convert);

    private static InputLanguage L(int langId, string name) => new(new IntPtr(langId), name, langId, false);
    private static readonly InputLanguage Ru = L(0x419, "RU"), En = L(0x409, "EN"), Uk = L(0x422, "UK");

    private static string Set(bool russian, params InputLanguage[] installed) => string.Join(" ",
        LanguageManager.ConversionSet(LanguageManager.Allowed(installed.ToList(), russian), l => l.IsEnglish).Select(l => l.Name));

    [Fact]
    public void RussianIsIgnoredUntilSwitchedOn()
    {
        Assert.Equal("EN UK", Set(false, Ru, En, Uk)); // even when it comes first in Windows
        Assert.Equal("EN UK RU", Set(true, Ru, En, Uk));
        Assert.Equal("EN UK", Set(true, En, Uk));      // switched on, not installed
        Assert.Equal("", Set(false, En, Ru));          // no pair to convert between
        Assert.Equal("EN RU", Set(true, En, Ru));
        Assert.False(new AppSettings().RussianEnabled);
    }
}

/// <summary>Against real Windows layouts. Loads Ukrainian and Russian for this process
/// and takes them away again; the setting is changed in memory only.</summary>
[CollectionDefinition("layouts", DisableParallelization = true)]
public class LayoutsCollection { }

[Collection("layouts")]
public class RussianOnRealLayoutsTests : IDisposable
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadKeyboardLayout(string id, uint flags);
    [DllImport("user32.dll")] private static extern bool UnloadKeyboardLayout(IntPtr hkl);

    private readonly bool _was = AppSettings.Current.RussianEnabled;
    private readonly List<IntPtr> _loaded = new();
    private readonly bool _ready;

    public RussianOnRealLayoutsTests()
    {
        var before = LanguageManager.Enabled();
        foreach (var (id, lang) in new[] { ("00000422", 0x422), ("00000419", 0x419) })
            if (before.All(l => l.LangId != lang)) _loaded.Add(LoadKeyboardLayout(id, 0x80 /* KLF_NOTELLSHELL */));
        var now = LanguageManager.Enabled();
        _ready = now.Any(l => l.IsEnglish) && now.Any(l => l.LangId == 0x422) && now.Any(l => l.IsRussian);
    }

    public void Dispose()
    {
        AppSettings.Current.RussianEnabled = _was;
        foreach (var h in _loaded) UnloadKeyboardLayout(h);
    }

    private static string? Convert(string word) => LayoutConverter.ConvertWord(word)?.Converted;

    [Fact]
    public void HotkeyOnOldText()
    {
        if (Environment.GetEnvironmentVariable("CI") != null) Assert.True(_ready, "layouts did not load");
        if (!_ready) return;

        AppSettings.Current.RussianEnabled = false;
        Assert.Equal("привіт", Convert("ghbdsn"));
        Assert.Equal("ріба", Convert("hs,f"));

        AppSettings.Current.RussianEnabled = true;
        Assert.Equal("привіт", Convert("ghbdsn"));
        Assert.Equal("рыба", Convert("hs,f"));
        Assert.Equal("hs,f", Convert("рыба"));
    }

    /// <summary>"hs,f" → рыба → ріба → back to what was typed.</summary>
    [Fact]
    public void HotkeyGoesRoundThreeLayouts_AndFlipsTwo()
    {
        if (!_ready) return;
        var all = LanguageManager.Enabled();
        IntPtr en = all.First(l => l.IsEnglish).Hkl;

        AppSettings.Current.RussianEnabled = true;
        Assert.Equal(new[] { "рыба", "ріба", "hs,f", "рыба" }, Rounds("HS\u00BCF", en, 4));
        Assert.Equal(new[] { "привет", "ghbdtn" }, Rounds("GHBDTN", en, 2)); // alike in both: shown once
        AppSettings.Current.RussianEnabled = false;
        Assert.Equal(new[] { "ріба", "hs,f", "ріба" }, Rounds("HS\u00BCF", en, 3));
    }

    private static string[] Rounds(string keys, IntPtr from, int presses)
    {
        var e = new AutoFixEngine();
        IReadOnlyList<IntPtr> seen = new[] { from };
        var shown = new List<string>();
        for (int i = 0; i < presses; i++)
        {
            var next = e.NextReading(keys, seen)!.Value;
            shown.Add(next.Text);
            seen = next.Seen;
        }
        return shown.ToArray();
    }
}
