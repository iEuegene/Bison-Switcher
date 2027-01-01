using System.IO;
using System.Reflection;
using System.Windows;
using Kright.Native;
using Kright.Services;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;

namespace Kright.Tests;

/// <summary>Starts the real app and saves every page as a PNG, so a broken XAML
/// resource or a cut-off text is seen before the release. CI only: it installs
/// keyboard hooks and a tray icon. Set BS_SHOTS to the output folder to run it.</summary>
[Collection("layouts")]
public class UiScreenshots
{
    [Fact]
    public void EveryPage_Renders()
    {
        if (Environment.GetEnvironmentVariable("BS_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        AppSettings.InMemoryOnly = true;
        Exception? error = null;
        int saved = 0;
        string live = "";

        var thread = new Thread(() =>
        {
            try
            {
                UseAppResources();
                var app = new App();
                app.InitializeComponent();
                app.DispatcherUnhandledException += (_, e) => { error = e.Exception; e.Handled = true; app.Shutdown(); };
                app.Startup += (_, _) => app.Dispatcher.InvokeAsync(async () =>
                {
                    SampleData();
                    typeof(App).GetMethod("ShowWindow", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(app, new object[] { 0 });
                    var w = app.Windows.OfType<MainWindow>().Single();
                    w.Activate();
                    foreach (var page in new[] { "Overview", "AutoFix", "Dict", "Apps", "Layout", "Text", "Scroll", "System", "Help", "Detect" })
                    {
                        ((System.Windows.Controls.RadioButton)w.FindName("Nav" + page)).IsChecked = true;
                        await Task.Delay(1200);
                        Save(w, Path.Combine(dir, page + ".png"));
                        if (w.FindName("Page" + page) is System.Windows.Controls.ScrollViewer sv && sv.ScrollableHeight > 1)
                        {
                            sv.ScrollToEnd();
                            await Task.Delay(300);
                            Save(w, Path.Combine(dir, page + "-end.png"));
                        }
                        saved++;
                    }
                    AppSettings.Current.RussianEnabled = true;
                    ((System.Windows.Controls.RadioButton)w.FindName("NavLayout")).IsChecked = true;
                    typeof(MainWindow).GetMethod("RefreshRussian", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, null);
                    await Task.Delay(400);
                    Save(w, Path.Combine(dir, "Layout-russian.png"));
                    AppSettings.Current.RussianEnabled = false;
                    using (var tray = TrayIcons.Normal.ToBitmap()) tray.Save(Path.Combine(dir, "tray.png"));
                    using (var tray = TrayIcons.Blind.ToBitmap()) tray.Save(Path.Combine(dir, "tray-password.png"));
                    await CheckHelp(w, dir);
                    live = await LiveTextCheck.RunAsync();
                    File.WriteAllText(Path.Combine(dir, "hotkeys.txt"), live);
                    app.Shutdown();
                }, DispatcherPriority.Background).Task.Unwrap().ContinueWith(t =>
                {
                    if (t.Exception is null) return;
                    error = t.Exception;
                    app.Dispatcher.Invoke(app.Shutdown);
                });
                app.Run();
            }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(90)), "the app did not finish");
        Assert.True(error is null, error?.ToString());
        Assert.Equal(10, saved);
        Assert.DoesNotContain("FAIL", live);
    }

    /// <summary>Clicks through the help the way a user would, at the smallest window size.</summary>
    private static async Task CheckHelp(MainWindow w, string dir)
    {
        (w.Width, w.Height) = (w.MinWidth, w.MinHeight);
        ((FrameworkElement)w.FindName("NavDetect")).Visibility = Visibility.Visible; // the fullest menu
        var search = (System.Windows.Controls.TextBox)w.FindName("HelpSearch");
        var list = (System.Windows.Controls.ListBox)w.FindName("HelpList");
        var title = (System.Windows.Controls.TextBlock)w.FindName("HelpTitle");
        string Title() => string.Concat(title.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text));

        ((System.Windows.Controls.RadioButton)w.FindName("NavText")).IsChecked = true;
        w.OpenHelp();
        await Task.Delay(300);
        Assert.Equal("Чиста вставка", Title()); // F1 on the "Текст" page
        Save(w, Path.Combine(dir, "Help-small.png"));

        // The whole menu is visible and doesn't run into the switch below it.
        var root = (FrameworkElement)w.Content;
        double Bottom(string name) { var el = (FrameworkElement)w.FindName(name); return el.TranslatePoint(new System.Windows.Point(0, el.ActualHeight), root).Y; }
        var toggle = (FrameworkElement)w.FindName("SideState");
        Assert.True(Bottom("NavDetect") < toggle.TranslatePoint(new System.Windows.Point(0, 0), root).Y - 20, "the menu is cut off");

        // Every article opens, fits the width and has something in it.
        var scroll = (System.Windows.Controls.ScrollViewer)w.FindName("HelpScroll");
        foreach (var item in list.Items.OfType<System.Windows.Controls.ListBoxItem>().Where(i => i.Tag is HelpTopic).ToList())
        {
            list.SelectedItem = item;
            w.UpdateLayout();
            var t = (HelpTopic)item.Tag;
            Assert.Equal(t.Title, Title());
            var body = (System.Windows.Controls.StackPanel)w.FindName("HelpBody");
            Assert.NotEmpty(body.Children);
            Assert.True(body.ActualWidth > 250 && body.ActualWidth <= scroll.ViewportWidth, t.Id);
        }

        search.Text = "utm";
        await Task.Delay(200);
        Assert.Equal("Чиста вставка", Title());
        Save(w, Path.Combine(dir, "Help-search.png"));
        NativeMethods.LoadKeyboardLayout("00000422", 0);
        search.Text = "gfhjkm"; // "пароль" in the wrong layout
        Assert.NotEmpty(list.Items);
        search.Text = "zzzz";
        Assert.Empty(list.Items);
        Assert.Equal(Visibility.Visible, ((FrameworkElement)w.FindName("HelpEmpty")).Visibility);
        search.Text = "";
    }

    /// <summary>In memory only, nothing is saved to the settings file.</summary>
    private static void SampleData()
    {
        var s = AppSettings.Current;
        s.AlwaysConvert.AddRange(new[] { "сніппет", "беклінк", "тайтл", "лонгрід" });
        s.NeverConvert.AddRange(new[] { "vfrcbv", "ntcn", "cmd", "kpi" });
        var layout = LanguageManager.Enabled()[0];
        s.AppLanguageRules.Add(new AppLanguageRule
            { AppName = "Telegram", ExePath = "", HklValue = (long)layout.Hkl, LayoutName = layout.Name });
        s.SpellCheckEnabled = s.SmoothScrollEnabled = true;
        const BindingFlags field = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(AutoFixEngine).GetField("_fixCount", field)!.SetValue(App.AutoFix, 24);
        typeof(AutoFixEngine).GetField("_undoCount", field)!.SetValue(App.AutoFix, 2);
        typeof(AutoFixEngine).GetProperty(nameof(AutoFixEngine.LastChange))!
            .SetValue(App.AutoFix, new AutoFixEngine.Change("ghbdsn", "привіт", "ghbdsn"));
    }

    /// <summary>pack://application URIs (the fonts) look in the entry assembly, which
    /// is the test host here, and WPF lets it be set only once.</summary>
    private static void UseAppResources()
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var app = typeof(App).Assembly;
        typeof(System.Windows.Application).GetField("_resourceAssembly", any)?.SetValue(null, app);
        typeof(System.Windows.Navigation.BaseUriHelper).GetField("_resourceAssembly", any)?.SetValue(null, app);
    }

    private static void Save(Window w, string path)
    {
        var root = (FrameworkElement)w.Content;
        var bmp = new RenderTargetBitmap((int)root.ActualWidth * 2, (int)root.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
        bmp.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        png.Save(f);
    }
}
