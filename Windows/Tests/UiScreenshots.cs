using System.IO;
using System.Reflection;
using System.Windows;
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
                    foreach (var page in new[] { "Overview", "AutoFix", "Dict", "Apps", "Layout", "Text", "Scroll", "System", "Detect" })
                    {
                        ((System.Windows.Controls.RadioButton)w.FindName("Nav" + page)).IsChecked = true;
                        await Task.Delay(1200);
                        Save(w, Path.Combine(dir, page + ".png"));
                        var sv = (System.Windows.Controls.ScrollViewer)w.FindName("Page" + page);
                        if (sv.ScrollableHeight > 1)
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
        Assert.Equal(9, saved);
        Assert.DoesNotContain("FAIL", live);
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
