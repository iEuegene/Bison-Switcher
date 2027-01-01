using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Kright.Services;
using Color = System.Windows.Media.Color;
using Button = System.Windows.Controls.Button;
using RadioButton = System.Windows.Controls.RadioButton;
using Brush = System.Windows.Media.Brush;
using ListBoxItem = System.Windows.Controls.ListBoxItem;

namespace Kright;

/// <summary>The "Довідка" page: search on top, the list of topics on the left, the chosen
/// article on the right. The texts are in <see cref="HelpContent"/>.</summary>
public partial class MainWindow
{
    private Dictionary<string, RadioButton> _navByName = new();
    private bool _helpFilling;

    private void InitHelp()
    {
        _navByName = new()
        {
            ["overview"] = NavOverview, ["autofix"] = NavAutoFix, ["dict"] = NavDict, ["apps"] = NavApps,
            ["layout"] = NavLayout, ["text"] = NavText, ["scroll"] = NavScroll, ["system"] = NavSystem,
            ["detect"] = NavDetect, ["help"] = NavHelp,
        };
        FillHelpList();
    }

    /// <summary>Opens the article about the settings page that is on screen.</summary>
    public void OpenHelp()
    {
        string page = _navByName.FirstOrDefault(p => p.Value.IsChecked == true).Key ?? "overview";
        if (page != "help") ShowHelpTopic(HelpContent.ForPage(page));
        NavHelp.IsChecked = true;
        HelpSearch.Focus();
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e) => OpenHelp();

    private void ShowHelpTopic(string id)
    {
        if (HelpSearch.Text.Length > 0) HelpSearch.Text = ""; // the topic may be filtered out
        var item = HelpList.Items.OfType<ListBoxItem>().FirstOrDefault(i => (i.Tag as HelpTopic)?.Id == id);
        if (item is null) return;
        HelpList.SelectedItem = item;
        HelpList.ScrollIntoView(item);
    }

    private static string FillHotkeys(string s) => s
        .Replace("{hotkey}", App.Hotkey.DisplayString)
        .Replace("{paste}", App.PasteHotkey.DisplayString)
        .Replace("{case}", App.CaseHotkey.DisplayString);

    // ---- list ----

    private void FillHelpList()
    {
        string query = HelpSearch.Text.Trim();
        var found = HelpContent.Search(query, FillHotkeys);
        // BS doesn't fix typing in its own window, so a query in the wrong layout is read here.
        if (found.Count == 0 && string.Join(" ", query.Split(' ').Select(w =>
                LayoutConverter.ConvertWord(w) is { } s ? s.Converted : w)) is var other && other != query)
        {
            found = HelpContent.Search(other, FillHotkeys);
            if (found.Count > 0) query = other;
        }

        _helpQuery = query;
        _helpFilling = true;
        HelpList.Items.Clear();
        string? group = null;
        foreach (var t in found)
        {
            // Groups make sense in the full list; search results go by relevance.
            if (query.Length == 0 && t.Group != group)
            {
                group = t.Group;
                HelpList.Items.Add(new ListBoxItem
                {
                    Content = group, Style = (Style)FindResource("HelpGroup"), IsEnabled = false, Focusable = false,
                });
            }
            HelpList.Items.Add(new ListBoxItem
            {
                Content = new TextBlock { Text = t.Title, TextWrapping = TextWrapping.Wrap },
                Tag = t, Style = (Style)FindResource("HelpItem"),
            });
        }
        _helpFilling = false;
        HelpEmpty.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HelpArticle.Visibility = found.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        HelpClear.Visibility = HelpSearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        HelpHint.Visibility = HelpSearch.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

        var first = HelpList.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is HelpTopic);
        if (first is null) return;
        HelpList.SelectedItem = first;
        HelpList.ScrollIntoView(HelpList.Items[0]);
    }

    private string _helpQuery = "";

    private void HelpSearch_TextChanged(object sender, TextChangedEventArgs e) => FillHelpList();

    private void HelpClear_Click(object sender, RoutedEventArgs e)
    {
        HelpSearch.Text = "";
        HelpSearch.Focus();
    }

    /// <summary>Up and Down walk through the topics without leaving the search box.</summary>
    private void HelpSearch_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && HelpSearch.Text.Length > 0) { HelpSearch.Text = ""; e.Handled = true; return; }
        int step = e.Key switch { Key.Down => 1, Key.Up => -1, _ => 0 };
        if (step == 0) return;
        e.Handled = true;
        for (int i = HelpList.SelectedIndex + step; i >= 0 && i < HelpList.Items.Count; i += step)
            if (HelpList.Items[i] is ListBoxItem { Tag: HelpTopic } item)
            {
                HelpList.SelectedItem = item;
                HelpList.ScrollIntoView(item);
                return;
            }
    }

    private void HelpList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_helpFilling && (HelpList.SelectedItem as ListBoxItem)?.Tag is HelpTopic t) ShowArticle(t);
    }

    // ---- article ----

    private void ShowArticle(HelpTopic t)
    {
        HelpTitle.Inlines.Clear();
        AddText(HelpTitle.Inlines, t.Title, null);
        HelpBody.Children.Clear();
        foreach (var raw in FillHotkeys(t.Body).Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            bool item = line.StartsWith("- ", StringComparison.Ordinal);
            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, LineHeight = 22, FontSize = 15, Foreground = Muted,
                Margin = new Thickness(0, 0, 0, item ? 6 : 10),
            };
            string[] parts = (item ? line[2..] : line).Split('`');
            for (int i = 0; i < parts.Length; i++)
                AddText(text.Inlines, parts[i], i % 2 == 1 ? Accent : null);
            if (!item) { HelpBody.Children.Add(text); continue; }

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 5, Height = 5, Fill = Accent, Margin = new Thickness(2, 9, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            HelpBody.Children.Add(row);
        }

        HelpGoTo.Visibility = t.Page is null ? Visibility.Collapsed : Visibility.Visible;
        if (t.Page != null)
        {
            HelpGoTo.Content = $"Відкрити сторінку \"{_navByName[t.Page].Content}\"";
            HelpGoTo.Tag = t.Page;
        }
        HelpScroll.ScrollToTop();
    }

    private void HelpGoTo_Click(object sender, RoutedEventArgs e)
    {
        if (HelpGoTo.Tag is string page) _navByName[page].IsChecked = true;
    }

    /// <summary>Adds the text with the words of the query highlighted.</summary>
    private void AddText(System.Windows.Documents.InlineCollection to, string s, Brush? color)
    {
        var asked = HelpContent.Words(_helpQuery).Where(q => q.Length > 1).ToList();
        int i = 0, plain = 0;
        void Add(int from, int end, bool hit)
        {
            if (end <= from) return;
            var run = new System.Windows.Documents.Run(s[from..end]);
            if (color != null) { run.Foreground = color; run.FontWeight = FontWeights.SemiBold; }
            if (hit) run.Background = HelpHit;
            to.Add(run);
        }
        while (asked.Count > 0 && i < s.Length)
        {
            if (!char.IsLetterOrDigit(s[i])) { i++; continue; }
            int b = i;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '\'')) i++;
            string word = WordDecider.Normalize(s[b..i]);
            if (!asked.Any(q => HelpContent.Match(word, q) > 0)) continue;
            Add(plain, b, false);
            Add(b, i, true);
            plain = i;
        }
        Add(plain, s.Length, false);
    }

    private static readonly SolidColorBrush HelpHit = new(Color.FromArgb(0x50, 0xFF, 0xAB, 0x45));
}
