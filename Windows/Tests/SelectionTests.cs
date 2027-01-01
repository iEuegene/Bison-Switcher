using Kright.Services;
using Xunit;

namespace Kright.Tests;

public class SelectionTests
{
    private const string En = "qwertyuiop[]asdfghjkl;'zxcvbnm,./", Uk = "йцукенгшщзхїфівапролджєячсмитьбю.";
    private static readonly IntPtr EnHkl = (IntPtr)1, UkHkl = (IntPtr)2;
    private static readonly AutoFixOptions Opts = new(new HashSet<string>(), new HashSet<string>(), 5, 0.85);

    private static string Map(string s, string a, string b) => string.Concat(s.Select(c =>
    {
        int i = a.IndexOf(char.ToLowerInvariant(c));
        return i < 0 ? c : char.IsUpper(c) ? char.ToUpperInvariant(b[i]) : b[i];
    }));

    private static Flipped? Flip(string w)
    {
        int latin = w.Count(LayoutConverter.IsLatin), letters = w.Count(char.IsLetter);
        if (letters == 0 || latin * 2 == letters) return null;
        return latin * 2 > letters ? new Flipped(Map(w, En, Uk), "en", "uk", UkHkl)
                                   : new Flipped(Map(w, Uk, En), "uk", "en", EnHkl);
    }

    private static string? Run(string s) => SelectionConverter.Convert(s, Flip, Opts, WordRanks.Embedded)?.Text;

    [Theory]
    [InlineData("ghbdsn", "привіт")]
    [InlineData("Ghbdsn zr cghfdb", "Привіт як справи")]
    [InlineData("z ghbdsn", "я привіт")]                             // the short neighbour goes along
    [InlineData("надішли pdsn до обіду", "надішли звіт до обіду")]   // right words stay
    [InlineData("дивись title на сторінці ghbdsn", "дивись title на сторінці привіт")]
    [InlineData("перевір https://site.ua/blog ghbdsn", "перевір https://site.ua/blog привіт")]
    [InlineData("(ghbdsn)", "(привіт)")]
    [InlineData("ghbdsn NFR iNfr", "привіт NFR iNfr")] // "nfr" = "так", but capitals mean a name
    [InlineData("ghbdsn\r\n\tcdsn", "привіт\r\n\tсвіт")]
    public void OnlyWrongWordsChange(string typed, string expected) => Assert.Equal(expected, Run(typed));

    [Theory]
    [InlineData("руку", "here")]   // both are words: the user asked, so it flips
    [InlineData("here", "руку")]
    public void NothingLooksWrong_FlipsAnyway(string typed, string expected) => Assert.Equal(expected, Run(typed));

    [Theory]
    [InlineData("")]
    [InlineData("123 456")]
    public void NothingToConvert(string s) => Assert.Null(Run(s));

    [Theory]
    [InlineData("var x = 1;\r\n", true)]
    [InlineData("one\ntwo\n", false)]
    [InlineData("one", false)]
    public void EditorLineCopy_IsNotASelection(string s, bool line) => Assert.Equal(line, CaretWordFixer.IsWholeLineCopy(s));

    // ---- double Shift ----

    private static bool Tap(DoubleTap d, long down, long up, bool mod = false)
    {
        Assert.False(d.OnShift(true, down, mod));
        return d.OnShift(false, up, mod);
    }

    [Fact]
    public void TwoQuickTaps_Fire_Once()
    {
        var d = new DoubleTap();
        Assert.False(Tap(d, 1000, 1080));
        Assert.True(Tap(d, 1200, 1280));
        Assert.False(Tap(d, 1400, 1480)); // the third starts a new pair
        Assert.True(Tap(d, 1600, 1680));
    }

    [Fact]
    public void CapitalLetters_Holds_AndPauses_DoNotFire()
    {
        var d = new DoubleTap();
        d.OnShift(true, 1000, false); d.Cancel(); // Shift+A
        Assert.False(d.OnShift(false, 1050, false));
        Assert.False(Tap(d, 1100, 1150));

        d = new DoubleTap();
        Tap(d, 1000, 1050);
        d.Cancel();                               // a letter between the taps
        Assert.False(Tap(d, 1200, 1250));

        d = new DoubleTap();
        Tap(d, 1000, 1050);
        Assert.False(Tap(d, 1100, 1600));         // held
        Assert.False(Tap(d, 3000, 3050));         // too late
        Assert.False(Tap(d, 3100, 3150, mod: true)); // Ctrl+Shift, Alt+Shift
    }

    [Fact]
    public void AutoRepeat_IsOnePress()
    {
        var d = new DoubleTap();
        Assert.False(d.OnShift(true, 1000, false));
        Assert.False(d.OnShift(true, 1030, false));
        Assert.False(d.OnShift(false, 1060, false));
        Assert.True(Tap(d, 1200, 1260));
    }
}
