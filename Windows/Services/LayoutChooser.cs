namespace Kright.Services;

/// <summary>One way to read the same keystrokes.</summary>
public readonly record struct Reading(string Lang, string Text, FixDecision Decision = default);

/// <summary>
/// Picks between layouts once Russian is switched on and the same keys can mean
/// two Cyrillic words. Pure logic, unit-tested.
///
/// Most keys give the same letter in both, so many words are spelled alike and
/// only frequency and context can tell them apart. The context is the Cyrillic
/// language last typed: it wins unless the other reading is clearly more common.
/// Ukrainian ↔ Russian is never fixed automatically: "авторі", "зимі" turn into
/// Russian words by swapping і/ы, so that is left to the hotkey.
/// </summary>
public static class LayoutChooser
{
    /// <summary>How many times more common the other language's word must be to beat
    /// the context. Measured on the bundled lists: 1 mixes up 7–15% of typed words
    /// between the languages, 3 mixes up 0.6–1.8%, and higher values make it slow
    /// to notice that the user has switched languages.</summary>
    private const double ContextAdvantage = 3;

    /// <summary>Index of the reading auto-fix should apply, or -1 for none.</summary>
    public static int PickFix(IReadOnlyList<Reading> readings, string contextLang, IWordRanks ranks)
    {
        int best = -1, bestTier = 0;
        double bestScore = 0;
        for (int i = 0; i < readings.Count; i++)
        {
            var r = readings[i];
            if (!r.Decision.Convert) continue;
            int tier = r.Decision.Reason == "always-list" ? 3
                     : r.Decision.Reason.StartsWith("dict", StringComparison.Ordinal) ? 2 : 1;
            double score = tier == 2 ? Frequency(r, contextLang, ranks)
                                     : r.Decision.Confidence + (r.Lang == contextLang ? 0.1 : 0);
            if (tier > bestTier || (tier == bestTier && score > bestScore))
                (best, bestTier, bestScore) = (i, tier, score);
        }
        return best;
    }

    /// <summary>Index of the reading the manual hotkey should show next: a known word
    /// if there is one, otherwise the first in the list.</summary>
    public static int PickManual(IReadOnlyList<Reading> readings, string contextLang, IWordRanks ranks)
    {
        int best = 0;
        double bestScore = 0;
        for (int i = 0; i < readings.Count; i++)
        {
            double score = Frequency(readings[i], contextLang, ranks);
            if (score > bestScore) (best, bestScore) = (i, score);
        }
        return best;
    }

    /// <summary>1/rank, 0 for an unknown word.</summary>
    private static double Frequency(Reading r, string contextLang, IWordRanks ranks)
    {
        string t = r.Text;
        int end = t.Length;
        while (end > 0 && !char.IsLetter(t[end - 1])) end--;
        int rank = ranks.Rank(r.Lang, WordDecider.Normalize(t[..end]));
        if (rank == 0) return 0;
        return (r.Lang == contextLang ? ContextAdvantage : 1) / rank;
    }
}
