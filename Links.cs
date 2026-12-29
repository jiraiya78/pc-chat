using System.Text.RegularExpressions;

namespace PCChat;

/// <summary>Finds web addresses in a message. Only http and https: nothing from the other device may start a program.</summary>
public static class Links
{
    static readonly Regex Web = new(@"\b(?:https?://|www\.)[^\s<>""]+", RegexOptions.IgnoreCase);

    public static IEnumerable<(int Start, int Length, string Url)> Find(string text)
    {
        foreach (Match m in Web.Matches(text))
        {
            var found = m.Value;
            // Punctuation after an address belongs to the sentence; a ")" only if the address opened it.
            while (found.Length > 0 && (".,;:!?'}]".Contains(found[^1]) || (found[^1] == ')' && found.Count(c => c == ')') > found.Count(c => c == '('))))
                found = found[..^1];
            var url = found.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + found : found;
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0)
                yield return (m.Index, found.Length, url);
        }
    }
}
