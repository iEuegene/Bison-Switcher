using System.Diagnostics;
using System.Reflection;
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

        Put("купити iPhone", 0, 13); Selected(true);
        await Step("case 1", CaretWordFixer.ChangeCaseAsync, "Купити iPhone");
        await Step("case 2", CaretWordFixer.ChangeCaseAsync, "купити iphone");
        await Step("case 3", CaretWordFixer.ChangeCaseAsync, "КУПИТИ IPHONE");
        Put("один\r\nдва", 0, 9); Selected(true);
        await Step("case, two lines 1", CaretWordFixer.ChangeCaseAsync, "Один\r\nДва");
        await Step("case, two lines 2", CaretWordFixer.ChangeCaseAsync, "ОДИН\r\nДВА");

        bool kept = Clipboard.GetText() == "clipboard of the user";
        log.AppendLine($"{(kept ? "ok" : "FAIL")}  clipboard is back");

        Clipboard.SetText("«Київ» \u2014 https://a.ua/?utm_source=x");
        Put("", 0, 0);
        await Step("clean paste", () => CaretWordFixer.CleanPasteAsync(false), "\"Київ\" \u2013 https://a.ua/");
        kept = Clipboard.GetText().StartsWith('«');
        log.AppendLine($"{(kept ? "ok" : "FAIL")}  clipboard is back after the clean paste");
        w.Close();
        return log.ToString();
    }
}
