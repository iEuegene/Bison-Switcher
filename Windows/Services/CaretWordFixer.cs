using System.Text;

using Kright.Native;

namespace Kright.Services;

/// <summary>
/// The manual hotkey when the keystroke buffer has nothing (the caret was moved
/// with the mouse or arrows, the text was typed earlier). Converts only the word
/// right before the caret, wherever the caret is:
///
/// Shift+Home selects to the line start, Ctrl+C copies it, Right puts the caret
/// back where it was; the last word of that text (plus any spaces after it) is
/// deleted with Backspace and typed again in the other layout. Works in editors
/// that UI Automation can't read (Notepad++/Scintilla) and never touches the rest
/// of the text, unlike rewriting the whole field value. The clipboard is restored.
/// </summary>
public static class CaretWordFixer
{
    /// <summary>Window classes of consoles, where Ctrl+C means "interrupt".</summary>
    private static readonly HashSet<string> ConsoleClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "PseudoConsoleWindow", "mintty",
    };

    public static bool ForegroundIsConsole()
    {
        var sb = new StringBuilder(256);
        NativeMethods.GetClassName(NativeMethods.GetForegroundWindow(), sb, sb.Capacity);
        return ConsoleClasses.Contains(sb.ToString());
    }

    /// <summary>Splits the text before the caret into the last word and the
    /// whitespace typed after it: "Привіт Gthtdshrf " → ("Gthtdshrf", " ").
    /// Returns false when there is no word on the line before the caret.</summary>
    public static bool SplitTail(string beforeCaret, out string word, out string trailing)
    {
        int end = beforeCaret.Length;
        while (end > 0 && beforeCaret[end - 1] is ' ' or '\t') end--;
        int start = end;
        while (start > 0 && !char.IsWhiteSpace(beforeCaret[start - 1])) start--;
        word = beforeCaret[start..end];
        trailing = beforeCaret[end..];
        return word.Length > 0;
    }

    /// <summary>UI thread (clipboard needs STA). Returns false if nothing was converted.</summary>
    public static async Task<bool> FixAsync()
    {
        // The hotkey's own modifiers would turn Shift+Home into Ctrl+Shift+Home.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (AnyModifierDown())
        {
            if (sw.ElapsedMilliseconds > 1500) return false;
            await Task.Delay(10);
        }

        var saved = SaveClipboard();
        string line;
        try
        {
            Try(System.Windows.Clipboard.Clear);
            uint seq = NativeMethods.GetClipboardSequenceNumber();

            KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_HOME, true, (ushort)NativeMethods.VK_SHIFT);
            KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_C, false, (ushort)NativeMethods.VK_CONTROL);

            // The target app copies asynchronously; wait for the clipboard to change.
            sw.Restart();
            while (NativeMethods.GetClipboardSequenceNumber() == seq && sw.ElapsedMilliseconds < 500)
                await Task.Delay(10);
            await Task.Delay(15);

            line = TryGet(() => System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null) ?? "";
        }
        finally
        {
            RestoreClipboard(saved);
        }

        // Nothing copied: either the caret is at the line start (no selection
        // was made) or the app ignores Ctrl+C. Leave the caret alone.
        if (line.Length == 0) return false;

        // Shift+Home selects one line, but some apps copy it with a line break.
        int nl = line.LastIndexOfAny(new[] { '\r', '\n' });
        if (nl >= 0) line = line[(nl + 1)..];

        if (!SplitTail(line, out var word, out var trailing) ||
            LayoutConverter.ConvertWord(word) is not { IsMeaningful: true } s)
        {
            KeystrokeReplacer.CollapseAndReplace(0, ""); // just drop the selection
            return false;
        }

        KeystrokeReplacer.CollapseAndReplace(word.Length + trailing.Length, s.Converted + trailing);
        if (s.ToHkl != IntPtr.Zero) LanguageManager.Switch(s.ToHkl);
        UserWords.LearnFromHotkey(word, s.Converted);
        return true;
    }

    private static bool AnyModifierDown()
    {
        static bool D(int k) => (NativeMethods.GetAsyncKeyState(k) & 0x8000) != 0;
        return D(NativeMethods.VK_CONTROL) || D(NativeMethods.VK_MENU) || D(NativeMethods.VK_SHIFT)
               || D(NativeMethods.VK_LWIN) || D(NativeMethods.VK_RWIN);
    }

    // ---- clipboard backup: every format the current content offers ----

    private static System.Windows.DataObject? SaveClipboard()
    {
        var src = TryGet(System.Windows.Clipboard.GetDataObject);
        if (src is null) return null;
        var copy = new System.Windows.DataObject();
        bool any = false;
        foreach (var f in TryGet(() => src.GetFormats(false)) ?? Array.Empty<string>())
        {
            var d = TryGet(() => src.GetData(f, false));
            if (d is null) continue;
            try { copy.SetData(f, d, false); any = true; } catch { }
        }
        return any ? copy : null;
    }

    private static void RestoreClipboard(System.Windows.DataObject? saved)
    {
        if (saved is null) Try(System.Windows.Clipboard.Clear);
        else Try(() => System.Windows.Clipboard.SetDataObject(saved, true));
    }

    // The clipboard is briefly locked by whoever writes to it: retry a few times.
    private static T? TryGet<T>(Func<T?> f) where T : class
    {
        for (int i = 0; i < 5; i++)
        {
            try { return f(); }
            catch { Thread.Sleep(20); }
        }
        return null;
    }

    private static void Try(Action a)
    {
        for (int i = 0; i < 5; i++)
        {
            try { a(); return; }
            catch { Thread.Sleep(20); }
        }
    }
}
