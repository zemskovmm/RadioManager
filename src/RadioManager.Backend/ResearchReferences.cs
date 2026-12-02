using System.Net;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

// Provider-required search citations are attribution, never source evidence or extra fetch targets.
internal static class ResearchReferences
{
    internal const string FooterHeading = "\n\n**Web research references**\n\n";
    internal const string SummaryHeading = "**Web research — unconfirmed lead; not independently verified**\n\n";

    internal static string Footer(IReadOnlyList<NewsResearchReference> references)
    {
        if (references.Count == 0) return "";
        return FooterHeading + string.Join("\n", references.Select(reference =>
        {
            var title = WebUtility.HtmlEncode(Regex.Replace(reference.Title.ReplaceLineEndings(" "), @"[\\`*_{}\[\]()#+.!|~\-]", @"\$0"));
            var url = reference.Url.OriginalString;
            // Display the exact OriginalString in an inert code span, even if a provider supplied
            // an unsafe scheme. Only HTTP(S) URLs without credentials get a clickable link.
            var delimiter = new string('`', Math.Max(1, Regex.Matches(url, "`+").Select(m => m.Length + 1).DefaultIfEmpty(1).Max()));
            var literal = delimiter + " " + url.ReplaceLineEndings(" ") + " " + delimiter;
            if (!reference.Url.IsAbsoluteUri || reference.Url.Scheme is not ("http" or "https") || reference.Url.UserInfo.Length != 0)
                return "- " + title + " — " + literal;
            var destination = url.Replace("\\", "%5C", StringComparison.Ordinal).Replace("<", "%3C", StringComparison.Ordinal)
                .Replace(">", "%3E", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);
            return "- [" + title + "](<" + destination + ">) — " + literal;
        }));
    }
}