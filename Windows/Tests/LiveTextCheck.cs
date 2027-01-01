using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Clipboard = System.Windows.Clipboard;
using TextBox = System.Windows.Controls.TextBox;
using Kright.Native;
using Kright.Services;

namespace Kright.Tests;

/// <summary>The hotkeys against a real focused text box: real clipboard, real SendInput.
/// Runs inside <see cref="UiScreenshots"/>, which has the app started. Every line of the
/// report is "ok/FAIL, what, milliseconds until the text on screen was right".</summary>
internal static class LiveTextCheck
{
    /// <summary>Clipboard history opens the clipboard for a moment after every change, and a read
    /// that hits that moment throws. Only the read is repeated, whatever it finds counts.</summary>
    private static string ClipboardText()
    {
        for (int i = 0; ; i++)
        {
            try { return Clipboard.GetText(); }
            catch (COMException) when (i < 20) { Thread.Sleep(25); }
        }
    }

    public static async Task<string> RunAsync()
    {
        NativeMethods.LoadKeyboardLayout("00000422", 0);
        NativeMethods.LoadKeyboardLayout("00000409", 0);
        var box = new TextBox { AcceptsReturn = true, FontSize = 16 };
        var w = new Window { Width = 500, Height = 200, Content = box, Topmost = true };
        w.Show();
        w.Activate();
        box.Focus();
        await Task.Delay(500);
        var log = new StringBuilder();
        if (NativeMethods.GetForegroundWindow() != new System.Windows.Interop.WindowInteropHelper(w).Handle)
        {
            w.Close();
            return "skipped: no foreground window on this machine";
        }

        async Task Step(string name, Func<Task<bool>> action, string expected)
        {
            var sw = Stopwatch.StartNew();
            var run = action();
            while (box.Text != expected && sw.ElapsedMilliseconds < 3000) await Task.Delay(1);
            long ms = sw.ElapsedMilliseconds;
            bool ok = await run;
            await Task.Delay(50);
            log.AppendLine($"{(ok && box.Text == expected ? "ok" : "FAIL")}  {name}: {ms} ms"
                + (box.Text == expected ? "" : $"  got [{box.Text}]"));
        }
        void Put(string text, int start, int length)
        {
            box.Text = text;
            box.Select(start, length);
            // The user would have clicked or typed to get here.
            var f = typeof(AutoFixEngine).GetField("_activity", BindingFlags.NonPublic | BindingFlags.Instance)!;
            f.SetValue(App.AutoFix, (int)f.GetValue(App.AutoFix)! + 1);
        }
        void Selected(bool possible)
        {
            var g = (SelectionGuess)typeof(AutoFixEngine)
                .GetField("_selection", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(App.AutoFix)!;
            if (possible) g.Unknown(); else g.Gone();
        }

        Clipboard.SetText("clipboard of the user");

        Put("один ghbdsn", 11, 0); Selected(false);
        await Step("word before the caret, selection ruled out", CaretWordFixer.FixAsync, "один привіт");
        Put("один ghbdsn", 11, 0); Selected(true);
        await Step("word before the caret, selection possible", CaretWordFixer.FixAsync, "один привіт");

        Put("надішли pdsn до обіду", 0, 21); Selected(true);
        await Step("selection", CaretWordFixer.FixAsync, "надішли звіт до обіду");
        await Step("selection, second press", CaretWordFixer.FixAsync, "надішли pdsn до обіду");

        Put("ghbdsn\r\ncdsn", 0, 12); Selected(true);
        await Step("two lines", CaretWordFixer.FixAsync, "привіт\r\nсвіт");
        await Step("two lines, second press", CaretWordFixer.FixAsync, "ghbdsn\r\ncdsn");
        await Step("two lines, third press", CaretWordFixer.FixAsync, "привіт\r\nсвіт");

        Put("ghbdsn cdsn", 0, 11); Selected(false);
        await Step("selected by a menu command", CaretWordFixer.FixAsync, "привіт світ");

        // Address bar: with a suggested tail selected, and in the middle of the text.
        Task<bool> Bar() => Task.FromResult(KeystrokeReplacer.SendReplacement(3, "так", dropSuggestion: true));
        Put("nfr.com/page", 3, 9);
        await Step("address bar, suggestion", Bar, "так");
        Put("nfr/page", 3, 0);
        await Step("address bar, no suggestion", Bar, "так/page");

        Put("купити iPhone", 0, 13); Selected(true);
        await Step("case 1", CaretWordFixer.ChangeCaseAsync, "Купити iPhone");
        await Step("case 2", CaretWordFixer.ChangeCaseAsync, "купити iphone");
        await Step("case 3", CaretWordFixer.ChangeCaseAsync, "КУПИТИ IPHONE");
        Put("один\r\nдва", 0, 9); Selected(true);
        await Step("case, two lines 1", CaretWordFixer.ChangeCaseAsync, "Один\r\nДва");
        await Step("case, two lines 2", CaretWordFixer.ChangeCaseAsync, "ОДИН\r\nДВА");

        string now = ClipboardText();
        bool kept = now == "clipboard of the user";
        log.AppendLine($"{(kept ? "ok" : "FAIL")}  clipboard is back" + (kept ? "" : $" [{now}] formats: {string.Join(", ", Clipboard.GetDataObject()?.GetFormats(false) ?? Array.Empty<string>())}"));

        // The same many times in a row: losing the clipboard once in a while is the kind of
        // thing a single run doesn't show.
        int lost = 0, wrong = 0;
        string firstLoss = "";
        for (int i = 0; i < 40; i++)
        {
            Clipboard.SetText($"user text {i}");
            Put("один ghbdsn", 11, 0); Selected(i % 2 == 0);
            bool ok = await CaretWordFixer.FixAsync();
            await Task.Delay(20);
            if (ok ? box.Text != "один привіт" : box.Text != "один ghbdsn") wrong++;
            now = ClipboardText();
            if (now != $"user text {i}") { lost++; if (firstLoss == "") firstLoss = $" first: #{i} ok={ok} [{now}]"; }
        }
        log.AppendLine($"{(lost == 0 && wrong == 0 ? "ok" : "FAIL")}  40 in a row: clipboard lost {lost}, text wrong {wrong}{firstLoss}");

        var picture = new System.Windows.Media.Imaging.WriteableBitmap(7, 5, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null);
        Clipboard.SetImage(picture);
        Put("один ghbdsn", 11, 0); Selected(false);
        await Step("with a picture on the clipboard", CaretWordFixer.FixAsync, "один привіт");
        kept = Clipboard.ContainsImage() && Clipboard.GetImage() is { PixelWidth: 7, PixelHeight: 5 };
        log.AppendLine($"{(kept ? "ok" : "FAIL")}  the picture is back");

        // Another program holds the clipboard: do nothing rather than lose what is on it.
        Clipboard.SetText("clipboard of the user");
        using (var held = new ManualResetEventSlim())
        using (var free = new ManualResetEventSlim())
        {
            var holder = new Thread(() => { NativeMethods.OpenClipboard(IntPtr.Zero); held.Set(); free.Wait(20_000); NativeMethods.CloseClipboard(); });
            holder.Start();
            held.Wait();
            Put("один ghbdsn", 11, 0); Selected(false);
            var sw = Stopwatch.StartNew();
            bool did = await CaretWordFixer.FixAsync();
            long ms = sw.ElapsedMilliseconds;
            free.Set();
            holder.Join();
            await Task.Delay(100);
            kept = !did && box.Text == "один ghbdsn" && ClipboardText() == "clipboard of the user";
            log.AppendLine($"{(kept ? "ok" : "FAIL")}  clipboard held by another program: {ms} ms, did={did} [{box.Text}] [{ClipboardText()}]");
        }

        Clipboard.SetText("«Київ» \u2014 https://a.ua/?utm_source=x");
        Put("", 0, 0);
        await Step("clean paste", () => CaretWordFixer.CleanPasteAsync(false), "\"Київ\" \u2013 https://a.ua/");
        kept = ClipboardText().StartsWith('«');
        log.AppendLine($"{(kept ? "ok" : "FAIL")}  clipboard is back after the clean paste");

        Clipboard.SetText("Перший рядок абзацу з документа пере-\r\nвірка тексту і другий рядок тут.");
        const string lines = "Перший рядок абзацу з документа пере-\r\nвірка тексту і другий рядок тут.";
        const string joined = "Перший рядок абзацу з документа перевірка тексту і другий рядок тут.";
        Put("до ", 3, 0);
        await Step("paste from a PDF", () => CaretWordFixer.CleanPasteAsync(false), "до " + lines);
        await Step("second press joins", () => CaretWordFixer.CleanPasteAsync(false), "до " + joined);
        await Step("third press brings the lines back", () => CaretWordFixer.CleanPasteAsync(false), "до " + lines);
        Put("", 0, 0);
        await Step("two quick presses", async () =>
        {
            var one = CaretWordFixer.CleanPasteAsync(false);
            await Task.Delay(120);
            return await CaretWordFixer.CleanPasteAsync(false) && await one;
        }, joined);
        Put("ghbdsn ", 6, 0); Selected(false);
        await Step("paste pressed while the hotkey is still working", async () =>
        {
            var fix = CaretWordFixer.FixAsync();
            await Task.Delay(5);
            return await CaretWordFixer.CleanPasteAsync(false) && await fix;
        }, "привіт" + lines + " ");
        kept = ClipboardText() == lines;
        log.AppendLine($"{(kept ? "ok" : "FAIL")}  clipboard is back after joining");
        w.Close();
        return log.ToString();
    }
}
