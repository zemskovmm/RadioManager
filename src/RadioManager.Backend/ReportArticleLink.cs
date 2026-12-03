using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal static partial class ReportArticleLink
{
    internal static string? Find(Topic topic)
    {
        var citations = Citations(topic.FinalContent).ToArray();
        if (citations.Length == 0)
        {
            // Without editorial corroboration the whole original must be a standalone article URL.
            // A URL embedded in a private message, caption, or callback note is not enough.
            var bare = topic.OriginalContent.Trim();
            return IsPublicArticleCandidate(bare) ? bare : null;
        }

        var submitted = WebSourceService.ExtractLinks(topic.OriginalContent);
        return citations.FirstOrDefault(citation => submitted.Contains(citation, StringComparer.Ordinal)) ?? citations[0];
    }

    private static IEnumerable<string> Citations(string markdown)
    {
        string? fence = null;
        var researchFooter = false;
        foreach (var raw in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (fence is not null)
            {
                if (line.StartsWith(fence, StringComparison.Ordinal) && line.All(c => c == fence[0])) fence = null;
                continue;
            }
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = line[..line.TakeWhile(c => c == line[0]).Count()];
                continue;
            }
            if (PresenterNotesHeading().IsMatch(line)) yield break;
            if (raw.StartsWith('\t') || raw.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('>')) continue;
            if (line == ResearchReferences.FooterHeading.Trim()) { researchFooter = true; continue; }
            if (researchFooter && line.Length != 0 && !line.StartsWith("- ", StringComparison.Ordinal)) yield break;
            if (IsPublicArticleCandidate(line)) yield return line;
            // The generated editorial body uses bare links or Markdown citations. The provider
            // footer also has inert originals: only read its clickable citation or legacy bare entry.
            if (researchFooter || !line.Contains('`'))
                foreach (Match match in Citation().Matches(line))
                    if (IsPublicArticleCandidate(match.Groups["url"].Value)) yield return match.Groups["url"].Value;
            if (researchFooter && line.StartsWith("- ", StringComparison.Ordinal) && line.LastIndexOf(" — ", StringComparison.Ordinal) is var separator && separator >= 0)
            {
                var url = line[(separator + 3)..];
                if (IsPublicArticleCandidate(url)) yield return url;
            }
        }
    }

    private static bool IsPublicArticleCandidate(string value)
    {
        // Offline vetting only: don't export opaque queries/fragments (which can carry private
        // access tokens), non-public destinations, protected app routes or direct media.
        if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '\\' or '`' or '"' or '?' or '#')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()) return false;

        try
        {
            if (!WebSourceService.SafeUri(uri) || NonArticleHost().IsMatch(uri.IdnHost.TrimEnd('.'))) return false;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            return path.Trim('/').Length > 0 && !path.Any(c => char.IsControl(c) || c is '%' or '\\' or '?' or '#')
                && !NonArticlePath().IsMatch(path);
        }
        catch (UriFormatException) { return false; }
    }

    // The notes label can stand alone or be a heading; Markdown emphasis doesn't make its links public.
    [GeneratedRegex(@"^[#*_`~\s]*presenter[*_`~]*\s+[*_`~]*notes[#*_`~:\s]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PresenterNotesHeading();

    [GeneratedRegex("""(?<![!\\])\[[^\[\]]+\]\((?:<(?<url>https?://[^\s<>]+)>|(?<url>https?://[^\s()<>]+))\)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Citation();

    [GeneratedRegex(@"(?:^|\.)(?:blob\.core\.windows\.net|dfs\.core\.windows\.net|file\.core\.windows\.net|drive\.google\.com|dropbox\.com|sharepoint\.com|t\.me|telegram\.me|youtu\.be|youtube\.com|vimeo\.com|soundcloud\.com)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonArticleHost();

    [GeneratedRegex(@"/(?:admin|api|attachments?|audio|auth|downloads?|embed|images|internal|login|media|private|settings|signin(?:-google)?|streams?|uploads?|videos?|watch)(?:/|$)|\.(?:aac|avif|flac|gif|heic|ico|jpe?g|m3u8?|m4[av]|mkv|mov|mp[34]|og[agv]|opus|png|svg|tiff?|wav|web[mp])/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonArticlePath();
}
