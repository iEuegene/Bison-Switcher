using System.Text;
using System.Text.RegularExpressions;

namespace Kright.Services;

/// <summary>
/// Puts paragraphs copied from a PDF back together: there every printed line ends with a line
/// break. Pure logic, unit-tested. Kept apart: blank lines, list items, table rows, and lines
/// that stop well short of the right edge, which is how a paragraph or a heading ends.
/// </summary>
public static partial class LineJoiner
{
    /// <param name="rank">Frequency rank of a lower-case word, 0 = unknown: tells a word cut by
    /// a hyphen ("пере-вірка") from one that has a hyphen of its own ("будь-який").</param>
    public static string Join(string text, Func<string, int> rank)
    {
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length < 2) return text;

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < lines.Length)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                // Several blank lines in a row become one.
                if (sb.Length > 0 && i + 1 < lines.Length && !string.IsNullOrWhiteSpace(lines[i + 1])) sb.Append(nl);
                i++;
                continue;
            }
            int end = i;
            while (end < lines.Length && !string.IsNullOrWhiteSpace(lines[end])) end++;
            int width = Width(lines, i, end);
            // One line that opens with a dash may be the middle of a sentence; two are a list.
            bool dashes = lines[i..end].Count(l => Dash().IsMatch(l.TrimStart())) >= 2;
            sb.Append(lines[i].TrimEnd());
            for (int n = i + 1; n < end; n++) Append(sb, lines[n - 1].TrimEnd(), lines[n].TrimEnd(), width, dashes, nl, rank);
            sb.Append(nl);
            i = end;
        }
        // The text ends the way it did before.
        string result = sb.ToString();
        return text.EndsWith('\n') ? result : result[..^nl.Length];
    }

    /// <summary>The usual length of a full line; one overlong line must not set it.</summary>
    private static int Width(string[] lines, int from, int to)
    {
        var lengths = lines[from..to].Select(l => l.Trim().Length).Order().ToList();
        return lengths[(int)((lengths.Count - 1) * 0.75 + 0.5)];
    }

    private static void Append(StringBuilder sb, string prev, string next, int width, bool dashes, string nl, Func<string, int> rank)
    {
        if (StartsNew(prev, next, width, dashes)) { sb.Append(nl).Append(next); return; }

        next = next.TrimStart();
        char last = prev[^1];
        // A long link is cut where it has a mark, and every mark belongs to it.
        if (UnfinishedUrl().IsMatch(prev)) { sb.Append(next); return; }
        if (last == '\u00AD') { sb.Length--; sb.Append(next); return; } // a soft hyphen is only ever a break
        if (last is '-' or '\u2010' && prev.Length > 1 && char.IsLetter(prev[^2]) && char.IsLower(next[0]))
        {
            string head = prev[..^1], tail = next;
            int a = head.Length, b = 0;
            while (a > 0 && (char.IsLetter(head[a - 1]) || WordDecider.IsInnerMark(head[a - 1]))) a--;
            while (b < tail.Length && (char.IsLetter(tail[b]) || WordDecider.IsInnerMark(tail[b]))) b++;
            sb.Length--;
            if (HasOwnHyphen(WordDecider.Normalize(head[a..]), WordDecider.Normalize(tail[..b]), rank)) sb.Append('-');
            sb.Append(next);
            return;
        }
        sb.Append(' ').Append(next);
    }

    /// <summary>The dictionaries have no hyphenated words, so: the fixed Ukrainian patterns,
    /// and otherwise two real words that don't make a third one ("бізнес-план").</summary>
    private static bool HasOwnHyphen(string head, string tail, Func<string, int> rank)
    {
        if (head is "будь" or "казна" or "хтозна" or "бозна" or "невідь") return true;
        if (tail is "небудь" or "таки" or "то") return true;
        if (head == "по" && (tail is "перше" or "друге" or "третє" or "четверте" or "п'яте"
                             || tail.EndsWith("ськи", StringComparison.Ordinal) || tail.EndsWith("цьки", StringComparison.Ordinal)))
            return true;
        return rank(head + tail) == 0 && head.Length >= 3 && tail.Length >= 3 && rank(head) > 0 && rank(tail) > 0;
    }

    private static bool StartsNew(string prev, string next, int width, bool dashes)
    {
        if (prev.Contains('\t') || next.Contains('\t')) return true; // table rows
        if (Columns().IsMatch(prev.Trim()) && Columns().IsMatch(next.Trim())) return true; // the same, made of spaces
        string p = prev.Trim(), n = next.TrimStart();
        if (Bullet().IsMatch(n)) return true;
        bool closed = p[^1] is '.' or '!' or '?' or ':' or ';' or '\u2026'
            || (p.Length > 1 && p[^1] is '"' or '\u00BB' or '\u201D' or ')' && p[^2] is '.' or '!' or '?');
        // A dash opens a list item or a line of dialogue, but in Ukrainian it is also common in
        // the middle of a sentence, and then the line before it is not finished.
        if (Dash().IsMatch(n)) return closed || dashes;
        if (char.IsLower(n[0])) return false;
        return p.Length < width * (closed ? 0.85 : 0.6);
    }

    [GeneratedRegex(@"^(?:[•▪◦‣●○■*·]\s*\S|\d{1,3}(?:\.\d{1,3})*[.)]\s+\S|\d{1,3}(?:\.\d{1,3})+\s+\p{Lu}|\p{L}\)\s+\S)")] private static partial Regex Bullet();
    [GeneratedRegex(@"(?:https?://|www\.)\S*[-/_=&?%.+~]$", RegexOptions.IgnoreCase)] private static partial Regex UnfinishedUrl();
    [GeneratedRegex(@"\S {3,}\S")] private static partial Regex Columns();
    [GeneratedRegex(@"^[-\u2013\u2014]\s+\S")] private static partial Regex Dash();
}
