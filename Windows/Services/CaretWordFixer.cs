using System.Diagnostics;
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

    /// <summary>A spreadsheet, where Shift+Home selects cells and Backspace wipes one.
    /// Only the keystroke buffer may be used there. In Excel a cell being edited has its
    /// own window, so that case stays allowed.</summary>
    public static bool ForegroundIsSpreadsheet()
    {
        var title = new StringBuilder(512);
        var hwnd = NativeMethods.GetForegroundWindow();
        NativeMethods.InternalGetWindowText(hwnd, title, title.Capacity);
        var root = new StringBuilder(64);
        NativeMethods.GetClassName(hwnd, root, root.Capacity);
        var focus = new StringBuilder(64);
        NativeMethods.GetClassName(LanguageManager.FocusedWindow(), focus, focus.Capacity);
        return IsSpreadsheet(title.ToString(), root.ToString(), focus.ToString());
    }

    internal static bool IsSpreadsheet(string title, string rootClass, string focusClass)
    {
        if (rootClass == "XLMAIN") return focusClass is not ("EXCEL6" or "EXCEL<");
        return title.Contains("LibreOffice Calc", StringComparison.OrdinalIgnoreCase)
            || title.Contains("OpenOffice Calc", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Google Sheets", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Google Таблиці", StringComparison.OrdinalIgnoreCase);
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

    private static int _busy;

    /// <summary>UI thread. Returns false if nothing was converted. The work runs on
    /// its own STA thread: clipboard calls wait for other apps.</summary>
    public static async Task<bool> FixAsync()
    {
        // An impatient second press would take the copied line for the user's clipboard.
        if (Interlocked.Exchange(ref _busy, 1) == 1) return true;
        try
        {
            var done = new TaskCompletionSource<(string Word, string Converted)?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { done.SetResult(Fix()); }
                catch (Exception e) { done.TrySetException(e); }
            }) { IsBackground = true, Name = "Bison Switcher caret word" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (await done.Task is not { } r) return false;
            UserWords.LearnFromHotkey(r.Word, r.Converted);
            return true;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private static (string, string)? Fix()
    {
        // The hotkey's own modifiers would turn Shift+Home into Ctrl+Shift+Home.
        var sw = Stopwatch.StartNew();
        while (AnyModifierDown())
        {
            if (sw.ElapsedMilliseconds > 1500) return null;
            Thread.Sleep(10);
        }

        var saved = SaveClipboard();
        uint seq = NativeMethods.GetClipboardSequenceNumber();

        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_HOME, true, (ushort)NativeMethods.VK_SHIFT);
        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_C, false, (ushort)NativeMethods.VK_CONTROL);

        // The target app copies asynchronously; wait for its text.
        string? line = null;
        sw.Restart();
        while (line is null && sw.ElapsedMilliseconds < 500)
        {
            Thread.Sleep(5);
            if (NativeMethods.GetClipboardSequenceNumber() != seq) line = ReadClipboardText();
        }

        // The line is selected on screen right now, and any key typed over it would
        // wipe it. So finish with the text first; the clipboard, which may be held
        // by another app for seconds, is put back after that.
        try { return Replace(line ?? ""); }
        finally
        {
            if (NativeMethods.GetClipboardSequenceNumber() != seq) RestoreClipboard(saved);
        }
    }

    /// <summary>Drops the selection and retypes the last word of the line.</summary>
    private static (string, string)? Replace(string line)
    {
        // Shift+Home selects one line, but some apps copy it with a line break.
        int nl = line.LastIndexOfAny(new[] { '\r', '\n' });
        if (nl >= 0) line = line[(nl + 1)..];

        if (!SplitTail(line, out var word, out var trailing) ||
            LayoutConverter.ConvertWord(word) is not { IsMeaningful: true } s)
        {
            KeystrokeReplacer.CollapseAndReplace(0, ""); // just drop the selection
            return null;
        }

        KeystrokeReplacer.CollapseAndReplace(word.Length + trailing.Length, s.Converted + trailing);
        if (s.ToHkl != IntPtr.Zero) LanguageManager.Switch(s.ToHkl);
        return (word, s.Converted);
    }

    private static bool AnyModifierDown()
    {
        static bool D(int k) => (NativeMethods.GetAsyncKeyState(k) & 0x8000) != 0;
        return D(NativeMethods.VK_CONTROL) || D(NativeMethods.VK_MENU) || D(NativeMethods.VK_SHIFT)
               || D(NativeMethods.VK_LWIN) || D(NativeMethods.VK_RWIN);
    }

    /// <summary>Plain Win32 read: WPF's Clipboard sleeps 100 ms per retry when the
    /// clipboard is busy. Null if it is locked or has no text yet.</summary>
    private static string? ReadClipboardText()
    {
        const uint CF_UNICODETEXT = 13;
        if (!NativeMethods.OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var h = NativeMethods.GetClipboardData(CF_UNICODETEXT);
            if (h == IntPtr.Zero) return null;
            var p = NativeMethods.GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(p); }
            finally { NativeMethods.GlobalUnlock(h); }
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    // ---- clipboard backup: every format the current content offers ----

    /// <summary>Office apps render each format on request, a big table takes seconds.
    /// Past this budget the remaining formats are dropped; plain text goes first.</summary>
    private const int SaveBudgetMs = 700;

    private static System.Windows.DataObject? SaveClipboard()
    {
        var sw = Stopwatch.StartNew();
        var src = TryGet(System.Windows.Clipboard.GetDataObject);
        if (src is null) return null;
        var copy = new System.Windows.DataObject();
        bool any = false;
        var formats = TryGet(() => src.GetFormats(false)) ?? Array.Empty<string>();
        foreach (var f in formats.OrderBy(f => f == System.Windows.DataFormats.UnicodeText ? 0 : 1))
        {
            if (any && sw.ElapsedMilliseconds > SaveBudgetMs) break;
            try
            {
                if (src.GetData(f, false) is not { } d) continue;
                copy.SetData(f, d, false);
                any = true;
            }
            catch { }
        }
        return any ? copy : null;
    }

    private static void RestoreClipboard(System.Windows.DataObject? saved)
    {
        if (saved is null) Try(System.Windows.Clipboard.Clear);
        else
        {
            // It is already in the Win+V history from when the user copied it.
            foreach (var f in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                saved.SetData(f, new System.IO.MemoryStream(new byte[4]), false);
            Try(() => System.Windows.Clipboard.SetDataObject(saved, true));
        }
    }

    // WPF itself retries a locked clipboard for about a second per call.
    private static T? TryGet<T>(Func<T?> f) where T : class
    {
        try { return f(); }
        catch { return null; }
    }

    private static void Try(Action a)
    {
        for (int i = 0; i < 3; i++)
        {
            try { a(); return; }
            catch { Thread.Sleep(20); }
        }
    }
}
