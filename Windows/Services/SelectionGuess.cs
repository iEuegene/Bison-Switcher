namespace Kright.Services;

/// <summary>Whether text may be selected right now, judged by what the user did last. Asking
/// the app costs a Ctrl+C and a wait, and after plain typing, a plain click or an arrow key
/// the answer is known to be "no". When unsure it says "maybe". Times are in milliseconds.</summary>
public sealed class SelectionGuess
{
    private const int DragPixels = 4, MultiClickMs = 900; // 900 is the slowest double click Windows allows

    public bool Possible { get; private set; } = true;

    private int _x, _y;
    private long _clickAt = long.MinValue / 2;
    private bool _extends, _menu;

    public void MouseDown(int x, int y, long now, bool shift)
    {
        bool again = now - _clickAt <= MultiClickMs && Near(x, y);
        (_x, _y, _clickAt) = (x, y, now);
        // Double click takes a word, Shift+click a range, and a click in a context menu may
        // be "Select all" (the menu itself doesn't touch the selection).
        _extends = again || shift || _menu;
        _menu = false;
        Possible = true;
    }

    public void MouseUp(int x, int y) => Possible = _extends || !Near(x, y);

    private bool Near(int x, int y) => Math.Abs(x - _x) <= DragPixels && Math.Abs(y - _y) <= DragPixels;

    public void Key(int vk, bool shift, bool shortcut)
    {
        if (vk is >= 0x21 and <= 0x28) Possible = shift;         // PageUp…Down: caret keys
        else if (shortcut)
        {
            if (vk == 0x56) Possible = false;                    // Ctrl+V replaces the selection
            else if (vk != 0x43) Possible = true;                // Ctrl+A, Alt+Tab, Ctrl+Z…; Ctrl+C keeps it
        }
        else if (vk == 0x09) Possible = true;                    // Tab may select the next field
        else if (vk is 0x08 or 0x0D or 0x20 or 0x2E or (>= 0x30 and <= 0x5A) or (>= 0x60 and <= 0x6F)
                 or (>= 0xBA and <= 0xC0) or (>= 0xDB and <= 0xDF) or 0xE2)
            Possible = false;                                    // typing replaces the selection
        else if (vk is >= 0x70 and <= 0x87) Possible = true;     // F2 renames, F3 finds
    }

    public void MenuOpened() => _menu = true;
    public void Unknown() => Possible = true;
    public void Gone() => Possible = false;
}
