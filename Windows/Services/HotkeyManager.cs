using System.Windows.Interop;
using Kright.Native;

namespace Kright.Services;

/// <summary>Registers a system-wide hotkey via RegisterHotKey and raises
/// <see cref="Triggered"/> when pressed. Uses a message-only window to receive
/// WM_HOTKEY. Supports re-recording the combo.</summary>
public sealed class HotkeyManager : IDisposable
{
    private const int HotkeyId = 1;
    private readonly HwndSource _source;
    private readonly System.Windows.Threading.DispatcherTimer _retry;
    public event Action? Triggered;

    private readonly Func<AppSettings, bool> _enabled;
    private readonly Action<AppSettings, uint, uint> _store;

    /// <summary>False while another app owns the combo; a timer keeps retrying, so
    /// closing that app (e.g. dotSwitcher on PageUp) frees it without a restart.</summary>
    public bool IsRegistered { get; private set; }

    public uint Modifiers { get; private set; }   // MOD_* flags
    public uint VirtualKey { get; private set; }

    public HotkeyManager(Func<AppSettings, bool> enabled, Func<AppSettings, (uint Mods, uint Vk)> load,
                         Action<AppSettings, uint, uint> store)
    {
        _enabled = enabled;
        _store = store;
        // Message-only window (HWND_MESSAGE = -3).
        var p = new HwndSourceParameters("BisonSwitcherHotkey")
        {
            ParentWindow = new IntPtr(-3),
            WindowStyle = 0
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);

        _retry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _retry.Tick += (_, _) => Register();

        (Modifiers, VirtualKey) = load(AppSettings.Current);
        Register();
    }

    public string DisplayString => Describe(Modifiers, VirtualKey);

    /// <summary>Saves and registers a new combo. Returns false if the OS refused it
    /// (another app owns it); it stays saved and is retried every few seconds.</summary>
    public bool Update(uint modifiers, uint vk)
    {
        Modifiers = modifiers;
        VirtualKey = vk;
        _store(AppSettings.Current, modifiers, vk);
        AppSettings.Save();
        return Register();
    }

    /// <summary>Registers the current combo. Returns false if the OS rejected it
    /// (e.g. another app already owns that hotkey).</summary>
    public bool Register()
    {
        NativeMethods.UnregisterHotKey(_source.Handle, HotkeyId);
        if (!_enabled(AppSettings.Current)) { _retry.Stop(); return IsRegistered = true; } // switched off: nothing to report
        IsRegistered = NativeMethods.RegisterHotKey(_source.Handle, HotkeyId,
            Modifiers | NativeMethods.MOD_NOREPEAT, VirtualKey);
        if (IsRegistered) _retry.Stop(); else _retry.Start();
        return IsRegistered;
    }

    /// <summary>Keys that may serve as a hotkey on their own, like dotSwitcher's
    /// PageUp: they type nothing, so taking them over can't eat a letter.</summary>
    public static bool AllowsNoModifier(uint vk) =>
        vk is 0x13 /* Pause */ or 0x21 /* PageUp */ or 0x22 /* PageDown */ or 0x2D /* Insert */
            or 0x91 /* Scroll Lock */ or 0x5D /* Menu */
        || (vk >= 0x70 && vk <= 0x87); /* F1–F24 */

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            Triggered?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public static string Describe(uint mods, uint vk)
    {
        string s = "";
        if ((mods & NativeMethods.MOD_CONTROL) != 0) s += "Ctrl+";
        if ((mods & NativeMethods.MOD_ALT) != 0) s += "Alt+";
        if ((mods & NativeMethods.MOD_SHIFT) != 0) s += "Shift+";
        if ((mods & NativeMethods.MOD_WIN) != 0) s += "Win+";
        return s + KeyName(vk);
    }

    private static string KeyName(uint vk)
    {
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();           // A-Z
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();           // 0-9
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x6F}";                  // F1-F24
        return vk switch
        {
            0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x13 => "Pause",
            0x20 => "Space", 0x21 => "PageUp", 0x22 => "PageDown", 0x23 => "End",
            0x24 => "Home", 0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓",
            0x2C => "PrintScreen", 0x2D => "Insert", 0x2E => "Delete",
            0x5D => "Menu", 0x91 => "ScrollLock",
            _ => $"VK{vk:X2}",
        };
    }

    public void Dispose()
    {
        _retry.Stop();
        NativeMethods.UnregisterHotKey(_source.Handle, HotkeyId);
        _source.Dispose();
    }
}
