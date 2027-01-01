using Kright.Services;
using Xunit;

namespace Kright.Tests;

/// <summary>What the manual hotkey can take straight from the keystroke buffer.
/// Null means the slow way: select the line and read it through the clipboard.</summary>
public class HotkeyBufferTests
{
    private const uint Space = 0x20, Back = 0x08, Left = 0x25;

    private static AutoFixEngine Type(string keys)
    {
        var e = new AutoFixEngine();
        Add(e, keys);
        return e;
    }

    private static void Add(AutoFixEngine e, string keys)
    {
        foreach (char c in keys) e.Press(c);
    }

    [Fact]
    public void LastWord_WithAndWithoutSpaces()
    {
        Assert.Equal("GHB|0", Type("GHB").HotkeyTarget());
        Assert.Equal("GHB|1", Type("GHB ").HotkeyTarget());
        Assert.Equal("GHB|2", Type("RJN GHB  ").HotkeyTarget());
    }

    [Fact]
    public void WordWithQuestionMarkOrDigits_StaysInTheBuffer()
    {
        var e = Type("RJN GHB");
        e.Press('7', shift: true); // "?" on the Ukrainian layout
        Assert.Equal("GHB7|0", e.HotkeyTarget());
        Assert.True(e.WordIsDirty); // auto-fix still leaves it alone
        e.Press(Space);
        Assert.Equal("GHB7|1", e.HotkeyTarget());
    }

    [Fact]
    public void DeletingTheSpace_BringsTheWordBack()
    {
        var e = Type("GHB ");
        e.Press(Back);
        Assert.Equal("GHB|0", e.HotkeyTarget());
        e.Press(Back);
        Add(e, "D");
        Assert.Equal("GHD|0", e.HotkeyTarget());
    }

    [Fact]
    public void BackspaceIntoOlderText_ReadsTheField()
    {
        var e = Type("");
        e.Press(Back);
        Add(e, "GHB");
        Assert.Null(e.HotkeyTarget());
    }

    [Fact]
    public void ArrowKey_ReadsTheField()
    {
        var e = Type("GHB");
        e.Press(Left);
        Add(e, "D");
        Assert.Null(e.HotkeyTarget());
    }

    [Fact]
    public void WordAfterPaste_IsTaken_ButNotAfterUndoOrMidWord()
    {
        var e = Type("");
        e.OnShortcut('V', win: false);
        Add(e, "GHB");
        Assert.Equal("GHB|0", e.HotkeyTarget());
        Assert.True(e.WordIsDirty);

        e = Type("");
        e.OnShortcut('Z', win: false);
        Add(e, "GHB");
        Assert.Null(e.HotkeyTarget());

        e = Type("GH");
        e.OnShortcut('V', win: false);
        Add(e, "B");
        Assert.Null(e.HotkeyTarget());
    }

    [Fact]
    public void WinSpace_KeepsTheLastWord()
    {
        var e = Type("GHB ");
        e.OnShortcut((int)Space, win: true);
        Assert.Equal("GHB|1", e.HotkeyTarget());
        Add(e, "RJN");
        Assert.False(e.WordIsDirty);
    }

    [Fact]
    public void LateFieldChange_AfterClick_KeepsTheWord()
    {
        var e = Type("");
        e.FocusMoved();          // the click
        Add(e, "GHB");
        e.FieldChanged();        // the poll notices the new field later
        Assert.Equal("GHB|0", e.HotkeyTarget());
        Assert.False(e.WordIsDirty);
    }

    [Fact]
    public void FieldChange_WithoutClick_DropsTheWord()
    {
        var e = Type("GHB");
        e.FieldChanged();
        Assert.Null(e.HotkeyTarget());
    }
}
