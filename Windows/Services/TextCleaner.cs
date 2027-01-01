using System.Text;
using System.Text.RegularExpressions;

namespace Kright.Services;

/// <summary>What "clean paste" does to the text, besides dropping the formatting.</summary>
public static partial class TextCleaner
{
    public static string Clean(string text, bool typography, bool trackers)
    {
        if (trackers) text = Url().Replace(text, m => WithoutTrackers(m.Value));

        // In JSON and HTML a straight quote is syntax: «Київ» inside a string or an attribute
        // must stay as it is.
        bool code = LooksLikeCode(text);
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            switch (c)
            {
                case '\u00A0' or '\u2007' or '\u202F' or '\u2009' or '\u200A' or '\u2002' or '\u2003':
                    sb.Append(' '); break;
                case '\u200B' or '\u2060' or '\uFEFF' or '\u00AD': // zero width and soft hyphen
                    break;
                case '«' or '»' or '\u201C' or '\u201D' or '\u201E' or '\u201F' when typography && !code:
                    sb.Append('"'); break;
                case '\u2018' or '\u2019' or '\u201A' or '\u201B' or '\u02BC' when typography:
                    sb.Append('\''); break;
                case '\u2014' or '\u2015' when typography:
                    sb.Append('–'); break;
                default: sb.Append(c); break;
            }
        // Spaces at the line start are indentation and stay.
        return TrailingSpaces().Replace(DoubleSpaces().Replace(sb.ToString(), " "), "");
    }

    private static bool LooksLikeCode(string t) =>
        t.Contains("application/ld+json", StringComparison.OrdinalIgnoreCase) || JsonKey().IsMatch(t) || HtmlAttribute().IsMatch(t);

    private static string WithoutTrackers(string url)
    {
        int q = url.IndexOf('?');
        if (q < 0) return url;
        int hash = url.IndexOf('#', q);
        string tail = hash < 0 ? "" : url[hash..];
        string query = hash < 0 ? url[(q + 1)..] : url[(q + 1)..hash];
        // A full stop or comma after the link belongs to the sentence.
        string end = "";
        if (tail.Length == 0)
        {
            int n = query.Length;
            while (n > 0 && query[n - 1] is '.' or ',' or ';' or ':' or '!' or '?') n--;
            (query, end) = (query[..n], query[n..]);
        }
        var parts = query.Split('&');
        var keep = parts.Where(p => !IsTracker(p.StartsWith("amp;", StringComparison.Ordinal) ? p[4..] : p)).ToList();
        if (keep.Count == parts.Length) return url;
        string rest = string.Join("&", keep);
        if (rest.StartsWith("amp;", StringComparison.Ordinal)) rest = rest[4..];
        return url[..q] + (rest.Length > 0 ? "?" + rest : "") + end + tail;
    }

    private static readonly HashSet<string> Trackers = new(StringComparer.OrdinalIgnoreCase)
    {
        "gclid", "gbraid", "wbraid", "gclsrc", "gad_source", "gad_campaignid", "dclid", "srsltid", "fbclid", "msclkid",
        "ttclid", "twclid", "igshid", "igsh", "mc_cid", "mc_eid", "_ga", "_gl",
    };

    private static bool IsTracker(string part)
    {
        string name = part.Split('=')[0];
        return name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || Trackers.Contains(name);
    }

    [GeneratedRegex(@"https?://[^\s<>""'«»\u201C\u201D)\]]+", RegexOptions.IgnoreCase)] private static partial Regex Url();
    [GeneratedRegex(@"(?<=[^\s]) {2,}(?=[^\s])")] private static partial Regex DoubleSpaces();
    [GeneratedRegex(@"(?<=\S)[ \t]+(?=\r?\n)")] private static partial Regex TrailingSpaces();
    [GeneratedRegex(@"[{,]\s*""[^""\n]+""\s*:")] private static partial Regex JsonKey();
    [GeneratedRegex(@"<[a-zA-Z][^<>]*\s[\w:-]+\s*=\s*""")] private static partial Regex HtmlAttribute();
}

/// <summary>Letter case of selected text: Sentence → lower → UPPER, round and round.</summary>
public static class CaseCycle
{
    /// <summary>The forms in the order the hotkey shows them, all made from the original, so
    /// that UPPER doesn't destroy "iPhone". The original itself is left out.</summary>
    public static IReadOnlyList<string> Forms(string original)
    {
        string sentence = Sentence(original), lower = original.ToLowerInvariant(), upper = original.ToUpperInvariant();
        var all = new[] { sentence, lower, upper }.Distinct().ToList();
        // Already one of the forms: it would change nothing now, so it comes last.
        if (all.Remove(original)) all.Add(original);
        return all;
    }

    private static string Sentence(string s)
    {
        // Text in capitals says nothing about which words are names or abbreviations.
        bool shouting = s.Count(char.IsUpper) > s.Count(char.IsLower);
        var sb = new StringBuilder(s.Length);
        bool start = true;
        int i = 0;
        while (i < s.Length)
        {
            if (!char.IsLetter(s[i]))
            {
                if (s[i] == '\n' || (s[i] is '.' or '!' or '?' && i + 1 < s.Length && char.IsWhiteSpace(s[i + 1]))) start = true;
                else if (char.IsDigit(s[i])) start = false;
                sb.Append(s[i++]);
                continue;
            }
            int b = i;
            while (i < s.Length && (char.IsLetter(s[i]) || WordDecider.IsInnerMark(s[i]))) i++;
            string w = s[b..i];
            // SEO, iPhone, YouTube keep their capitals.
            bool keep = !shouting && w.Skip(1).Any(char.IsUpper);
            if (!keep) w = w.ToLowerInvariant();
            if (start && !keep) w = char.ToUpperInvariant(w[0]) + w[1..];
            sb.Append(w);
            start = false;
        }
        return sb.ToString();
    }
}
