using System.IO;
using Kright.Native;
using Kright.Services;
using Xunit;

namespace Kright.Tests;

/// <summary>Bugs that other layout switchers have had, checked here.</summary>
public class ReliabilityTests
{
    private static readonly IntPtr En = (IntPtr)0x04090409, Uk = (IntPtr)0x04220422;

    private static AutoFixEngine Type(string keys, IntPtr hkl)
    {
        var e = new AutoFixEngine();
        foreach (char c in keys) e.Press(c);
        e.NoteLayout(hkl, justSwitched: true); // the layout these keys were typed in
        return e;
    }

    // ---- layout changed in the middle of a word ----

    [Fact]
    public void LayoutChangedMidWord_LeavesTheWordAlone()
    {
        var e = Type("OFFICE", En);
        e.NoteLayout(Uk, justSwitched: false);
        Assert.True(e.WordIsDirty);
        Assert.Null(e.HotkeyTarget());
        for (int i = 0; i < 6; i++) e.Press(0x08); // all of it deleted: clean start
        Assert.False(e.WordIsDirty);
    }

    [Fact]
    public void OwnSwitch_OrFirstLetter_IsNotMixed()
    {
        var e = Type("GHB", En);
        e.NoteLayout(Uk, justSwitched: true);
        Assert.Equal("GHB|0", e.HotkeyTarget());
        e = Type("G", En);
        e.NoteLayout(Uk, justSwitched: false);
        Assert.Equal("G|0", e.HotkeyTarget());
    }

    // ---- input injected by other programs ----

    [Fact]
    public void ForeignInput_DropsTheBuffer_OwnDoesNot()
    {
        var e = Type("GHB", En);
        e.PressInjected(0x08, (IntPtr)(long)(ulong)NativeMethods.KRIGHT_MARKER);
        Assert.Equal("GHB|0", e.HotkeyTarget());
        e.PressInjected(0x7E, IntPtr.Zero); // F15 from a "keep awake" tool
        e.PressInjected(0xA2, IntPtr.Zero); // remapped Ctrl
        Assert.Equal("GHB|0", e.HotkeyTarget());
        e.PressInjected(0xE7, IntPtr.Zero); // text expander
        Assert.Null(e.HotkeyTarget());
    }

    // ---- learning ----

    [Theory]
    [InlineData("руку", true)]   // = "here": must not teach BS to rewrite "руку"
    [InlineData("here", true)]
    [InlineData("ghbdsn", false)]
    [InlineData("cysggtn", false)]
    public void KnownWords_AreNotLearnedAsMistakes(string typed, bool known)
        => Assert.Equal(known, WordDecider.IsKnownWord(typed, WordRanks.Embedded, russian: false));

    // ---- games and remote desktops ----

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Game\game.exe", "game")]
    [InlineData(@"C:\Users\me\AppData\Local\NVIDIA Corporation\GeForceNOW\CEF\GeForceNOW.exe", "game")]
    [InlineData(@"C:\Windows\System32\mstsc.exe", "remote")]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", null)]
    [InlineData(null, null)]
    public void Pause_InGamesAndRemoteDesktops(string? exe, string? reason)
        => Assert.Equal(reason, AutoFixPause.For(exe));

    // ---- spreadsheets ----

    [Theory]
    [InlineData("Book1 - Excel", "XLMAIN", "EXCEL7", true)]
    [InlineData("Book1 - Excel", "XLMAIN", "EXCEL6", false)] // editing inside a cell
    [InlineData("план.ods \u2014 LibreOffice Calc", "SALFRAME", "SALFRAME", true)]
    [InlineData("лист.odt \u2014 LibreOffice Writer", "SALFRAME", "SALFRAME", false)]
    [InlineData("KPI - Google Таблиці - Google Chrome", "Chrome_WidgetWin_1", "Chrome_RenderWidgetHostHWND", true)]
    public void Spreadsheets_AreNotSelectedByLine(string title, string root, string focus, bool sheet)
        => Assert.Equal(sheet, CaretWordFixer.IsSpreadsheet(title, root, focus));

    // ---- settings file ----

    [Fact]
    public void DamagedSettings_ComeBackFromTheBackup()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bs-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var s = new AppSettings { NeverConvert = new() { "one" } };
            SettingsFile.Write(path, s);
            s.NeverConvert.Add("two");
            SettingsFile.Write(path, s);
            Assert.Equal(2, SettingsFile.Read<AppSettings>(path)!.NeverConvert.Count);

            File.WriteAllText(path, "{ \"NeverConvert\": [ \"on"); // the power went out
            Assert.Equal("one", Assert.Single(SettingsFile.Read<AppSettings>(path)!.NeverConvert));
            Assert.True(File.Exists(path + ".broken"));

            SettingsFile.Write(path, s); // a damaged file must not replace the backup
            Assert.Single(SettingsFile.Read<AppSettings>(path + ".bak")!.NeverConvert);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LockedSettings_AreWaitedFor_NotTakenForEmpty()
    {
        string path = Path.Combine(Path.GetTempPath(), "bs-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ \"NeverConvert\": [ \"one\" ] }");
            var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var release = Task.Run(() => { Thread.Sleep(300); hold.Dispose(); });
            Assert.Single(SettingsFile.Read<AppSettings>(path)!.NeverConvert);
            release.Wait();
        }
        finally { foreach (var f in new[] { path, path + ".broken" }) File.Delete(f); }
    }

    // ---- Caps Lock pressed where the hook can't see it ----

    [Fact]
    public void Caps_IsReadFreshOnANewThread()
    {
        static bool Read()
        {
            bool v = false;
            var t = new Thread(() => v = AutoFixEngine.CapsNow());
            t.Start();
            t.Join();
            return v;
        }
        bool before = Read();
        if (!KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_CAPITAL, false)) return; // no desktop here
        Thread.Sleep(200);
        bool after = Read();
        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_CAPITAL, false);
        Thread.Sleep(200);
        Assert.NotEqual(before, after);
        Assert.Equal(before, Read());
    }
}
