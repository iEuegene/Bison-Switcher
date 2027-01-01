using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Kright.Native;

namespace Kright.Services;

/// <summary>
/// Auto-fix: watches keystrokes with a low-level keyboard hook, and when a word
/// ends (Space / Tab / Enter) decides — via <see cref="WordDecider"/> — whether it
/// was typed in the wrong layout. If so, the boundary key is swallowed and one
/// atomic SendInput batch deletes the word, types the corrected one, then the
/// boundary key; the keyboard switches to the corrected language.
///
/// The buffer holds virtual keys + Shift/Caps, never characters, so the same
/// keystrokes can be rendered in either layout. Nothing is logged or stored:
/// the buffer is the current word only and is cleared at every boundary.
///
/// The hooks live on their own thread with its own message loop. The UI thread
/// polls UI Automation every few hundred ms and UIA can block on a hung app; a
/// hook sharing that thread would stall typing and get silently unhooked by
/// Windows (LowLevelHooksTimeout). Shared state is guarded by <c>_gate</c>; word
/// lists arrive as immutable snapshots built on the UI thread.
/// </summary>
public sealed class AutoFixEngine : IDisposable
{
    private readonly record struct Stroke(uint Vk, bool Shift, bool Caps);

    private sealed record PrevWord(List<Stroke> Keys, IntPtr Hkl);

    /// <summary>What the last fix did, so the hotkey pressed right after it can undo it.</summary>
    private sealed record LastFix(string Removed, string Inserted, IntPtr FromHkl, string LearnKey);

    private sealed record Lists(HashSet<string> Never, HashSet<string> Always, HashSet<string> Excluded);

    /// <summary>The last finished word and the spaces typed after it, so the manual
    /// hotkey can still reach back to it. <c>Hkl</c> is the layout it is shown in
    /// now; <c>Converted</c> means it was already rewritten once (no learning);
    /// <c>Seen</c> lists the layouts the hotkey has shown, the original one first.</summary>
    private sealed record TypedWord(List<Stroke> Keys, IntPtr Hkl, int Trailing, bool Converted, IReadOnlyList<IntPtr> Seen);

    private readonly NativeMethods.LowLevelKeyboardProc _kbProc;
    private readonly NativeMethods.LowLevelKeyboardProc _mouseProc; // same signature
    private IntPtr _kbHook = IntPtr.Zero, _mouseHook = IntPtr.Zero;
    private Thread? _thread;
    private uint _threadId;

    private readonly object _gate = new();
    private readonly List<Stroke> _word = new();
    private bool _dirty;        // word didn't start cleanly (mid-text edit, digits…)
    private bool _fragment;     // ...and it continues text we never saw: the hotkey can't use the buffer
    private long _movedAt = long.MinValue / 2; // last click / window switch / shortcut (TickCount64)
    private bool _shift;
    private bool _caps, _capsDown;
    private bool _mixed;        // ...because the layout was changed in the middle of it
    private IntPtr _wordHkl;    // layout the current word is being typed in
    private readonly DoubleTap _doubleShift = new();
    private readonly SelectionGuess _selection = new();
    private int _activity;
    private PrevWord? _prev;    // previous short word, for "z ghbdsn" → "я привіт"
    private char _lastChar;     // last printable character typed (current layout)
    private bool _capPending;   // next letter starts a sentence → make it upper-case
    private string? _lastInserted; // text the last fix typed, if any
    private SpellService? _spell;  // created and used on the hook thread only
    private int _spellSlow;        // checks over budget; 3 of them suspend spelling for the session
    private const uint WM_APP_WARM_SPELL = 0x8001, WM_APP_REHOOK = 0x8002;
    private LastFix? _last;
    private TypedWord? _typed;     // last finished word, for the manual hotkey
    private bool _manual;          // current word was converted by the hotkey: auto-fix leaves it alone
    private IntPtr _manualHkl;     // ...and the layout it is shown in now
    private IReadOnlyList<IntPtr> _manualSeen = Array.Empty<IntPtr>(); // ...and the ones already shown
    private volatile string _cyrillic = "uk"; // Cyrillic language last typed, decides between uk and ru
    private IntPtr _fixedToHkl;    // layout of the word auto-fix just typed (0: merged/spell fix)

    private static readonly uint OwnPid = (uint)Environment.ProcessId;
    private readonly Dictionary<IntPtr, string> _langCache = new();
    private readonly System.Windows.Threading.Dispatcher _ui;
    private volatile Lists _lists;

    /// <summary>Two quick Shift taps, if switched on. Raised on the UI thread.</summary>
    public event Action? DoubleShift;

    /// <summary>False when the user's last action rules a selection out, so the hotkey doesn't
    /// have to ask the app. One click in the address bar selects it whole.</summary>
    public bool SelectionPossible
    {
        get { lock (_gate) return _selection.Possible || App.Enforcer?.LastGuess == FocusedField.AddressBarKind; }
    }

    /// <summary>BS has just typed or pasted over the selection.</summary>
    public void SelectionReplaced() { lock (_gate) _selection.Gone(); }

    /// <summary>BS has just sent Ctrl+Z, which usually selects the restored text.</summary>
    public void SelectionUnknown() { lock (_gate) _selection.Unknown(); }

    /// <summary>Grows with every key and click of the user, the hotkey aside. The same number
    /// later means nothing has happened in between.</summary>
    public int Activity => Volatile.Read(ref _activity);

    /// <summary>"uk" or "ru": the Cyrillic language the user typed last.</summary>
    public string CyrillicContext => _cyrillic;

    /// <summary>Last decision, for the Detect tab (word → result · reason).</summary>
    public string? LastDecision { get; private set; }

    /// <summary>Structured form of the last decision, for the Diagnostics page.</summary>
    public sealed record WordInfo(string Typed, string Alt, bool Fixed, string Reason);
    public WordInfo? LastWord { get; private set; }

    /// <summary>Counters for this run only (never persisted).</summary>
    public int FixCount => _fixCount;
    public int UndoCount => _undoCount;
    /// <summary>Last change on screen, for the overview. <c>NeverKey</c> is what goes
    /// to "never fix" if the user rejects it; null when the change was their own.</summary>
    public sealed record Change(string From, string To, string? NeverKey, bool Undone = false);
    public Change? LastChange { get; private set; }
    private int _fixCount, _undoCount;

    /// <summary>Raised on the UI thread.</summary>
    public event Action? StateChanged;

    public AutoFixEngine()
    {
        _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher; // created on the UI thread
        _kbProc = KeyboardProc;   // keep delegates alive while hooks are installed
        _mouseProc = MouseProc;
        _lists = BuildLists();
    }

    public bool Enabled
    {
        get => AppSettings.Current.AutoFixEnabled;
        set
        {
            AppSettings.Current.AutoFixEnabled = value;
            AppSettings.Save();
            Reset();
            RaiseStateChanged();
        }
    }

    public void Start()
    {
        if (_thread != null) return;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = NativeMethods.GetCurrentThreadId();
            _caps = (NativeMethods.GetKeyState(NativeMethods.VK_CAPITAL) & 1) != 0;
            var mod = NativeMethods.GetModuleHandle(null!);
            _kbHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _kbProc, mod, 0);
            _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, mod, 0);
            ready.Set();

            // Watchdog: Windows silently removes a low-level hook that once took
            // longer than LowLevelHooksTimeout, and never says so. Re-installing
            // both hooks every 30 s brings them back if that happened.
            NativeMethods.SetTimer(IntPtr.Zero, UIntPtr.Zero, 30_000, IntPtr.Zero);

            if (AppSettings.Current.SpellCheckEnabled) WarmSpell();

            // LL hooks are delivered through this thread's message loop.
            while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_WARM_SPELL) { WarmSpell(); continue; }
                if (msg.message == WM_APP_REHOOK) { Rehook(mod); RequestCapsSync(); continue; }
                if (msg.message == NativeMethods.WM_TIMER && msg.hwnd == IntPtr.Zero) { Rehook(mod); continue; }
                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessage(ref msg);
            }

            if (_kbHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_kbHook);
            if (_mouseHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _kbHook = _mouseHook = IntPtr.Zero;
        })
        {
            IsBackground = true,
            Name = "Bison Switcher auto-fix hooks",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
        ready.Wait(2000);
    }

    /// <summary>Hook thread only. New hooks go in before the old ones come out;
    /// no event is dispatched in between, as both run on this thread.</summary>
    private void Rehook(IntPtr mod)
    {
        var kb = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _kbProc, mod, 0);
        if (kb != IntPtr.Zero)
        {
            if (_kbHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_kbHook);
            _kbHook = kb;
        }
        var mouse = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, mod, 0);
        if (mouse != IntPtr.Zero)
        {
            if (_mouseHook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = mouse;
        }
        HooksRefreshedAt = DateTime.Now;
    }

    /// <summary>After unlock or sleep: don't wait for the 30 s watchdog.</summary>
    public void RequestRehook()
    {
        if (_threadId != 0)
            NativeMethods.PostThreadMessage(_threadId, WM_APP_REHOOK, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Caps Lock pressed on the lock screen, in a UAC prompt or in an admin window
    /// never reaches the hook, and from then on every word would be read in the wrong case.
    /// Read the real state again. A new thread is used on purpose: GetKeyState on a thread
    /// that gets no keyboard messages keeps returning what it saw first.</summary>
    public void RequestCapsSync()
    {
        long asked = Environment.TickCount64;
        new Thread(() =>
        {
            bool caps = CapsNow();
            lock (_gate)
                if (!_capsDown && _capsAt < asked) _caps = caps; // a press since then is newer
        }) { IsBackground = true, Name = "Bison Switcher caps" }.Start();
    }

    private long _capsAt = long.MinValue / 2; // last Caps Lock press seen by the hook

    /// <summary>Call on a fresh thread only (see <see cref="RequestCapsSync"/>).</summary>
    internal static bool CapsNow() => (NativeMethods.GetKeyState(NativeMethods.VK_CAPITAL) & 1) != 0;

    /// <summary>Last time the watchdog re-installed the hooks (for the System page).</summary>
    public DateTime? HooksRefreshedAt { get; private set; }

    public bool HooksInstalled => _kbHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;

    public void Stop()
    {
        if (_thread == null) return;
        NativeMethods.PostThreadMessage(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _thread = null;
    }

    public void Dispose() => Stop();

    /// <summary>Spell check was just switched on: load dictionaries on the hook
    /// thread now, so the first word doesn't wait ~100 ms for them.</summary>
    public void RequestSpellWarmup()
    {
        if (_threadId != 0)
            NativeMethods.PostThreadMessage(_threadId, WM_APP_WARM_SPELL, IntPtr.Zero, IntPtr.Zero);
    }

    private void WarmSpell()
    {
        try
        {
            lock (_gate)
            {
                _spell ??= new SpellService();
                _spell.Warm("uk", "en");
                _spellSlow = 0;
            }
        }
        catch { }
    }

    /// <summary>Forget the current word (start clean).</summary>
    public void Reset()
    {
        lock (_gate) ResetLocked();
    }

    /// <summary>The caret may have moved (click, other window, other field). With
    /// nothing typed yet, start clean — clicking into a field and typing must still
    /// get fixed. Mid-word, the rest of the word would be a fragment ("ghb|dsn"),
    /// so skip it rather than "fix" half a word.</summary>
    public void FocusMoved()
    {
        lock (_gate)
        {
            _movedAt = _leftFieldAt = Environment.TickCount64;
            if (_word.Count > 0) MarkDirtyLocked();
            else ResetLocked();
        }
    }

    /// <summary>The poll noticed another focused field. It runs every 400 ms, so after
    /// a click the news arrives when the user may already be typing in that field:
    /// the word belongs to the new field and must survive.</summary>
    public void FieldChanged()
    {
        lock (_gate)
        {
            if (Environment.TickCount64 - _movedAt < FieldChangeGraceMs)
            {
                if (_word.Count == 0 && _typed is null) ResetLocked();
                return;
            }
        }
        FocusMoved();
    }

    private const int FieldChangeGraceMs = 1500;
    private const int WM_MOUSEMOVE = 0x0200;

    /// <summary>Rebuild the word-list snapshot. Call on the UI thread after the
    /// lists or exclusions change.</summary>
    public void InvalidateLists() => _lists = BuildLists();

    private static Lists BuildLists()
    {
        var s = AppSettings.Current;
        return new Lists(
            new HashSet<string>(s.NeverConvert.Select(WordDecider.Normalize)),
            new HashSet<string>(s.AlwaysConvert.Select(WordDecider.Normalize)),
            new HashSet<string>(s.AutoFixExcludedApps.Select(a => a.ExeName), StringComparer.OrdinalIgnoreCase));
    }

    private void RaiseStateChanged() => _ui.InvokeAsync(() => StateChanged?.Invoke());

    private void ResetLocked()
    {
        _word.Clear();
        _dirty = _fragment = _mixed = false;
        _prev = null;
        _last = null;
        _capPending = false;
        _lastChar = '\0';
        _typed = null;
        _manual = false;
    }

    /// <param name="fragment">What is typed next may continue existing text, so the
    /// hotkey has to read the word from the field instead of the buffer.</param>
    private void MarkDirtyLocked(bool fragment = true)
    {
        _word.Clear();
        _dirty = true;
        _fragment = fragment;
        _mixed = false;
        _prev = null;
        _last = null;
        _capPending = false;
        _typed = null;
        _manual = false;
    }

    // ---------------------------------------------------------------- hooks

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = (int)wParam;
            if (msg != WM_MOUSEMOVE)
            {
                lock (_gate) _doubleShift.Cancel();
                Interlocked.Increment(ref _activity);
            }
            if (msg == NativeMethods.WM_MOUSEWHEEL && App.Scroller is { } scroller)
            {
                try
                {
                    var m = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    if (scroller.OnWheel(m)) return (IntPtr)1;
                }
                catch { /* never let an exception escape into the hook chain */ }
                return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }
            if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONUP)
            {
                var m = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                lock (_gate)
                {
                    if (msg == NativeMethods.WM_LBUTTONDOWN) _selection.MouseDown(m.pt.X, m.pt.Y, m.time, shift);
                    else _selection.MouseUp(m.pt.X, m.pt.Y);
                }
            }
            if (msg == NativeMethods.WM_RBUTTONDOWN) lock (_gate) _selection.MenuOpened();
            // A click usually moves the caret.
            if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN
                    or NativeMethods.WM_MBUTTONDOWN or NativeMethods.WM_XBUTTONDOWN)
                FocusMoved();
        }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var k = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                bool swallow;
                // From the key press itself: it may have waited for this thread. An odd time stamp
                // (some remote tools) must not switch auto-fix off.
                uint waited = unchecked((uint)Environment.TickCount - k.time);
                long started = Environment.TickCount64 - (waited < 5000 ? waited : 0);
                lock (_gate)
                {
                    _keyAt = started;
                    // The Shift release can be lost in an admin window or a UAC prompt.
                    if ((int)k.vkCode is not (NativeMethods.VK_SHIFT or NativeMethods.VK_LSHIFT or NativeMethods.VK_RSHIFT))
                        _shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                    swallow = HandleKey((int)wParam, k);
                }
                if (swallow) return (IntPtr)1;
            }
            catch
            {
                // Never let an exception escape into the hook chain.
                Reset();
            }
        }
        return NativeMethods.CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private long _keyAt; // when the key being handled reached the hook

    /// <summary>Windows gives a hook about 300 ms and then passes the key on by itself. After
    /// that the Space is already on screen, and Backspaces counted without it would leave a
    /// broken word. Too late means the word stays as typed.</summary>
    private bool TooLate() => Environment.TickCount64 - _keyAt > 200;

    /// <summary>Returns true to swallow the key. Called under <c>_gate</c>.</summary>
    private bool HandleKey(int msg, NativeMethods.KBDLLHOOKSTRUCT k)
    {
        int vk = (int)k.vkCode;
        bool down = msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;

        // Synthetic input is not the user typing. Ours is already accounted for; another
        // tool's (text expander, AutoHotkey, PowerToys) changes text we can't see, so
        // what we have in the buffer no longer matches the screen: drop it.
        if ((k.flags & NativeMethods.LLKHF_INJECTED) != 0)
        {
            if (down && !IsOwnMarker(k.dwExtraInfo) && EditsText(vk)) { MarkDirtyLocked(); _selection.Unknown(); }
            return false;
        }

        if (vk is NativeMethods.VK_SHIFT or NativeMethods.VK_LSHIFT or NativeMethods.VK_RSHIFT)
        {
            _shift = down;
            if (_doubleShift.OnShift(down, k.time, ModifierHeld()) && AppSettings.Current.DoubleShiftEnabled)
            {
                var fg = App.AppEnforcer;
                fg.RefreshCurrent();
                // In a game Shift is a control, in a remote desktop it belongs to the other side.
                if (fg.CurrentPause is null) _ui.InvokeAsync(() => DoubleShift?.Invoke());
            }
            return false;
        }
        if (down) _doubleShift.Cancel();
        // Caps Lock toggle tracked here: GetKeyState on a thread that never gets
        // keyboard focus doesn't follow the toggle reliably. Auto-repeat ignored.
        if (vk == NativeMethods.VK_CAPITAL)
        {
            if (down && !_capsDown) { _caps = !_caps; _capsAt = Environment.TickCount64; }
            _capsDown = down;
            // Remapped by another tool, the key never changed the real state.
            if (!down) _ = System.Threading.Tasks.Task.Delay(60).ContinueWith(_ => RequestCapsSync());
            return false;
        }
        if (!down) return false;

        // Modifier keys themselves change nothing in the text.
        if (vk is NativeMethods.VK_CONTROL or NativeMethods.VK_LCONTROL or NativeMethods.VK_RCONTROL
                or NativeMethods.VK_MENU or NativeMethods.VK_LMENU or NativeMethods.VK_RMENU
                or NativeMethods.VK_LWIN or NativeMethods.VK_RWIN)
            return false;

        // No early exit when auto-fix is off: the manual hotkey converts from this
        // same buffer, so keep tracking the word. OnBoundary checks the settings.

        // Password field: don't even buffer the keys.
        if (App.Privacy?.Sensitive == true)
        {
            MarkDirtyLocked();
            return false;
        }

        // The manual-fix hotkey: let it through without dropping the last fix, so
        // pressing it right after an auto-fix can undo that fix (TryUndoLast).
        // FixFocusedLayout resets the word buffer itself.
        if (IsHotkeyKey(vk)) return false;
        // Clean paste is a shortcut like any other, but pressed twice it goes on from its own
        // last result, so it is not counted as the user doing something else.
        if (!IsPasteHotkey(vk)) Interlocked.Increment(ref _activity);
        bool shortcut = msg == NativeMethods.WM_SYSKEYDOWN || ModifierHeld();
        _selection.Key(vk, _shift, shortcut);

        // Shortcuts (Ctrl+V, Alt+Tab, AltGr letters…) change text in ways we can't
        // track: drop the word and wait for the next clean boundary.
        if (shortcut)
        {
            OnShortcut(vk, WinHeld());
            return false;
        }

        if (vk == NativeMethods.VK_BACK)
        {
            // Backspace is just Backspace: it used to undo the last fix, which made
            // correcting an ending or a stray space impossible.
            _last = null;
            _capPending = false;   // deleting the capital lets you retype it lower-case
            _lastChar = '\0';
            if (_word.Count > 0)
            {
                _word.RemoveAt(_word.Count - 1);
                if (_word.Count == 0)
                {
                    _manual = false;
                    // The half in the other layout is gone with it: a clean start.
                    if (_mixed) _dirty = _fragment = _mixed = false;
                }
            }
            else if (_typed is { Trailing: 1 } w)
            {
                // The only space after the last word is gone: the caret is at its end
                // again. The word is back in hand for the hotkey; auto-fix already had
                // its say about it, so it stays out (_manual).
                _word.AddRange(w.Keys);
                _manual = true;
                _manualHkl = _wordHkl = w.Hkl;
                _manualSeen = w.Seen;
                _typed = null;
                _prev = null;
            }
            else
            {
                _dirty = true; _prev = null; // backspacing into older text
                _fragment = _typed is null;
                // Deleting one of the spaces after the last word keeps it reachable.
                _typed = _typed is { Trailing: > 1 } t ? t with { Trailing = t.Trailing - 1 } : null;
            }
            return false;
        }

        _last = null; // any other key closes the undo window

        if (vk is NativeMethods.VK_SPACE or NativeMethods.VK_TAB or NativeMethods.VK_RETURN)
            return OnBoundary((ushort)vk);

        char ch = CharOf((uint)vk);

        if (IsWordKey((uint)vk))
        {
            _typed = null; // a new word starts: the previous one is out of reach
            if (_capPending && _word.Count == 0 && !_dirty && TryCapitalize((uint)vk, ch))
                return true;
            _capPending = false;
            _lastChar = ch;
            NoteLayout(LanguageManager.CurrentHkl(), LanguageManager.JustSwitched);
            if (_word.Count < 48) _word.Add(new Stroke((uint)vk, _shift, _caps));
            else _dirty = _fragment = true;
            return false;
        }

        // Digit row: digits, and "!" "?" "(" quotes with Shift. Auto-fix skips such a
        // word, but the hotkey still has its exact keystrokes ("ghbdsn!" → "привіт!").
        if (vk is >= 0x30 and <= 0x39)
        {
            _typed = null;
            _prev = null;
            _capPending = false;
            _dirty = true;
            _lastChar = ch;
            if (_word.Count < 48) _word.Add(new Stroke((uint)vk, _shift, _caps));
            else _fragment = true;
            return false;
        }

        if (vk == NativeMethods.VK_ESCAPE) { ResetLocked(); return false; }

        // Arrows, Home/End, Delete, numpad, F-keys…: the word is no longer a clean
        // run of letters typed at the caret.
        MarkDirtyLocked();
        _lastChar = ch;
        return false;
    }

    /// <summary>The buffer keeps keys, not letters, so it can only be read back if the whole
    /// word was typed in one layout. "office" + Alt+Shift + "у" would read as "щаашсуу" and
    /// be "fixed" into "officee". Such a word is left to the field reader.</summary>
    internal void NoteLayout(IntPtr hkl, bool justSwitched)
    {
        // With one letter typed, or right after our own switch, the app may simply not
        // have reported the new layout yet.
        if (_word.Count >= 2 && hkl != _wordHkl && !justSwitched)
        {
            _dirty = _fragment = _mixed = true;
            _prev = null;
        }
        _wordHkl = hkl;
    }

    private static bool IsOwnMarker(IntPtr extra) =>
        (ulong)(long)extra == (ulong)NativeMethods.KRIGHT_MARKER || (ulong)(long)extra == (ulong)NativeMethods.SCROLL_MARKER;

    /// <summary>Keys that change text or move the caret. Left out on purpose: modifiers,
    /// function and media keys (used by "keep awake" tools) and the dummy codes that
    /// AutoHotkey and PowerToys send.</summary>
    private static bool EditsText(int vk) =>
        vk is NativeMethods.VK_BACK or NativeMethods.VK_TAB or NativeMethods.VK_RETURN or NativeMethods.VK_DELETE
            or (>= 0x20 and <= 0x28) or (>= 0x30 and <= 0x5A) or (>= 0x60 and <= 0x6F) or 0xE7
        || IsWordKey((uint)vk);

    /// <summary>This key-down is the manual-fix or the letter-case hotkey (its key with exactly
    /// its modifiers): pressed again, either goes on from its own last result.</summary>
    private static bool IsHotkeyKey(int vk)
    {
        var s = AppSettings.Current;
        bool main = (uint)vk == s.HotkeyVk, letterCase = s.CaseEnabled && (uint)vk == s.CaseVk;
        if (!main && !letterCase) return false;
        uint held = HeldModifiers();
        return (main && held == (s.HotkeyModifiers & ~NativeMethods.MOD_NOREPEAT))
            || (letterCase && held == (s.CaseModifiers & ~NativeMethods.MOD_NOREPEAT));
    }

    private static bool IsPasteHotkey(int vk)
    {
        var s = AppSettings.Current;
        return s.CleanPasteEnabled && (uint)vk == s.CleanPasteVk
            && HeldModifiers() == (s.CleanPasteModifiers & ~NativeMethods.MOD_NOREPEAT);
    }

    private static uint HeldModifiers()
    {
        static bool D(int k) => (NativeMethods.GetAsyncKeyState(k) & 0x8000) != 0;
        return (D(NativeMethods.VK_CONTROL) ? NativeMethods.MOD_CONTROL : 0)
                  | (D(NativeMethods.VK_MENU) ? NativeMethods.MOD_ALT : 0)
                  | (D(NativeMethods.VK_SHIFT) ? NativeMethods.MOD_SHIFT : 0)
                  | (D(NativeMethods.VK_LWIN) || D(NativeMethods.VK_RWIN) ? NativeMethods.MOD_WIN : 0);
    }

    /// <summary>A Ctrl/Alt/Win shortcut. Win+Space only switches the layout. Most
    /// others leave the caret at a word start or after pasted text, so the word typed
    /// next is still whole for the hotkey; caret keys and a word cut in half are not.</summary>
    internal void OnShortcut(int vk, bool win)
    {
        if (win && vk == NativeMethods.VK_SPACE && _word.Count == 0) return;
        _movedAt = _leftFieldAt = Environment.TickCount64;
        bool movesCaret = vk is NativeMethods.VK_BACK or (>= 0x21 and <= 0x28) or NativeMethods.VK_DELETE
                          or 0x59 or 0x5A; // Ctrl+Y / Ctrl+Z put back text we never saw
        MarkDirtyLocked(fragment: movesCaret || _fragment || _word.Count > 0);
    }

    private static bool WinHeld() =>
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0 ||
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;

    private static bool ModifierHeld() =>
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0 ||
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0 ||
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0 ||
        (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;

    /// <summary>The character this key types right now in the foreground layout,
    /// or '\0' for keys that type nothing printable.</summary>
    private char CharOf(uint vk)
    {
        IntPtr hkl = LanguageManager.CurrentHkl();
        var map = _shift ? KeyboardLayoutMap.ShiftedMap(hkl) : KeyboardLayoutMap.ForwardMap(hkl);
        if (!map.TryGetValue(vk, out var s) || s.Length != 1) return '\0';
        char c = s[0];
        if (_caps && char.IsLetter(c))
            c = char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
        return c;
    }

    /// <summary>First letter of a sentence typed in lower case: swallow the key and
    /// type the capital instead. The buffer records it as Shift+key, so a later
    /// layout fix renders the capital too ("Ghbdsn" → "Привіт").</summary>
    private bool TryCapitalize(uint vk, char ch)
    {
        _capPending = false;
        if (!AppSettings.Current.AutoCapitalize) return false;
        if (!char.IsLetter(ch) || !char.IsLower(ch)) return false;
        if (BlockReason() != null) return false;
        if (TooLate() || !KeystrokeReplacer.SendReplacement(0, char.ToUpperInvariant(ch).ToString())) return false;
        _lastChar = char.ToUpperInvariant(ch);
        _word.Add(new Stroke(vk, Shift: true, Caps: false));
        return true;
    }

    /// <summary>Why we must not type into the foreground app right now, or null.</summary>
    private string? BlockReason()
    {
        if (App.Privacy?.Sensitive == true) return "password";
        var fg = App.AppEnforcer;
        fg.RefreshCurrent();
        if (fg.CurrentPid == OwnPid) return "own";
        if (Paused(fg) is { } pause) return pause;
        if (fg.CurrentExePath is { } exe && _lists.Excluded.Contains(Path.GetFileName(exe))) return "app-excluded";
        if (fg.CurrentIsElevated && !Environment.IsPrivilegedProcess) return "elevated";
        return null;
    }

    private long _leftFieldAt = long.MinValue / 2; // last time the focus could have gone elsewhere

    /// <summary>The caret is in a browser address bar, and that was seen after the last click
    /// or shortcut. Right after a click the poll still remembers the previous field.</summary>
    private bool InAddressBar() =>
        App.Enforcer is { LastGuess: FocusedField.AddressBarKind } e && e.GuessedAt >= _leftFieldAt;

    private static string? Paused(AppLanguageEnforcer fg) =>
        fg.CurrentPause is "game" && !AppSettings.Current.AutoFixDisableInGames ? null : fg.CurrentPause;

    /// <summary>Letter keys plus the OEM keys, which are letters on Cyrillic
    /// layouts (х ї ж є б ю ') and punctuation on Latin ones.</summary>
    private static bool IsWordKey(uint vk) =>
        (vk >= 0x41 && vk <= 0x5A) ||
        (vk >= 0xBA && vk <= 0xC0) ||
        (vk >= 0xDB && vk <= 0xDE) ||
        vk == 0xE2;

    // ------------------------------------------------------------- the fix

    private bool OnBoundary(ushort boundaryVk)
    {
        if (boundaryVk != NativeMethods.VK_SPACE) _movedAt = Environment.TickCount64;

        // More spaces after a finished word: the hotkey can still reach back to it.
        if (boundaryVk == NativeMethods.VK_SPACE && _word.Count == 0 && _typed is { } t0)
            _typed = t0 with { Trailing = t0.Trailing + 1 };

        // Extra spaces after ". " keep the capital pending.
        if (boundaryVk == NativeMethods.VK_SPACE && _capPending && _word.Count == 0 && !_dirty)
            return false;

        // What the finished word reads like on screen, for the sentence check.
        string? shown = !_dirty && _word.Count > 0 ? Render(_word, LanguageManager.CurrentHkl()) : null;

        bool fixedIt;
        _lastInserted = null;
        _fixedToHkl = IntPtr.Zero;
        // A word the user converted with the hotkey is their call: hands off.
        try { fixedIt = AppSettings.Current.AutoFixEnabled && !_manual && TryFix(boundaryVk); }
        catch { fixedIt = false; }

        // Right layout, wrong letters: the Windows spell checker gets a say.
        if (!fixedIt && !_manual && shown != null && AppSettings.Current.SpellCheckEnabled
            && (AppSettings.Current.AutoFixEnabled || AppSettings.Current.AutoCapitalize))
        {
            try { fixedIt = TrySpell(boundaryVk, shown); }
            catch { fixedIt = false; }
        }

        if (fixedIt && _lastInserted is { Length: > 0 } ins)
        {
            shown = ins;
            _lastChar = ins[^1];
        }
        _capPending = boundaryVk == NativeMethods.VK_SPACE
                      && AppSettings.Current.AutoCapitalize
                      && SentenceRules.EndsSentence(shown, _lastChar);
        _lastChar = '\0';

        if (!fixedIt)
        {
            // Remember a short clean word followed by Space: if the NEXT word gets
            // fixed, this one was very likely typed in the same wrong layout.
            _prev = boundaryVk == NativeMethods.VK_SPACE && !_dirty && !_manual && _word.Count is > 0 and <= 3
                ? new PrevWord(new List<Stroke>(_word), LanguageManager.CurrentHkl())
                : null;
        }

        // Keep the finished word for the manual hotkey (Space only: after Tab or
        // Enter the caret has left the line or the field).
        if (boundaryVk != NativeMethods.VK_SPACE) _typed = null;
        else if (_word.Count > 0)
        {
            if (_fragment) _typed = null;
            else if (!fixedIt)
            {
                var shownIn = _manual ? _manualHkl : LanguageManager.CurrentHkl();
                _typed = new TypedWord(new List<Stroke>(_word), shownIn, 1, _manual,
                    _manual ? _manualSeen : new[] { shownIn });
                NoteCyrillic(LangOf(shownIn));
            }
            else
                _typed = _fixedToHkl != IntPtr.Zero
                    ? new TypedWord(new List<Stroke>(_word), _fixedToHkl, 1, true, new[] { _fixedToHkl })
                    : null;
        }
        // (_word empty: _typed already counted this space above.)

        _manual = false;
        _word.Clear();
        _dirty = _fragment = _mixed = false;
        return fixedIt;
    }

    private void NoteCyrillic(string lang)
    {
        if (lang is "uk" or "ru") _cyrillic = lang;
    }

    private bool TryFix(ushort boundaryVk)
    {
        if (_dirty || _word.Count == 0) return false;
        if (App.Privacy?.Sensitive == true) return false; // password field: hands off

        var lists = _lists;
        var fg = App.AppEnforcer;
        fg.RefreshCurrent();
        if (fg.CurrentPid == OwnPid) return false;
        if (fg.CurrentExePath is { } exe && lists.Excluded.Contains(Path.GetFileName(exe)))
        {
            LastDecision = $"{Path.GetFileName(exe)}: excluded";
            LastWord = new WordInfo(Path.GetFileName(exe), "", false, "app-excluded");
            return false;
        }

        if (Paused(fg) is { } pause)
        {
            string name = fg.CurrentExePath is { } gp ? Path.GetFileName(gp) : "?";
            LastDecision = $"{name}: {pause}";
            LastWord = new WordInfo(name, "", false, pause);
            return false;
        }

        // UIPI: Windows silently drops input injected into an admin window from a
        // normal process. Fixing would swallow the Space and type nothing.
        if (fg.CurrentIsElevated && !Environment.IsPrivilegedProcess)
        {
            string app = fg.CurrentExePath is { } p0 ? Path.GetFileName(p0) : "?";
            LastDecision = $"{app}: elevated";
            LastWord = new WordInfo(app, "", false, "elevated");
            return false;
        }

        IntPtr cur = LanguageManager.CurrentHkl();
        bool curLatin = LanguageManager.IsLatin(cur);
        string fromLang = LangOf(cur);
        // Typing in a Russian layout that is switched off in the settings: not ours.
        if (fromLang == "ru" && !AppSettings.Current.RussianEnabled) return false;

        string? typed = Render(_word, cur);
        if (typed is null) return false;

        var opts = Options(lists);
        var targets = new List<InputLanguage>();
        var readings = new List<Reading>();
        foreach (var l in LanguageManager.ConversionSet())
        {
            if (LanguageManager.IsLatin(l.Hkl) == curLatin || Render(_word, l.Hkl) is not { } text) continue;
            targets.Add(l);
            readings.Add(new Reading(l.Lang, text,
                WordDecider.Decide(typed, text, fromLang, l.Lang, opts, WordRanks.Embedded)));
        }
        if (targets.Count == 0) return false;

        int pick = Math.Max(0, LayoutChooser.PickFix(readings, _cyrillic, WordRanks.Embedded));
        var other = targets[pick];
        string alt = readings[pick].Text;
        var d = readings[pick].Decision;
        LastDecision = $"{typed} → {alt}: {(d.Convert ? "FIX" : "keep")} · {d.Reason}";
        LastWord = new WordInfo(typed, alt, d.Convert, d.Reason);
        if (!d.Convert) return false;

        string removed = typed, inserted = alt;
        if (_prev is { } p && p.Hkl == cur)
        {
            string? pt = Render(p.Keys, cur), pa = Render(p.Keys, other.Hkl);
            if (pt != null && pa != null &&
                WordDecider.ShouldFixPrevious(pt, pa, fromLang, other.Lang, opts, WordRanks.Embedded))
            {
                removed = pt + " " + typed;
                inserted = pa + " " + alt;
            }
        }

        // Chromium/Firefox address bars inline-autocomplete: the suggested tail is
        // selected after the caret, and the first Backspace would only delete it.
        bool addressBar = InAddressBar();

        if (TooLate() || !KeystrokeReplacer.SendReplacement(removed.Length, inserted, boundaryVk, dropSuggestion: addressBar))
            return false;

        LanguageManager.Switch(other.Hkl);
        NoteCyrillic(other.Lang);
        Interlocked.Increment(ref _fixCount);
        _lastInserted = inserted;
        if (removed == typed) _fixedToHkl = other.Hkl; // only this word on screen, now in the other layout
        LastChange = new Change(removed, inserted, WordDecider.Normalize(typed));

        _prev = null;
        _last = boundaryVk == NativeMethods.VK_SPACE
            ? new LastFix(removed, inserted, cur, WordDecider.Normalize(typed))
            : null; // after Tab/Enter the caret has left the word — no undo
        return true;
    }

    private bool TrySpell(ushort boundaryVk, string shown)
    {
        if (_spellSlow >= 3) return false;
        if (BlockReason() != null) return false;

        int end = shown.Length;
        while (end > 0 && !char.IsLetter(shown[end - 1])) end--;
        string core = shown[..end], tail = shown[end..];
        if (core.Length < 3) return false;

        IntPtr cur = LanguageManager.CurrentHkl();
        string lang = LangOf(cur);
        if (lang == "ru" && !AppSettings.Current.RussianEnabled) return false;
        _spell ??= new SpellService();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var verdict = _spell.Check(core, lang);
        sw.Stop();
        if (sw.ElapsedMilliseconds > 120 && ++_spellSlow >= 3)
            LastDecision = "spell check too slow — paused until restart";
        if (verdict is null) return false;

        string? fix = SpellRules.PickCorrection(core, verdict, lang, WordRanks.Embedded, _lists.Never);
        if (fix is null || fix == core) return false;

        string inserted = fix + tail;
        bool addressBar = InAddressBar();
        if (TooLate() || !KeystrokeReplacer.SendReplacement(shown.Length, inserted, boundaryVk, dropSuggestion: addressBar))
            return false;

        Interlocked.Increment(ref _fixCount);
        LastChange = new Change(shown, inserted, WordDecider.Normalize(core));
        LastDecision = $"{core} → {fix}: SPELL";
        LastWord = new WordInfo(core, fix, true, "spell");
        _lastInserted = inserted;
        _prev = null;
        _last = boundaryVk == NativeMethods.VK_SPACE
            ? new LastFix(shown, inserted, cur, WordDecider.Normalize(core))
            : null;
        return true;
    }

    /// <summary>The manual-fix hotkey was pressed. If the last thing that happened
    /// was an auto-fix (nothing typed since), put back what was typed and learn
    /// the word. Returns false when there is nothing to undo. UI thread.</summary>
    public bool TryUndoLast()
    {
        LastFix? f;
        lock (_gate)
        {
            f = _last;
            if (f is null) return false;
            _last = null;
            _word.Clear();
            _dirty = _fragment = _mixed = false;
            _prev = null;
            // The word is back as typed: another press flips it again.
            if (_typed is { } t) _typed = t with { Hkl = f.FromHkl, Converted = false, Seen = new[] { f.FromHkl } };
        }

        // The hotkey's Ctrl/Alt are still held: injected Backspaces would become
        // Ctrl+Backspace (delete a whole word). Wait until they are released.
        AfterKeysReleased(() =>
        {
            // Remove the inserted text + the space we typed, put back the original + space.
            KeystrokeReplacer.SendReplacement(f.Inserted.Length + 1, f.Removed, NativeMethods.VK_SPACE);
            LanguageManager.Switch(f.FromHkl);
        }, () =>
        {
            LastDecision = $"undo: {f.Inserted} → {f.Removed}";
            LastWord = new WordInfo(f.Inserted, f.Removed, false, "undo");
            Interlocked.Increment(ref _undoCount);
            LastChange = new Change(f.Inserted, f.Removed, null, Undone: true);

            if (AppSettings.Current.AutoFixLearnFromUndo && UserWords.AddNever(f.LearnKey))
                Undone?.Invoke(f.LearnKey);
        });
        return true;
    }

    /// <summary>Runs <paramref name="send"/> once Ctrl/Alt/Shift/Win are up: held, they would
    /// turn the Backspaces into shortcuts. Then <paramref name="done"/> on the UI thread. If
    /// the keys stay down or the user has moved to another window, the text is not touched,
    /// so nothing is learned either and the buffer, which assumes the change, is dropped.</summary>
    private void AfterKeysReleased(Action send, Action done)
    {
        var window = NativeMethods.GetForegroundWindow();
        System.Threading.Tasks.Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (ModifierHeld() || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0)
            {
                if (sw.ElapsedMilliseconds > 1500) { Reset(); return; }
                Thread.Sleep(10);
            }
            if (NativeMethods.GetForegroundWindow() != window) { Reset(); return; }
            send();
            _ui.InvokeAsync(() => { done(); StateChanged?.Invoke(); });
        });
    }

    /// <summary>The manual hotkey with nothing to undo: rewrite the word just typed
    /// (or the one right before the spaces just typed) in the other layout. Works
    /// from the buffered keystrokes, so it needs no UI Automation and behaves the
    /// same in every app; a second press flips the word back. Returns false when
    /// there is no clean word to convert (the caller then falls back to reading
    /// the field). UI thread.</summary>
    public bool TryConvertLastWord()
    {
        if (App.Privacy?.Sensitive == true) return false;
        var fg = App.AppEnforcer;
        fg.RefreshCurrent();
        if (fg.CurrentPid == OwnPid) return false;
        if (fg.CurrentIsElevated && !Environment.IsPrivilegedProcess) return false;

        string typed, alt;
        int trailing;
        IntPtr to;
        bool learn;
        lock (_gate)
        {
            List<Stroke> keys;
            IntPtr from;
            IReadOnlyList<IntPtr> seen;
            bool atCaret;
            if (!_fragment && _word.Count > 0)
            {
                keys = _word;
                from = _manual ? _manualHkl : LanguageManager.CurrentHkl();
                seen = _manual ? _manualSeen : new[] { from };
                trailing = 0;
                learn = !_manual;
                atCaret = true;
            }
            else if (_typed is { } t)
            {
                keys = t.Keys;
                from = t.Hkl;
                seen = t.Seen;
                trailing = t.Trailing;
                learn = !t.Converted;
                atCaret = false;
            }
            else return false;

            if (Render(keys, from) is not { } a || NextReading(keys, seen) is not { } next || next.Text == a) return false;
            typed = a;
            alt = next.Text;
            to = next.Hkl;
            seen = next.Seen;
            NoteCyrillic(LangOf(to));

            if (atCaret) { _manual = true; _manualHkl = _wordHkl = to; _manualSeen = seen; }
            else _typed = _typed! with { Hkl = to, Converted = true, Seen = seen };
            _last = null;
            _prev = null;
        }

        // Address-bar inline autocomplete selects a tail after the caret.
        bool addressBar = trailing == 0 && InAddressBar();
        int back = typed.Length + trailing;
        string text = alt + new string(' ', trailing);
        AfterKeysReleased(() =>
        {
            KeystrokeReplacer.SendReplacement(back, text, dropSuggestion: addressBar);
            LanguageManager.Switch(to);
        }, () =>
        {
            LastDecision = $"hotkey: {typed} → {alt}";
            LastWord = new WordInfo(typed, alt, true, "hotkey");
            LastChange = new Change(typed, alt, null);
            if (learn) UserWords.LearnFromHotkey(typed, alt);
            else UserWords.ForgetHotkey(typed); // pressed again: that reading was not it
        });
        return true;
    }

    /// <summary>What the hotkey shows next: a layout not shown yet that changes the text,
    /// the likeliest word first; after the last one, back to what was typed. With two
    /// layouts that is a plain flip, with Russian on it goes round all three.</summary>
    private (string Text, IntPtr Hkl, IReadOnlyList<IntPtr> Seen)? NextReading(List<Stroke> keys, IReadOnlyList<IntPtr> seen)
    {
        var set = LanguageManager.ConversionSet();
        if (seen.Count == 0 || set.All(l => l.Hkl != seen[0])) return null;
        var shown = seen.Select(h => Render(keys, h)).ToHashSet();
        var langs = new List<InputLanguage>();
        var readings = new List<Reading>();
        // The context language first: it wins when no reading is a known word.
        foreach (var l in set.OrderBy(l => l.Lang == _cyrillic ? 1 : LanguageManager.IsLatin(l.Hkl) ? 0 : 2))
        {
            if (seen.Contains(l.Hkl) || Render(keys, l.Hkl) is not { } text || shown.Contains(text)) continue;
            langs.Add(l);
            readings.Add(new Reading(l.Lang, text));
        }
        if (langs.Count == 0)
            return seen.Count > 1 && Render(keys, seen[0]) is { } first ? (first, seen[0], new[] { seen[0] }) : null;
        int i = LayoutChooser.PickManual(readings, _cyrillic, WordRanks.Embedded);
        return (readings[i].Text, langs[i].Hkl, seen.Append(langs[i].Hkl).ToArray());
    }

    /// <summary>A word was undone and learned (UI thread): the tray says so.</summary>
    public event Action<string>? Undone;

    // ---- for tests: feed keys without a hook, see what the hotkey would take ----

    internal void Press(uint vk, bool shift = false)
    {
        lock (_gate)
        {
            _keyAt = Environment.TickCount64;
            _shift = shift;
            HandleKey(NativeMethods.WM_KEYDOWN, new NativeMethods.KBDLLHOOKSTRUCT { vkCode = vk });
            _shift = false;
        }
    }

    internal void PressInjected(uint vk, IntPtr extra)
    {
        lock (_gate)
            HandleKey(NativeMethods.WM_KEYDOWN, new NativeMethods.KBDLLHOOKSTRUCT
                { vkCode = vk, flags = NativeMethods.LLKHF_INJECTED, dwExtraInfo = extra });
    }

    /// <summary>"KEYS|trailing spaces", or null when the hotkey must read the field.</summary>
    internal string? HotkeyTarget()
    {
        lock (_gate)
        {
            static string K(List<Stroke> w) => string.Concat(w.Select(s => (char)s.Vk));
            if (!_fragment && _word.Count > 0) return K(_word) + "|0";
            return _typed is { } t ? $"{K(t.Keys)}|{t.Trailing}" : null;
        }
    }

    internal (string Text, IntPtr Hkl, IReadOnlyList<IntPtr> Seen)? NextReading(string keys, IReadOnlyList<IntPtr> seen)
        => NextReading(keys.Select(c => new Stroke(c, false, false)).ToList(), seen);

    internal bool WordIsDirty { get { lock (_gate) return _dirty; } }

    // ------------------------------------------------------------- helpers

    private static string? Render(List<Stroke> keys, IntPtr hkl)
    {
        var plain = KeyboardLayoutMap.ForwardMap(hkl);
        var shifted = KeyboardLayoutMap.ShiftedMap(hkl);
        var chars = new char[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            var k = keys[i];
            var map = k.Shift ? shifted : plain;
            if (!map.TryGetValue(k.Vk, out var s) || s.Length != 1) return null;
            char c = s[0];
            if (k.Caps && char.IsLetter(c))
                c = char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
            chars[i] = c;
        }
        return new string(chars);
    }

    private string LangOf(IntPtr hkl)
    {
        if (_langCache.TryGetValue(hkl, out var l)) return l;
        try { l = new CultureInfo((int)((long)hkl & 0xFFFF)).TwoLetterISOLanguageName.ToLowerInvariant(); }
        catch { l = ""; }
        _langCache[hkl] = l;
        return l;
    }

    /// <summary>The same rules for selected text.</summary>
    public AutoFixOptions CurrentOptions => Options(_lists);

    private static AutoFixOptions Options(Lists lists) => AppSettings.Current.AutoFixSensitivity switch
    {
        0 => new AutoFixOptions(lists.Never, lists.Always, 6, 0.92, RankRatio: int.MaxValue),
        2 => new AutoFixOptions(lists.Never, lists.Always, 4, 0.75),
        _ => new AutoFixOptions(lists.Never, lists.Always, 5, 0.85),
    };
}

/// <summary>The personal word lists, shared by auto-fix, the hotkey and Settings.</summary>
public static class UserWords
{
    public static bool AddNever(string word) => Add(AppSettings.Current.NeverConvert, word);
    public static bool AddAlways(string word) => Add(AppSettings.Current.AlwaysConvert, word);

    public static void Remove(List<string> list, string word)
    {
        list.RemoveAll(w => WordDecider.Normalize(w) == WordDecider.Normalize(word));
        AppSettings.Save();
        App.AutoFix?.InvalidateLists();
    }

    /// <summary>Hotkey fixed <paramref name="typed"/> into <paramref name="converted"/>:
    /// the typed form is clearly not a keeper, and the second time the same word
    /// needs a manual fix it goes into the always-list.</summary>
    public static void LearnFromHotkey(string typed, string converted)
    {
        var s = AppSettings.Current;
        if (!s.AutoFixLearnFromHotkey) return;
        string core = converted.Trim();
        int end = core.Length;
        while (end > 0 && !char.IsLetter(core[end - 1])) end--;
        core = core[..end];
        if (core.Length < 2 || core.Contains(' ') || !core.All(c => char.IsLetter(c) || WordDecider.IsInnerMark(c)))
            return;
        string key = WordDecider.Normalize(core);

        s.NeverConvert.RemoveAll(w => WordDecider.Normalize(w) == WordDecider.Normalize(typed.Trim()));
        // "руку" and "here" are the same keys and both are words. In the always-list "here"
        // would rewrite every correctly typed "руку", so this pair stays with the hotkey.
        if (WordDecider.IsKnownWord(typed, WordRanks.Embedded, s.RussianEnabled))
        {
            AppSettings.Save();
            App.AutoFix?.InvalidateLists();
            return;
        }
        int n = s.HotkeyFixCounts.TryGetValue(key, out var c0) ? c0 + 1 : 1;
        if (n >= 2)
        {
            s.HotkeyFixCounts.Remove(key);
            Add(s.AlwaysConvert, key);
        }
        else
        {
            s.HotkeyFixCounts[key] = n;
            AppSettings.Save();
        }
        App.AutoFix?.InvalidateLists();
    }

    /// <summary>The hotkey was pressed again on a word it had just converted: take
    /// back the one count <see cref="LearnFromHotkey"/> gave that reading.</summary>
    public static void ForgetHotkey(string converted)
    {
        string w = converted.Trim();
        int end = w.Length;
        while (end > 0 && !char.IsLetter(w[end - 1])) end--;
        if (AppSettings.Current.HotkeyFixCounts.Remove(WordDecider.Normalize(w[..end]))) AppSettings.Save();
    }

    private static bool Add(List<string> list, string word)
    {
        var w = WordDecider.Normalize(word.Trim());
        if (w.Length == 0 || list.Any(x => WordDecider.Normalize(x) == w)) return false;
        list.Add(w);
        AppSettings.Save();
        App.AutoFix?.InvalidateLists();
        return true;
    }
}
