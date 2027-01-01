namespace Kright.Services;

/// <summary>A piece of text as the same keys give it in the other layout.</summary>
public readonly record struct Flipped(string Text, string FromLang, string ToLang, IntPtr ToHkl);

/// <summary>
/// Converts selected text. Pure logic, unit-tested.
///
/// A selection is often half right ("ghbdsn, надішли pdsn до обіду"), so if some words are
/// clearly in the wrong layout only those change, together with the short ones next to them.
/// If nothing looks wrong the user still asked, so the main script of the text is flipped.
/// </summary>
public static class SelectionConverter
{
    public const int MaxLength = 20_000;

    private readonly record struct Token(int Start, int Length, string Text, Flipped Alt, bool Wrong, string Reason);

    public static (string Text, IntPtr ToHkl)? Convert(string text, Func<string, Flipped?> flip,
                                                       AutoFixOptions options, IWordRanks ranks)
    {
        if (text.Length is 0 or > MaxLength) return null;
        var tokens = Split(text, flip, options, ranks);
        if (tokens.Count == 0) return null;

        var wrongFrom = tokens.Where(t => t.Wrong).Select(t => t.Alt.FromLang).ToHashSet();
        List<Token> change;
        if (wrongFrom.Count > 0)
            change = tokens.Where(t => t.Wrong || (wrongFrom.Contains(t.Alt.FromLang) && GoesAlong(t, options, ranks))).ToList();
        else
        {
            string main = tokens.GroupBy(t => t.Alt.FromLang).OrderByDescending(g => g.Sum(t => t.Length)).First().Key;
            change = tokens.Where(t => t.Alt.FromLang == main).ToList();
        }

        var sb = new System.Text.StringBuilder(text);
        foreach (var t in change) // same length, so positions stay valid
            for (int i = 0; i < t.Length; i++) sb[t.Start + i] = t.Alt.Text[i];
        string result = sb.ToString();
        return result == text ? null : (result, change[^1].Alt.ToHkl);
    }

    private static List<Token> Split(string text, Func<string, Flipped?> flip, AutoFixOptions options, IWordRanks ranks)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            string word = text[start..i];
            if (flip(word) is not { } alt || alt.Text.Length != word.Length) continue;

            // "(ghbdsn": marks that are the same in both layouts are not part of the word.
            int lead = 0;
            while (lead < word.Length - 1 && word[lead] == alt.Text[lead] && !char.IsLetter(word[lead])) lead++;
            word = word[lead..];
            alt = alt with { Text = alt.Text[lead..] };
            var d = WordDecider.Decide(word, alt.Text, alt.FromLang, alt.ToLang, options, ranks);
            tokens.Add(new Token(start + lead, word.Length, word, alt, d.Convert, d.Reason));
        }
        return tokens;
    }

    /// <summary>Not sure on its own ("z", "pf"), but its neighbours are in the wrong layout:
    /// take it if the other reading is a word and this one is not.</summary>
    private static bool GoesAlong(Token t, AutoFixOptions options, IWordRanks ranks)
    {
        // Not "unsure" but a clear no: SEO, iPhone, the user's own list, a rare real word.
        if (t.Reason is "abbreviation" or "mixed-case" or "never-list" or "typed-looks-native") return false;
        if (t.Length <= 3 && t.Alt.Text.All(char.IsLetter))
            return WordDecider.ShouldFixPrevious(t.Text, t.Alt.Text, t.Alt.FromLang, t.Alt.ToLang, options, ranks);
        int end = t.Length;
        while (end > 0 && !char.IsLetter(t.Alt.Text[end - 1])) end--;
        if (end < 2) return false;
        return ranks.Rank(t.Alt.ToLang, WordDecider.Normalize(t.Alt.Text[..end])) > 0
            && ranks.Rank(t.Alt.FromLang, WordDecider.Normalize(t.Text[..end])) == 0
            && !options.Never.Contains(WordDecider.Normalize(t.Text[..end]));
    }
}
