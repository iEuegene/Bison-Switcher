using System.IO;
using System.Text.Json;
using Kright.Native;

namespace Kright.Services;

/// <summary>JSON-backed settings in %APPDATA%\BisonSwitcher\settings.json
/// (first run imports %APPDATA%\Kright\settings.json if present).</summary>
public sealed class AppSettings
{
    // Default hotkey: Ctrl+Alt+K (avoids clobbering single-modifier shortcuts).
    public uint HotkeyModifiers { get; set; } = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;
    public uint HotkeyVk { get; set; } = 0x4B; // 'K'
    // Clean paste: Ctrl+Alt+Shift+V.
    public bool CleanPasteEnabled { get; set; } = true;
    public uint CleanPasteModifiers { get; set; } = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT;
    public uint CleanPasteVk { get; set; } = 0x56; // 'V'
    /// <summary>Straight quotes and apostrophes, en dash instead of em dash.</summary>
    public bool CleanPasteTypography { get; set; } = true;
    /// <summary>Remove utm_*, gclid, fbclid… from links.</summary>
    public bool CleanPasteTrackers { get; set; } = true;
    // Letter case of the selection: Ctrl+Alt+Shift+C. Not Ctrl+Alt+U, the default up to 1.13.1:
    // right Alt is Ctrl+Alt for Windows, and right Alt+Г types ґ.
    public bool CaseEnabled { get; set; } = true;
    public uint CaseModifiers { get; set; } = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT;
    public uint CaseVk { get; set; } = 0x43; // 'C'
    /// <summary>Two quick Shift taps do the same as the hotkey. Off by default.</summary>
    public bool DoubleShiftEnabled { get; set; } = false;
    // On by default: switch to English on email / URL / password fields.
    public bool AutoEnglishOnLatinFields { get; set; } = true;

    /// <summary>Show the Detect tab (developer tool). Hidden by default.</summary>
    public bool DebugMode { get; set; } = false;

    /// <summary>Auto-update consent: null = not asked yet (prompt on first run),
    /// true = check automatically, false = manual only. Mirrors Sparkle's
    /// first-run "Check for updates automatically?" prompt on macOS.</summary>
    public bool? AutoUpdateCheck { get; set; } = null;

    public bool AppLanguageRulesEnabled { get; set; } = true;
    public List<AppLanguageRule> AppLanguageRules { get; set; } = new();

    // ---- Auto-fix (wrong-layout words corrected as you type) ----
    public bool AutoFixEnabled { get; set; } = true;
    // Undo is the manual-fix hotkey pressed right after a fix. Backspace no longer
    // undoes (1.6.0): it made fixing an ending or a space impossible. Old settings
    // files still carry "AutoFixUndoOnBackspace"; System.Text.Json ignores it.
    /// <summary>An undone word goes to <see cref="NeverConvert"/>.</summary>
    public bool AutoFixLearnFromUndo { get; set; } = true;
    /// <summary>A word fixed twice with the hotkey goes to <see cref="AlwaysConvert"/>.</summary>
    public bool AutoFixLearnFromHotkey { get; set; } = true;
    /// <summary>0 = careful, 1 = normal, 2 = bold. Only affects words that are
    /// in neither dictionary (dictionary hits are decided the same way).</summary>
    public int AutoFixSensitivity { get; set; } = 1;
    /// <summary>Fix typos with the Windows spell checker (off by default).</summary>
    public bool SpellCheckEnabled { get; set; } = false;
    /// <summary>Capital letter for the first word after ". ", "! ", "? ".</summary>
    public bool AutoCapitalize { get; set; } = true;
    /// <summary>Russian as a third layout. Off by default: BS works with Ukrainian and
    /// English, and a Russian layout installed in Windows is ignored.</summary>
    public bool RussianEnabled { get; set; } = false;
    /// <summary>Words (as typed, lower-case) auto-fix must leave alone.</summary>
    public List<string> NeverConvert { get; set; } = new();
    /// <summary>Words (as they SHOULD read, lower-case) auto-fix always produces.</summary>
    public List<string> AlwaysConvert { get; set; } = new();
    public Dictionary<string, int> HotkeyFixCounts { get; set; } = new();
    /// <summary>No auto-fix in games (the hotkey still works there).</summary>
    public bool AutoFixDisableInGames { get; set; } = true;
    /// <summary>Apps where auto-fix is off (the hotkey still works there).</summary>
    public List<ExcludedApp> AutoFixExcludedApps { get; set; } = ExcludedApp.Defaults();

    /// <summary>Check GitHub for a newer release once a day.</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    public DateTime? LastUpdateCheckUtc { get; set; }
    /// <summary>Last version the tray already announced, so it's announced once.</summary>
    public string? LastNotifiedVersion { get; set; }

    /// <summary>Switch to English when the browser address bar gets focus.</summary>
    public bool AutoEnglishInAddressBar { get; set; } = true;

    public bool ContactLanguageRulesEnabled { get; set; } = true;
    public List<ContactLanguageRule> ContactLanguageRules { get; set; } = new();

    // ---- Smooth scrolling (mouse wheel) ----
    /// <summary>Off by default: colleagues get the same BS until they opt in.</summary>
    public bool SmoothScrollEnabled { get; set; } = false;
    /// <summary>0 = soft, 1 = standard, 2 = fast, 3 = own values below.</summary>
    public int ScrollPreset { get; set; } = 1;
    /// <summary>Distance per click, % of the normal Windows click.</summary>
    public int ScrollStepPercent { get; set; } = 100;
    public int ScrollDurationMs { get; set; } = 360;
    /// <summary>Multiplier for fast series of clicks (1 = none).</summary>
    public double ScrollAcceleration { get; set; } = 2.0;
    /// <summary>Shift + wheel (horizontal scrolling) is smoothed too.</summary>
    public bool ScrollShiftSmooth { get; set; } = true;
    public bool ScrollDisableInGames { get; set; } = true;
    /// <summary>LibreOffice Calc rows: 0/1/2 = way of sending one row (being
    /// tested on real machines), 3 = leave Calc's own scrolling alone.</summary>
    public int CalcScrollMethod { get; set; } = 0;
    /// <summary>Apps where the wheel stays as Windows makes it.</summary>
    public List<ExcludedApp> ScrollExcludedApps { get; set; } = new();

    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BisonSwitcher");
    private static readonly string LegacyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kright", "settings.json");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    /// <summary>For tests that run the real app: sample data must not reach the user's file.</summary>
    internal static bool InMemoryOnly { get; set; }

    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    private static AppSettings Load()
    {
        var s = SettingsFile.Read<AppSettings>(FilePath)
            // First run after the rename: carry over the Kright settings (rules, hotkey…).
            ?? SettingsFile.Read<AppSettings>(LegacyFilePath)
            ?? new AppSettings();
        s.Migrate();
        return s;
    }

    /// <summary>1 = the letter-case hotkey no longer takes ґ away.</summary>
    public int SettingsVersion { get; set; }

    internal void Migrate()
    {
        if (SettingsVersion >= 1) return;
        SettingsVersion = 1;
        if (CaseVk != 0x55 || CaseModifiers != (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT)) return;
        var fresh = new AppSettings();
        (CaseModifiers, CaseVk) = (fresh.CaseModifiers, fresh.CaseVk);
    }

    /// <summary>The settings and the dictionary could not be written to disk.</summary>
    public static event Action<string>? SaveFailed;

    public static void Save()
    {
        if (InMemoryOnly) return;
        try { SettingsFile.Write(FilePath, Current); }
        catch (Exception e) { SaveFailed?.Invoke(e.Message); }
    }
}

/// <summary>An app excluded from auto-fix, matched by executable file name so it
/// survives app updates that move the install folder (Teams, Discord…).</summary>
public sealed class ExcludedApp
{
    public string ExeName { get; set; } = "";
    public string AppName { get; set; } = "";
    /// <summary>Full path when added from a running app (for the icon); may be empty.</summary>
    public string ExePath { get; set; } = "";

    public static List<ExcludedApp> Defaults() => new()
    {
        new() { ExeName = "WindowsTerminal.exe", AppName = "Windows Terminal" },
        new() { ExeName = "cmd.exe", AppName = "Command Prompt" },
        new() { ExeName = "powershell.exe", AppName = "Windows PowerShell" },
        new() { ExeName = "pwsh.exe", AppName = "PowerShell" },
        new() { ExeName = "Code.exe", AppName = "Visual Studio Code" },
        new() { ExeName = "devenv.exe", AppName = "Visual Studio" },
        new() { ExeName = "KeePassXC.exe", AppName = "KeePassXC" },
        new() { ExeName = "KeePass.exe", AppName = "KeePass" },
        new() { ExeName = "1Password.exe", AppName = "1Password" },
        new() { ExeName = "Bitwarden.exe", AppName = "Bitwarden" },
    };
}
