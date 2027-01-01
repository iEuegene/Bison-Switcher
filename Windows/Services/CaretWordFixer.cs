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
///
/// Before that Ctrl+C alone is tried: if it copies something, that is the user's
/// selection, and the selection is converted instead (<see cref="SelectionConverter"/>).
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
            var done = new TaskCompletionSource<(string Word, string Converted, bool Learn)?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { done.SetResult(Fix()); }
                catch (Exception e) { done.TrySetException(e); }
            }) { IsBackground = true, Name = "Bison Switcher caret word" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (await done.Task is not { } r) return false;
            if (r.Learn) UserWords.LearnFromHotkey(r.Word, r.Converted);
            return true;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private static (string, string, bool)? Fix()
    {
        // The hotkey's own modifiers would turn Shift+Home into Ctrl+Shift+Home.
        var sw = Stopwatch.StartNew();
        while (AnyModifierDown())
        {
            if (sw.ElapsedMilliseconds > 1500) return null;
            Thread.Sleep(10);
        }

        if (TakeBack()) return ("", "", false);

        var (selected, readOnly) = InspectSelection();
        var saved = SaveClipboard();
        uint seq = NativeMethods.GetClipboardSequenceNumber();

        // With nothing selected most apps copy nothing, and this wait is the price of
        // asking: short if UI Automation already said there is no selection.
        string? text = Copy(selected switch { true => 500, false => 60, _ => 200 });
        bool isSelection = text is { Length: > 0 } && (selected == true || !IsWholeLineCopy(text));
        if (isSelection || selected == true)
        {
            // Text on a web page can be selected but not edited, and keys typed there are
            // the site's shortcuts.
            try { return isSelection && !readOnly && ReplaceSelection(text!) ? ("", "", false) : null; }
            finally
            {
                if (NativeMethods.GetClipboardSequenceNumber() != seq) RestoreClipboard(saved);
            }
        }

        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_HOME, true, (ushort)NativeMethods.VK_SHIFT);
        string? line = Copy(500);

        // The line is selected on screen right now, and any key typed over it would
        // wipe it. So finish with the text first; the clipboard, which may be held
        // by another app for seconds, is put back after that.
        try { return Replace(line ?? ""); }
        finally
        {
            if (NativeMethods.GetClipboardSequenceNumber() != seq) RestoreClipboard(saved);
        }
    }

    /// <summary>Ctrl+C, then the text it put on the clipboard; null if there was none in time.
    /// The target app copies asynchronously.</summary>
    private static string? Copy(int waitMs)
    {
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_C, false, (ushort)NativeMethods.VK_CONTROL);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            Thread.Sleep(5);
            if (NativeMethods.GetClipboardSequenceNumber() != seq && ReadClipboardText() is { } t) return t;
        }
        return null;
    }

    /// <summary>Code editors answer Ctrl+C without a selection with the whole current line,
    /// line break included. That is not something the user selected.</summary>
    internal static bool IsWholeLineCopy(string text) =>
        text.EndsWith('\n') && text.IndexOf('\n') == text.Length - 1;

    /// <summary>Whether the focused field has selected text (null = can't tell) and whether it
    /// is known to be read-only. A busy app must not hold the hotkey, hence the time limit.</summary>
    private static (bool? Selected, bool ReadOnly) InspectSelection()
    {
        var ask = Task.Run<(bool?, bool)>(() =>
        {
            try
            {
                var el = System.Windows.Automation.AutomationElement.FocusedElement;
                if (el is null) return (null, false);
                bool readOnly = el.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var v)
                                && ((System.Windows.Automation.ValuePattern)v).Current.IsReadOnly;
                if (!el.TryGetCurrentPattern(System.Windows.Automation.TextPattern.Pattern, out var p)) return (null, readOnly);
                var ranges = ((System.Windows.Automation.TextPattern)p).GetSelection();
                return (ranges.Any(r => r.GetText(1).Length > 0), readOnly);
            }
            catch { return (null, false); }
        });
        return ask.Wait(250) ? ask.Result : (null, false);
    }

    /// <summary>The last converted selection, so that a second press puts it back.</summary>
    private sealed record Done(string Before, string After, bool Pasted, IntPtr Window, int Activity,
                               IntPtr FromHkl, IntPtr ToHkl);
    private static Done? _done;

    /// <summary>Typing is used up to this length, pasting above it.</summary>
    private const int MaxTyped = 200;

    private static bool ReplaceSelection(string text)
    {
        var options = App.AutoFix.CurrentOptions;
        var r = SelectionConverter.Convert(text, w => LayoutConverter.ConvertWord(w) is { } s
            ? new Flipped(s.Converted, s.FromLang, s.ToLang, s.ToHkl) : null, options, WordRanks.Embedded);
        if (r is not { } done) return false;

        var from = LanguageManager.CurrentHkl();
        // A typed line break would send the message in a chat, and a typed tab would leave
        // the field; such text is pasted.
        bool paste = text.Length > MaxTyped || text.Any(c => char.IsControl(c) || char.IsSurrogate(c));
        if (paste ? !Paste(done.Text) : !KeystrokeReplacer.SendReplacement(0, done.Text)) return false;
        if (done.ToHkl != IntPtr.Zero) LanguageManager.Switch(done.ToHkl);
        _done = new Done(text, done.Text, paste, NativeMethods.GetForegroundWindow(), App.AutoFix.Activity, from, done.ToHkl);
        return true;
    }

    /// <summary>The hotkey again right after a selection was converted: put the text back.</summary>
    private static bool TakeBack()
    {
        var d = _done;
        _done = null;
        if (d is null || d.Window != NativeMethods.GetForegroundWindow() || d.Activity != App.AutoFix.Activity) return false;
        if (d.Pasted)
            KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_Z, false, (ushort)NativeMethods.VK_CONTROL);
        else
        {
            KeystrokeReplacer.SendReplacement(d.After.Length, d.Before);
            _done = d with { Before = d.After, After = d.Before, FromHkl = d.ToHkl, ToHkl = d.FromHkl };
        }
        if (d.FromHkl != IntPtr.Zero) LanguageManager.Switch(d.FromHkl);
        return true;
    }

    /// <summary>The caller puts the user's clipboard back afterwards.</summary>
    private static bool Paste(string text)
    {
        var data = new System.Windows.DataObject();
        data.SetData(System.Windows.DataFormats.UnicodeText, text);
        // Keeps this temporary text out of Win+V, cloud sync and clipboard managers.
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new System.IO.MemoryStream(new byte[4]), false);
        try { System.Windows.Clipboard.SetDataObject(data, true); }
        catch { return false; }
        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_V, false, (ushort)NativeMethods.VK_CONTROL);
        Thread.Sleep(400); // the app reads the clipboard in its own time and never says when
        return true;
    }

    /// <summary>Drops the selection and retypes the last word of the line.</summary>
    private static (string, string, bool)? Replace(string line)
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
        return (word, s.Converted, true);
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
