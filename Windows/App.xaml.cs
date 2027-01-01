using System.Drawing;
using System.Media;
using System.Windows;
using System.Windows.Forms; // NotifyIcon (tray)
using Kright.Services;
using NetSparkleUpdater;
using NetSparkleUpdater.Enums;
using NetSparkleUpdater.SignatureVerifiers;
using Application = System.Windows.Application;

namespace Kright;

public partial class App : Application
{
    private NotifyIcon _tray = null!;
    private MainWindow? _window;
    private SparkleUpdater? _sparkle;

    // Sparkle auto-update feed (separate from macOS: Windows binaries + key differ).
    // Reachable over HTTPS by every install — works once the repo is public, else
    // host appcast-win.xml + the installer somewhere public and update this URL.
    private const string AppcastUrl =
        "https://raw.githubusercontent.com/walteryaron/Kright/main/appcast-win.xml";
    // Ed25519 PUBLIC key — paste the value printed by `netsparkle-generate-appcast
    // --generate-keys` (run once on the build machine; keep the private key safe).
    // SecurityMode.Strict means updates are REJECTED until this is set correctly.
    private const string Ed25519PublicKey = "uywCRbRonAfBNWIj9q2C6O7OtW4pBCinuktq094zyc4=";

    public static HotkeyManager Hotkey { get; private set; } = null!;
    public static HotkeyManager PasteHotkey { get; private set; } = null!;
    public static HotkeyManager CaseHotkey { get; private set; } = null!;
    public static FocusLanguageEnforcer Enforcer { get; private set; } = null!;
    public static AppLanguageEnforcer AppEnforcer { get; private set; } = null!;
    public static ContactLanguageEnforcer ContactEnforcer { get; private set; } = null!;
    public static PrivacyMonitor Privacy { get; private set; } = null!;
    public static AutoFixEngine AutoFix { get; private set; } = null!;
    /// <summary>Null until startup has created it; the mouse hook checks.</summary>
    public static SmoothScroller? Scroller { get; private set; }

    /// <summary>Newer release found by the last check, if any.</summary>
    public static ReleaseInfo? AvailableUpdate { get; set; }
    private System.Windows.Threading.DispatcherTimer? _updateTimer;

    private const string MutexName = @"Local\BisonSwitcher.SingleInstance";
    private static System.Threading.Mutex? _singleInstance;
    private ToolStripMenuItem? _autoFixItem;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains(SetupSupport.BeforeUninstallArg)) { Shutdown(SetupSupport.BeforeUninstall() ? 0 : 1); return; }
        if (e.Args.Contains(SetupSupport.AfterInstallArg) && SetupSupport.HandOverToAdminMode()) { Shutdown(); return; }

        // One copy only: autostart + installer shortcut + a manual launch would
        // otherwise stack keyboard hooks and fix every word twice.
        bool first;
        try { _singleInstance = new System.Threading.Mutex(true, MutexName, out first); }
        catch (UnauthorizedAccessException) { first = false; } // held by a copy with admin rights
        if (!first) { Shutdown(); return; }
        SetupSupport.Listen(() => Dispatcher.InvokeAsync(Shutdown));

        StartupManager.MigrateLegacy();

        // Parse the dictionaries and bigram models off the UI thread now, so the
        // first word typed doesn't pay for it inside the keyboard hook.
        System.Threading.Tasks.Task.Run(() =>
        {
            WordRanks.Embedded.Warm("uk", "en");
            if (AppSettings.Current.RussianEnabled) WordRanks.Embedded.Warm("ru");
            GibberishDetector.Supports("en");
        });

        Hotkey = new HotkeyManager(_ => true, s => (s.HotkeyModifiers, s.HotkeyVk),
            (s, m, vk) => (s.HotkeyModifiers, s.HotkeyVk) = (m, vk));
        Hotkey.Triggered += FixFocusedLayout;
        PasteHotkey = new HotkeyManager(s => s.CleanPasteEnabled, s => (s.CleanPasteModifiers, s.CleanPasteVk),
            (s, m, vk) => (s.CleanPasteModifiers, s.CleanPasteVk) = (m, vk));
        PasteHotkey.Triggered += CleanPaste;
        CaseHotkey = new HotkeyManager(s => s.CaseEnabled, s => (s.CaseModifiers, s.CaseVk),
            (s, m, vk) => (s.CaseModifiers, s.CaseVk) = (m, vk));
        CaseHotkey.Triggered += ChangeCase;

        Enforcer = new FocusLanguageEnforcer();
        Enforcer.StartIfEnabled();

        AppEnforcer = new AppLanguageEnforcer();
        AppEnforcer.Start();

        ContactEnforcer = new ContactLanguageEnforcer();
        ContactEnforcer.Start();

        Scroller = new SmoothScroller();
        Scroller.Start();

        AutoFix = new AutoFixEngine();
        AutoFix.DoubleShift += FixFocusedLayout;
        AutoFix.Start();
        AutoFix.Undone += word => ShowInfoBalloon("Більше не виправлятиму",
            $"\"{word}\" додано в \"Не виправляти\". Прибрати можна на сторінці \"Словник\".");
        // Once per run: otherwise the learned words would silently be gone after a restart.
        bool told = false;
        AppSettings.SaveFailed += why => Dispatcher.InvokeAsync(() =>
        {
            if (told) return;
            told = true;
            ShowInfoBalloon("Не вдалося зберегти налаштування", $"Нові слова й зміни зникнуть після перезапуску. Причина: {why}");
        });
        AppEnforcer.ForegroundChanged += AutoFix.FocusMoved;
        AppEnforcer.ForegroundChanged += AutoFix.RequestCapsSync;
        // Keys pressed on the lock screen never reach the hook, and sleep may drop it.
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        AutoFix.StateChanged += () => { if (_autoFixItem != null) _autoFixItem.Checked = AutoFix.Enabled; };

        SetupTray();

        // Blind mode: when a password field is focused, show a slashed-eye icon
        // and stop Kright reading the field (see FixFocusedLayout).
        Privacy = new PrivacyMonitor();
        Privacy.SensitiveChanged += OnSensitiveChanged;
        Privacy.Start();

        // Upstream's NetSparkle updater stays off (it would install the official
        // Kright). Bison Switcher checks its own GitHub releases instead.
        // SetupUpdater();
        SetupUpdateChecks();
    }

    // ---- Update checks (GitHub Releases) ----

    private void SetupUpdateChecks()
    {
        _updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(1);
            var s = AppSettings.Current;
            if (!s.AutoCheckUpdates) return;
            if (s.LastUpdateCheckUtc is { } last && DateTime.UtcNow - last < TimeSpan.FromHours(24)) return;
            await CheckForUpdatesAsync(notify: true);
        };
        _updateTimer.Start();
    }

    /// <summary>Checks GitHub; with <paramref name="notify"/> a newer version is
    /// announced once in the tray. Returns the release, or null if the check failed.</summary>
    public static async Task<ReleaseInfo?> CheckForUpdatesAsync(bool notify)
    {
        var r = await UpdateService.GetLatestAsync();
        if (r is null) return null;
        AppSettings.Current.LastUpdateCheckUtc = DateTime.UtcNow;
        AvailableUpdate = UpdateService.IsNewer(r) && r.SetupUrl != null ? r : null;
        if (notify && AvailableUpdate is { } u && AppSettings.Current.LastNotifiedVersion != u.Tag)
        {
            AppSettings.Current.LastNotifiedVersion = u.Tag;
            ((App)Current).ShowUpdateBalloon(u);
        }
        AppSettings.Save();
        return r;
    }

    private void ShowInfoBalloon(string title, string text)
    {
        if (_tray is null) return;
        _balloonIsUpdate = false;
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text;
        _tray.BalloonTipIcon = ToolTipIcon.None;
        _tray.ShowBalloonTip(4000);
    }

    private static void OnSessionSwitch(object s, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock
                     or Microsoft.Win32.SessionSwitchReason.ConsoleConnect
                     or Microsoft.Win32.SessionSwitchReason.RemoteConnect)
            AutoFix?.RequestRehook();
    }

    private static void OnPowerModeChanged(object s, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) AutoFix?.RequestRehook();
    }

    private bool _balloonIsUpdate;

    /// <summary>Restart BS: through the admin task, or as a normal process. The
    /// single-instance mutex is released first so the new copy can start.</summary>
    public static void Restart(bool elevated)
    {
        _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        _singleInstance = null;
        bool started = elevated ? StartupManager.RunElevatedTask() : StartupManager.StartUnelevated();
        if (started) { Current.Shutdown(); return; }
        // Staying: take the mutex back, or a second copy could start next to this one.
        _singleInstance = new System.Threading.Mutex(true, MutexName);
    }

    private void ShowUpdateBalloon(ReleaseInfo u)
    {
        _balloonIsUpdate = true;
        if (_tray is null) return;
        _tray.BalloonTipTitle = "Доступна нова версія Bison Switcher";
        _tray.BalloonTipText = $"Версія {u.Version.ToString(3)} вже на GitHub. Натисніть, щоб оновити.";
        _tray.BalloonTipIcon = ToolTipIcon.Info;
        _tray.ShowBalloonTip(8000);
    }

    // ---- Auto-update (NetSparkle) ----

    private void SetupUpdater()
    {
        _sparkle = new SparkleUpdater(
            AppcastUrl,
            new Ed25519Checker(SecurityMode.Strict, Ed25519PublicKey))
        {
            UIFactory = new NetSparkleUpdater.UI.WPF.UIFactory(),
            RelaunchAfterUpdate = true,
        };

        // First run: ask whether to check for updates automatically — parity with
        // Sparkle's first-run prompt on macOS, so the user consents to the only
        // network call this otherwise-offline app makes. The choice is persisted;
        // the tray's "Check for Updates…" item works regardless of the answer.
        if (AppSettings.Current.AutoUpdateCheck is null)
        {
            // Fully-qualified: System.Windows.Forms is also imported (tray) and
            // also has a MessageBox, so the bare name is ambiguous.
            var answer = System.Windows.MessageBox.Show(
                "Should Kright automatically check for updates? You can always " +
                "check for updates manually from the tray menu.",
                "Check for updates automatically?",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            AppSettings.Current.AutoUpdateCheck = answer == MessageBoxResult.Yes;
            AppSettings.Save();
        }

        // Scheduled background checks (true = also check once at launch) — only if
        // the user opted in.
        if (AppSettings.Current.AutoUpdateCheck == true)
            _ = _sparkle.StartLoop(true);
    }

    private void OnSensitiveChanged(bool sensitive)
    {
        _tray.Icon = sensitive ? TrayIcons.Blind : TrayIcons.Normal;
        _tray.Text = sensitive ? "Bison Switcher: поле пароля, не читаю" : "Bison Switcher";
    }

    // ---- Tray ----

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        _autoFixItem = new ToolStripMenuItem("Автовиправлення")
        {
            Checked = AutoFix.Enabled,
            CheckOnClick = true,
        };
        _autoFixItem.Click += (_, _) => AutoFix.Enabled = _autoFixItem.Checked;
        menu.Items.Add(_autoFixItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Налаштування", null, (_, _) => ShowWindow(tab: 1));
        menu.Items.Add("Довідка", null, (_, _) => ShowWindow(tab: 4));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Вийти з Bison Switcher", null, (_, _) => Shutdown());

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.Normal,
            Visible = true,
            Text = "Bison Switcher",
            ContextMenuStrip = menu
        };
        _tray.BalloonTipClicked += (_, _) => ShowWindow(tab: _balloonIsUpdate ? 2 : 3);
        _tray.MouseClick += (_, ev) =>
        {
            if (ev.Button == MouseButtons.Left) ToggleWindow();
        };
    }

    private void ToggleWindow()
    {
        if (_window is { IsVisible: true }) _window.Hide();
        else ShowWindow();
    }

    private void ShowWindow(int tab = 0)
    {
        _window ??= new MainWindow();
        _window.SelectTab(tab);
        _window.Show();
        _window.Activate();
    }

    // ---- The core action: fix the focused field's wrong-layout word ----

    public static void FixFocusedLayout()
    {
        // Right after an auto-fix the hotkey means "no, put it back".
        if (AutoFix.TryUndoLast()) return;

        // The word just typed (or the one before the spaces just typed), straight
        // from the keystroke buffer: works in every app, a second press flips back.
        if (AutoFix.TryConvertLastWord()) return;

        // Blind mode: never read or touch a password field.
        if (Privacy?.Sensitive == true) { SystemSounds.Beep.Play(); return; }

        // Something is selected, or the caret was moved (mouse, arrows), or the text was
        // typed earlier: convert the selection or else the word right before the caret,
        // never the whole field.
        AutoFix.Reset();
        if (CaretWordFixer.ForegroundIsConsole())
        {
            FixConsoleLastWord();
            return;
        }
        // Selecting to the line start would select cells, and Backspace would wipe one.
        if (CaretWordFixer.ForegroundIsSpreadsheet()) { SystemSounds.Beep.Play(); return; }
        _ = FixWordAtCaretAsync();
    }

    private static Task FixWordAtCaretAsync() => OrBeep(CaretWordFixer.FixAsync);

    /// <summary>Paste without formatting, tidied up (see <see cref="TextCleaner"/>).</summary>
    private static void CleanPaste()
    {
        if (!CanTypeHere()) { SystemSounds.Beep.Play(); return; }
        // A password goes in exactly as it is.
        bool asIs = Privacy?.Sensitive == true;
        _ = OrBeep(() => CaretWordFixer.CleanPasteAsync(asIs));
    }

    private static void ChangeCase()
    {
        if (!CanTypeHere() || Privacy?.Sensitive == true || CaretWordFixer.ForegroundIsConsole()
            || CaretWordFixer.ForegroundIsSpreadsheet()) { SystemSounds.Beep.Play(); return; }
        _ = OrBeep(CaretWordFixer.ChangeCaseAsync);
    }

    /// <summary>Windows drops input sent to an admin window by a normal program.</summary>
    private static bool CanTypeHere()
    {
        AppEnforcer.RefreshCurrent();
        return !AppEnforcer.CurrentIsElevated || Environment.IsPrivilegedProcess;
    }

    private static async Task OrBeep(Func<Task<bool>> action)
    {
        bool ok;
        try { ok = await action(); }
        catch { ok = false; }
        if (!ok) SystemSounds.Beep.Play();
    }

    /// <summary>Consoles: Ctrl+C would interrupt the running program, so read the
    /// buffer through UI Automation and retype just its last word.</summary>
    private static void FixConsoleLastWord()
    {
        var field = FocusInspector.Focused();
        if (field is null || field.IsPassword) { SystemSounds.Beep.Play(); return; }

        var s = LayoutConverter.Suggest(field.Value);
        if (s is null || !s.IsMeaningful) { SystemSounds.Beep.Play(); return; }
        if (s.ToHkl != IntPtr.Zero) LanguageManager.Switch(s.ToHkl);
        UserWords.LearnFromHotkey(s.Original, s.Converted);

        System.Threading.Tasks.Task.Run(() =>
        {
            // With Ctrl still down a Backspace deletes a whole word.
            if (CaretWordFixer.KeysReleased()) KeystrokeReplacer.ReplaceLastWord(s.Original.Length, s.Converted);
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        // Null-safe: a second instance shuts down before anything is created.
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        AutoFix?.Dispose();
        Scroller?.Dispose();
        Hotkey?.Dispose();
        PasteHotkey?.Dispose();
        CaseHotkey?.Dispose();
        AppEnforcer?.Dispose();
        ContactEnforcer?.Dispose();
        _sparkle?.Dispose();
        base.OnExit(e);
    }
}
