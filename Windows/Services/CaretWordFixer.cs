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

    /// <summary>The name in the tab title follows the language of the Google account.</summary>
    private static readonly string[] GoogleSheets =
    {
        "Google Таблиці", "Google Таблицы", "Google Tabellen", "Arkusze Google", "Tabulky Google",
        "Hojas de cálculo de Google", "Planilhas Google", "Fogli Google",
    };

    /// <summary>Cells are copied with tabs between them, and the last one may be empty. Tabs at
    /// the start of a line alone are indentation.</summary>
    internal static bool LooksLikeCells(string copied)
    {
        string line = copied.TrimEnd('\r', '\n');
        return line.EndsWith('\t') || line.TrimStart().Contains('\t');
    }

    internal static bool IsSpreadsheet(string title, string rootClass, string focusClass)
    {
        if (rootClass == "XLMAIN") return focusClass is not ("EXCEL6" or "EXCEL<");
        return title.Contains("LibreOffice Calc", StringComparison.OrdinalIgnoreCase)
            || title.Contains("OpenOffice Calc", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Google Sheets", StringComparison.OrdinalIgnoreCase)
            || GoogleSheets.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));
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

    private enum Job { None, Fix, Case, Paste }
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile Job _running;

    /// <summary>UI thread. Returns false if nothing was converted.</summary>
    public static async Task<bool> FixAsync()
    {
        (string Word, string Converted)? learn = null;
        bool ok = await RunAsync(Job.Fix, () => Fix(out learn));
        if (ok && learn is { } l) UserWords.LearnFromHotkey(l.Word, l.Converted);
        return ok;
    }

    private static int _pasting, _pasteAgain;

    /// <summary>Clean paste; pressed again right after, the lines are joined into paragraphs.
    /// The second press of a quick pair comes while the first one is still waiting to put the
    /// clipboard back, so it is remembered and runs next.</summary>
    public static async Task<bool> CleanPasteAsync(bool asIs)
    {
        if (Interlocked.Exchange(ref _pasting, 1) == 1) { Volatile.Write(ref _pasteAgain, 1); return true; }
        try
        {
            bool ok = await RunAsync(Job.Paste, () => CleanPaste(asIs));
            while (ok && Interlocked.Exchange(ref _pasteAgain, 0) == 1) ok = await RunAsync(Job.Paste, () => CleanPaste(asIs));
            return ok;
        }
        finally { Volatile.Write(ref _pasteAgain, 0); Volatile.Write(ref _pasting, 0); }
    }

    public static Task<bool> ChangeCaseAsync() => RunAsync(Job.Case, ChangeCase);

    /// <summary>The work runs on its own STA thread: clipboard calls wait for other apps.</summary>
    private static async Task<bool> RunAsync(Job job, Func<bool> work)
    {
        // An impatient second press would take the copied line for the user's clipboard.
        if (_running == job) return true;
        // A different hotkey waits its turn: the previous one is about to put the clipboard back.
        if (!await Gate.WaitAsync(3000)) return false;
        try
        {
            _running = job;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { done.SetResult(work()); }
                catch (Exception e) { done.TrySetException(e); }
            }) { IsBackground = true, Name = "Bison Switcher text" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await done.Task;
        }
        finally { _running = Job.None; Gate.Release(); }
    }

    /// <summary>Saves the clipboard, runs the work, puts the clipboard back. Saving goes first:
    /// that time passes while the user is still letting go of the hotkey. False if the keys
    /// stay down: they would turn Shift+Home into Ctrl+Shift+Home.</summary>
    private static bool WithClipboard(Func<bool> work)
    {
        var saved = SaveClipboard();
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        // There is something, but it couldn't be read (another program holds the clipboard).
        // Going on would lose it: it is the user's, and the text can wait for another press.
        if (saved is null && NativeMethods.CountClipboardFormats() > 0) return false;
        if (!KeysReleased()) return false;
        try { return work(); }
        finally
        {
            if (NativeMethods.GetClipboardSequenceNumber() != seq) RestoreClipboard(saved);
        }
    }

    internal static bool KeysReleased()
    {
        var sw = Stopwatch.StartNew();
        while (AnyModifierDown())
        {
            if (sw.ElapsedMilliseconds > 1500) return false;
            Thread.Sleep(5);
        }
        return true;
    }

    private static bool Fix(out (string, string)? learn)
    {
        (string, string)? word = null;
        _case = null;
        _pasted = null;
        bool ok;
        if (_done is { } d && StillThere(d.Window, d.Activity)) ok = KeysReleased() && TakeBack(d);
        else
        {
            // Nothing can be selected after plain typing or a plain click: don't ask.
            bool ask = App.AutoFix.SelectionPossible;
            var state = InspectSelection();
            _done = null;
            ok = WithClipboard(() =>
            {
                // The guess can't see everything: a menu command or a field that selects itself
                // on a click. UI Automation has been answering while the keys went up.
                bool late = false;
                var asked = Stopwatch.StartNew();
                if (ask || SaysSelected(state, 20))
                {
                    string? text = CopySelection(state, out bool stop, out late);
                    if (stop) return false;
                    if (text != null) return ReplaceSelection(text);
                }
                KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_HOME, true, (ushort)NativeMethods.VK_SHIFT);
                // The line is selected on screen now, and any key typed over it would wipe it,
                // so the text is finished before the clipboard is put back.
                int activity = App.AutoFix.Activity;
                string? line = late ? CopySettled(500, asked) : Copy(500);
                word = Replace(line ?? "");
                if (line is null) AwaitLateCopy(activity);
                return word != null;
            });
        }
        learn = word;
        return ok;
    }

    private static bool SaysSelected(Task<(bool? Selected, bool ReadOnly)> state, int waitMs) =>
        state.Wait(waitMs) && state.Result.Selected == true;

    /// <summary>Same window, and the user has pressed and clicked nothing since.</summary>
    private static bool StillThere(IntPtr window, int activity) =>
        window == NativeMethods.GetForegroundWindow() && activity == App.AutoFix.Activity;

    /// <summary>The selected text, or null if nothing is selected. <paramref name="stop"/>:
    /// there is a selection, but it can't be read or edited, so leave everything alone.
    /// <paramref name="late"/>: nothing came in time and nobody said that nothing is selected.</summary>
    private static string? CopySelection(Task<(bool? Selected, bool ReadOnly)> state, out bool stop, out bool late)
    {
        // With nothing selected most apps copy nothing, so waiting is the price of asking:
        // shorter once UI Automation says there is no selection, longer if there is one.
        string? text = Copy(200, () => state.IsCompleted ? state.Result.Selected switch { true => 500, false => 60, _ => 200 } : 200);
        bool known = state.Wait(text is null ? 0 : 150);
        bool? selected = known ? state.Result.Selected : null;
        bool found = text is { Length: > 0 } && (selected == true || !IsWholeLineCopy(text));
        // Text on a web page can be selected but not edited, and keys typed there are the
        // site's shortcuts.
        stop = found ? known && state.Result.ReadOnly : selected == true;
        late = text is null && selected is null;
        return found && !stop ? text : null;
    }

    /// <summary>A copy made right after one that went unanswered. A slow app may only now be
    /// answering the first one, with the selection that was there before, and that text must not
    /// be taken for the line: Backspaces counted from it would delete something else. So the text
    /// has to stay the same for as long as the answer took; null if it doesn't.</summary>
    private static string? CopySettled(int waitMs, Stopwatch sinceFirst)
    {
        if (Copy(waitMs) is not { } first) return null;
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        int settle = (int)Math.Clamp(sinceFirst.ElapsedMilliseconds, 60, 700);
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < settle; Thread.Sleep(5))
            if (NativeMethods.GetClipboardSequenceNumber() != seq) break;
        if (NativeMethods.GetClipboardSequenceNumber() == seq) return first;
        Thread.Sleep(30); // let it finish writing
        for (int i = 0; i < 10; i++) // another program may hold the clipboard
        {
            if (ReadClipboardText() is { } now) return now == first ? first : null;
            Thread.Sleep(10);
        }
        return null;
    }

    /// <summary>Ctrl+C, then the text it put on the clipboard; null if there was none in time.
    /// The target app copies asynchronously.</summary>
    private static string? Copy(int waitMs, Func<int>? adjust = null)
    {
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_C, false, (ushort)NativeMethods.VK_CONTROL);
        var sw = Stopwatch.StartNew();
        uint last = seq;
        long changedAt = 0;
        while (sw.ElapsedMilliseconds < (adjust?.Invoke() ?? waitMs) || (last != seq && sw.ElapsedMilliseconds < waitMs + 300))
        {
            Thread.Sleep(2);
            uint now = NativeMethods.GetClipboardSequenceNumber();
            if (now != last) (last, changedAt) = (now, sw.ElapsedMilliseconds);
            if (last == seq) continue;
            // OLE apps first only promise the text and write it some 10 ms later. Opening the
            // clipboard in between locks them out of it while we wait for them to answer, and
            // both sides stand still for a second. So let such an app finish.
            if (sw.ElapsedMilliseconds - changedAt < 30 && OwnedByOle()) continue;
            if (ReadClipboardText() is { } t) return t;
        }
        return null;
    }

    /// <summary>Nothing was copied in time. If the app answers after all, that must happen before
    /// the user's clipboard is put back, or the late text would replace it. Stops as soon as the
    /// user does something: the next copy may be their own.</summary>
    private static void AwaitLateCopy(int activity)
    {
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 700; Thread.Sleep(5))
        {
            if (App.AutoFix.Activity != activity) return;
            if (NativeMethods.GetClipboardSequenceNumber() == seq) continue;
            Thread.Sleep(30);
            return;
        }
    }

    private static bool OwnedByOle()
    {
        var cls = new StringBuilder(64);
        NativeMethods.GetClassName(NativeMethods.GetClipboardOwner(), cls, cls.Capacity);
        return cls.ToString() == "CLIPBRDWNDCLASS";
    }

    /// <summary>Code editors answer Ctrl+C without a selection with the whole current line,
    /// line break included. That is not something the user selected.</summary>
    internal static bool IsWholeLineCopy(string text) =>
        text.EndsWith('\n') && text.IndexOf('\n') == text.Length - 1;

    /// <summary>Whether the focused field has selected text (null = can't tell) and whether it
    /// is known to be read-only. Runs aside: a busy app must not hold the hotkey.</summary>
    private static Task<(bool? Selected, bool ReadOnly)> InspectSelection() =>
        Task.Run<(bool? Selected, bool ReadOnly)>(() =>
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
        bool paste = NeedsPaste(text);
        if (paste ? !Paste(done.Text) : !KeystrokeReplacer.SendReplacement(0, done.Text)) return false;
        App.AutoFix.SelectionReplaced();
        if (done.ToHkl != IntPtr.Zero) LanguageManager.Switch(done.ToHkl);
        _done = new Done(text, done.Text, paste, NativeMethods.GetForegroundWindow(), App.AutoFix.Activity, from, done.ToHkl);
        return true;
    }

    private static bool NeedsPaste(string text) =>
        text.Length > MaxTyped || text.Any(c => char.IsControl(c) || char.IsSurrogate(c));

    /// <summary>The hotkey again right after a selection was converted: put the text back.</summary>
    private static bool TakeBack(Done d)
    {
        _done = null;
        if (d.Pasted)
        {
            KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_Z, false, (ushort)NativeMethods.VK_CONTROL);
            App.AutoFix.SelectionUnknown();
        }
        else
        {
            KeystrokeReplacer.SendReplacement(d.After.Length, d.Before);
            _done = d with { Before = d.After, After = d.Before, FromHkl = d.ToHkl, ToHkl = d.FromHkl };
        }
        if (d.FromHkl != IntPtr.Zero) LanguageManager.Switch(d.FromHkl);
        return true;
    }

    // ---- letter case ----

    /// <summary>The selection whose case is being changed and which form is on screen.</summary>
    private sealed record Cased(string Original, IReadOnlyList<string> Forms, int Shown, IntPtr Window, int Activity);
    private static Cased? _case;

    private static bool ChangeCase()
    {
        _done = null;
        _pasted = null;
        var c = _case;
        _case = null;
        if (c != null && StillThere(c.Window, c.Activity))
        {
            int next = (c.Shown + 1) % c.Forms.Count;
            bool ok = NeedsPaste(c.Original)
                ? WithClipboard(() =>
                {
                    // Undoing the last paste selects the original again. Make sure it did
                    // before pasting the next form over it.
                    KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_Z, false, (ushort)NativeMethods.VK_CONTROL);
                    return SameText(Copy(300), c.Original) && Paste(c.Forms[next]);
                })
                : KeysReleased() && KeystrokeReplacer.SendReplacement(c.Forms[c.Shown].Length, c.Forms[next]);
            if (ok) _case = c with { Shown = next };
            return ok;
        }

        var state = InspectSelection();
        if (!App.AutoFix.SelectionPossible && !SaysSelected(state, 150)) return false;
        return WithClipboard(() =>
        {
            if (CopySelection(state, out _, out _) is not { } text || text.Length > SelectionConverter.MaxLength) return false;
            var forms = CaseCycle.Forms(text);
            if (forms.Count < 2) return false; // no letters
            if (NeedsPaste(text) ? !Paste(forms[0]) : !KeystrokeReplacer.SendReplacement(0, forms[0])) return false;
            App.AutoFix.Reset();
            App.AutoFix.SelectionReplaced();
            _case = new Cased(text, forms, 0, NativeMethods.GetForegroundWindow(), App.AutoFix.Activity);
            return true;
        });
    }

    private static bool SameText(string? a, string b) =>
        a != null && a.Replace("\r\n", "\n").Trim() == b.Replace("\r\n", "\n").Trim();

    // ---- clean paste ----

    /// <summary>The last multi-line paste: the same text with and without line breaks.</summary>
    private sealed record Pasted(string Shown, string Other, IntPtr Window, int Activity);
    private static Pasted? _pasted;

    private static bool CleanPaste(bool asIs)
    {
        _done = null;
        _case = null;
        var p = _pasted;
        _pasted = null;
        if (p != null && StillThere(p.Window, p.Activity))
        {
            bool swapped = WithClipboard(() =>
            {
                KeystrokeReplacer.SendChord((ushort)NativeMethods.VK_Z, false, (ushort)NativeMethods.VK_CONTROL);
                return Paste(p.Other);
            });
            if (swapped) _pasted = p with { Shown = p.Other, Other = p.Shown };
            return swapped;
        }

        string? text = null;
        for (int i = 0; i < 10 && text is null; i++) // another program may hold the clipboard
        {
            if (i > 0) Thread.Sleep(10);
            text = ReadClipboardText();
        }
        if (string.IsNullOrEmpty(text)) return false; // a picture, files or nothing
        var s = AppSettings.Current;
        string clean = asIs ? text : TextCleaner.Clean(text, s.CleanPasteTypography, s.CleanPasteTrackers);
        if (clean.Length == 0) return false;
        if (!WithClipboard(() => Paste(clean))) return false;
        // In a console Ctrl+Z is not "undo", so there the first paste stays as it is.
        if (!asIs && clean.Contains('\n') && !ForegroundIsConsole())
        {
            // From the raw text: cleaning drops the soft hyphens that mark a cut word.
            string joined = TextCleaner.Clean(LineJoiner.Join(text, BestRank), s.CleanPasteTypography, s.CleanPasteTrackers);
            if (joined != clean)
                _pasted = new Pasted(clean, joined, NativeMethods.GetForegroundWindow(), App.AutoFix.Activity);
        }
        return true;
    }

    private static int BestRank(string word)
    {
        var found = (AppSettings.Current.RussianEnabled ? new[] { "uk", "en", "ru" } : new[] { "uk", "en" })
            .Select(l => WordRanks.Embedded.Rank(l, word)).Where(r => r > 0).ToList();
        return found.Count == 0 ? 0 : found.Min();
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
    private static (string, string)? Replace(string line)
    {
        if (LooksLikeCells(line)) line = ""; // typing there would overwrite a cell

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
            if (sw.ElapsedMilliseconds > (any ? SaveBudgetMs : 2 * SaveBudgetMs)) break;
            bool text = f == System.Windows.DataFormats.UnicodeText, got = false;
            // Clipboard history and managers open the clipboard for a moment after every copy.
            // The text must not get lost over that while some lesser format is saved.
            for (int i = 0; i < (text ? 10 : 1) && !got; i++)
            {
                if (i > 0) Thread.Sleep(15);
                try
                {
                    if (src.GetData(f, false) is not { } d) continue;
                    copy.SetData(f, d, false);
                    any = got = true;
                }
                catch { }
            }
            if (text && !got) return null;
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
