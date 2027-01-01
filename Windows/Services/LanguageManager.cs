using Kright.Native;

namespace Kright.Services;

public record InputLanguage(IntPtr Hkl, string Name, int LangId, bool IsCurrent)
{
    public bool IsEnglish => (LangId & 0xFF) == 0x09;   // LANG_ENGLISH
    public bool IsRussian => (LangId & 0x3FF) == 0x19;  // LANG_RUSSIAN
    /// <summary>2-letter ISO code (lowercased) — Name is already the ISO code.</summary>
    public string Lang => Name.ToLowerInvariant();
}

/// <summary>Enumerates installed keyboard layouts and switches the foreground
/// app's input language (Windows analogue of macOS TIS input sources).</summary>
public static class LanguageManager
{
    public static List<InputLanguage> Enabled()
    {
        int count = NativeMethods.GetKeyboardLayoutList(0, Array.Empty<IntPtr>());
        if (count <= 0) return new();
        var buf = new IntPtr[count];
        NativeMethods.GetKeyboardLayoutList(count, buf);

        var current = CurrentHkl();
        var list = new List<InputLanguage>();
        foreach (var hkl in buf)
        {
            int langId = (int)((long)hkl & 0xFFFF);
            list.Add(new InputLanguage(hkl, NameFor(langId), langId, hkl == current));
        }
        return list;
    }

    /// <summary>Layouts BS works with: everything in Windows except Russian, which is
    /// off until the user turns it on (<see cref="AppSettings.RussianEnabled"/>).</summary>
    public static List<InputLanguage> Active() => Allowed(Enabled(), AppSettings.Current.RussianEnabled);

    internal static List<InputLanguage> Allowed(List<InputLanguage> all, bool russian)
        => russian ? all : all.Where(l => !l.IsRussian).ToList();

    /// <summary>The layouts that take part in conversion: one Latin, one Cyrillic (or
    /// other non-Latin), plus Russian when it is on. Empty if there is no pair.</summary>
    public static List<InputLanguage> ConversionSet() => ConversionSet(Active(), l => IsLatin(l.Hkl));

    internal static List<InputLanguage> ConversionSet(List<InputLanguage> active, Func<InputLanguage, bool> isLatin)
    {
        var latin = active.FirstOrDefault(isLatin);
        var main = active.FirstOrDefault(l => !isLatin(l) && !l.IsRussian);
        var russian = active.FirstOrDefault(l => l.IsRussian);
        var set = new List<InputLanguage>();
        if (latin is null || (main ?? russian) is null) return set;
        set.Add(latin);
        if (main != null) set.Add(main);
        if (russian != null) set.Add(russian);
        return set;
    }

    /// <summary>Layout of the field being typed into. Each thread has its own layout,
    /// and in Windows 11 Notepad and Store apps the field lives on another thread than
    /// the window, so the focused control is asked first.</summary>
    public static IntPtr CurrentHkl()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (FocusedWindow() is var focus && focus != IntPtr.Zero)
        {
            var hkl = HklOf(focus);
            if (hkl != IntPtr.Zero) return hkl;
        }
        var own = HklOf(hwnd);
        if (own != IntPtr.Zero) return own;
        // Classic consoles report no layout; the input belongs to their IME window.
        var ime = NativeMethods.ImmGetDefaultIMEWnd(hwnd);
        return ime == IntPtr.Zero ? IntPtr.Zero : HklOf(ime);
    }

    private static IntPtr HklOf(IntPtr hwnd)
    {
        uint thread = NativeMethods.GetWindowThreadProcessId(hwnd, out _);
        return thread == 0 ? IntPtr.Zero : NativeMethods.GetKeyboardLayout(thread);
    }

    /// <summary>The control with keyboard focus in the foreground app, or zero.</summary>
    public static IntPtr FocusedWindow()
    {
        var info = new NativeMethods.GUITHREADINFO
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.GUITHREADINFO>(),
        };
        return NativeMethods.GetGUIThreadInfo(0, ref info) ? info.hwndFocus : IntPtr.Zero;
    }

    private static long _switchedAt = long.MinValue / 2;

    /// <summary>BS itself has just asked the app to change the layout. The app does it
    /// a moment later, so for now the reported layout may still be the old one.</summary>
    public static bool JustSwitched => Environment.TickCount64 - Interlocked.Read(ref _switchedAt) < 1000;

    public static InputLanguage? Current() => Enabled().FirstOrDefault(l => l.IsCurrent);
    public static InputLanguage? FirstEnglish() => Enabled().FirstOrDefault(l => l.IsEnglish);

    /// <summary>Whether a layout types Latin letters (English, French, Spanish,
    /// German…) rather than a non-Latin script (Hebrew, Arabic, Cyrillic…).
    /// Decided from the characters the layout produces, so it's language-agnostic.</summary>
    public static bool IsLatin(IntPtr hkl)
    {
        var map = KeyboardLayoutMap.ForwardMap(hkl);
        uint[] keys = { 0x41, 0x53, 0x44, 0x46, 0x48, 0x47, 0x4A, 0x4B, 0x4C }; // A S D F H G J K L
        var letters = keys
            .Select(vk => map.TryGetValue(vk, out var s) && s.Length > 0 ? s[0] : '\0')
            .Where(char.IsLetter).ToList();
        if (letters.Count > 0)
            return letters.Count(LayoutConverter.IsLatin) * 2 >= letters.Count;
        // No usable letters (e.g. an IME-backed layout) — fall back to the
        // language code so a non-Latin IME isn't misread as Latin.
        return IsLatinLanguage(IsoCode(hkl));
    }

    private static string IsoCode(IntPtr hkl)
    {
        try
        {
            return new System.Globalization.CultureInfo((int)((long)hkl & 0xFFFF))
                .TwoLetterISOLanguageName.ToLowerInvariant();
        }
        catch { return ""; }
    }

    /// <summary>Best-effort: does this ISO language code use Latin script?
    /// Defaults to true for unknown codes; recognises common non-Latin scripts.
    /// Only used as a fallback when a layout exposes no character map.</summary>
    public static bool IsLatinLanguage(string lang)
    {
        var code = (lang ?? "").ToLowerInvariant();
        if (code.Length > 2) code = code.Substring(0, 2);
        var nonLatin = new HashSet<string>
        {
            "he", "iw", "ar", "fa", "ur", "ps", "sd",
            "ru", "uk", "be", "bg", "sr", "mk", "kk", "ky", "mn", "tg",
            "el", "hy", "ka", "zh", "ja", "ko", "yi",
            "th", "lo", "km", "my",
            "hi", "bn", "ta", "te", "kn", "ml", "gu", "pa", "si", "mr", "ne",
            "am", "ti",
        };
        return code.Length == 0 || !nonLatin.Contains(code);
    }

    /// <summary>First enabled Latin-script layout (prefers English), if any.</summary>
    public static InputLanguage? FirstLatin()
        => Enabled().FirstOrDefault(l => l.IsEnglish && IsLatin(l.Hkl))
           ?? Enabled().FirstOrDefault(l => IsLatin(l.Hkl));

    /// <summary>Switch the foreground window's input language to <paramref name="hkl"/>.</summary>
    public static void Switch(IntPtr hkl)
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return;
        Interlocked.Exchange(ref _switchedAt, Environment.TickCount64);
        NativeMethods.PostMessage(hwnd, NativeMethods.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
        // The field may run on its own thread with its own layout: ask it as well.
        var focus = FocusedWindow();
        if (focus != IntPtr.Zero && focus != hwnd &&
            NativeMethods.GetWindowThreadProcessId(focus, out _) != NativeMethods.GetWindowThreadProcessId(hwnd, out _))
            NativeMethods.PostMessage(focus, NativeMethods.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
    }

    public static void SwitchToNext()
    {
        var langs = Enabled();
        if (langs.Count < 2) return;
        int idx = langs.FindIndex(l => l.IsCurrent);
        var next = langs[(idx + 1) % langs.Count];
        Switch(next.Hkl);
    }

    private static string NameFor(int langId)
    {
        try
        {
            var ci = new System.Globalization.CultureInfo(langId & 0xFFFF);
            return ci.TwoLetterISOLanguageName.ToUpperInvariant(); // e.g. EN, HE, RU
        }
        catch { return $"0x{langId:X4}"; }
    }
}
