using System.Net;
using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal static partial class ReportArticleLink
{
    internal static bool HasOffAirNote(string text) => text.ReplaceLineEndings("\n").Split('\n').Any(HasOffAirLine);

    internal static bool IsPublicTitle(Topic topic)
    {
        if (string.IsNullOrWhiteSpace(topic.Title) || HasOffAirNote(topic.Title)) return false;
        if (!PossibleJoinedHeading().IsMatch(NormalizeNoteMarkup(topic.Title))) return true;

        // The old fallback joined whole lines with one space. Match the retained heading AND its
        // following words, not the entire submission (a leading URL was omitted), nor a label alone.
        var title = " " + Spaces().Replace(topic.Title.Trim(), " ") + " ";
        return !CopiedNote(topic.OriginalContent) && (topic.FinalContent == topic.OriginalContent || !CopiedNote(topic.FinalContent));

        bool CopiedNote(string evidence)
        {
            string? heading = null;
            foreach (var raw in evidence.AsSpan().EnumerateLines())
            {
                var trimmed = raw.Trim();
                if (trimmed.IsEmpty) continue;
                var line = Spaces().Replace(trimmed.ToString(), " ");
                var wholeLine = $" {line} ";
                // An omitted metadata line is not the text copied after the heading. Compare only
                // whole retained lines present in this title, without carrying a note across sources.
                if (!title.Contains(wholeLine, StringComparison.Ordinal))
                {
                    if (SourceLabel().IsMatch(line)) heading = null;
                    continue;
                }
                if (heading is not null && title.Contains(" " + heading + wholeLine, StringComparison.Ordinal)) return true;
                heading = OffAirNotesHeading().IsMatch(NormalizeNoteMarkup(line)) ? line : null;
            }
            return false;
        }
    }

    private static string NormalizeNoteMarkup(string text) => Spaces().Replace(Emphasis().Replace(text, ""), " ");
    private static bool HasNoteMarker(string line) => PublicNoteLabel().IsMatch(NormalizeNoteMarkup(line));
    private static bool HasNotePrefix(string line, Match token) => token.Success && token.Index > 0 && HasNoteMarker(line[..token.Index]);
    private static bool HasOffAirLine(string line) => HasNoteMarker(line) || line.Contains("://", StringComparison.Ordinal) && HasNotePrefix(line, LinkToken().Match(line));

    internal static string? PublicBody(string body, IReadOnlyList<string> articleLinks)
    {
        if (string.IsNullOrWhiteSpace(body) || HasFlattenedNote(body)) return null;
        // The body is printed verbatim. Destination equivalence alone cannot authorize its spelling
        // (for example a report may remove campaign attribution when sharing a repository link).
        var eligible = articleLinks.ToHashSet(StringComparer.Ordinal);
        foreach (var line in body.ReplaceLineEndings("\n").Split('\n'))
        {
            if (HasOffAirLine(line)) return null;
            var text = LinkToken().Replace(line, InspectCitation);
            if (HasNoteMarker(text) || UnresolvedDestination().IsMatch(ProseNotation().Replace(text, " "))) return null;
        }
        return body;

        // Only remove complete, vetted citations from the inspection text. Keep visible captions
        // in scope; NUL marks a failed match and is never permitted by UnresolvedDestination.
        string InspectCitation(Match token)
        {
            if (token.Groups["directive"].Success || IsOffAirCaption(token) || TokenDestination(token, true) is not { } literal)
                return "\0";
            var url = token.Groups["bare"].Success ? BareSpelling(literal, WebSourceService.TrimLinkPunctuation(literal)) : literal;
            if (!eligible.Contains(url)) return "\0";
            return token.Groups["caption"] is { Success: true } caption ? caption.Value : " ";
        }
    }

    private static IEnumerable<string> MarkupVetoes(string markdown)
    {
        // This inspection copy can only veto; never emit a citation from it. Leave ordinary quoted
        // examples/code alone. Unwrap explicit private labels and HTML destinations so a copy from
        // one field cannot surface as a standalone public citation in the other.
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var scopes = new List<(int Start, int Count)>();
        string? fence = null;
        int fenceStart = 0;
        bool quotedNotes = false;
        bool changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();
            // A fence has its own note scope: neither inherit a private heading from outside
            // nor let one inside veto the public article after the fence.
            if (fence is null && (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)))
            {
                fence = trimmed[..trimmed.TakeWhile(c => c == trimmed[0]).Count()];
                fenceStart = i + 1;
                quotedNotes = false;
                continue;
            }
            if (fence is not null && trimmed.StartsWith(fence, StringComparison.Ordinal) && trimmed.All(c => c == fence[0]))
            {
                scopes.Add((fenceStart, i - fenceStart));
                fence = null;
                quotedNotes = false;
                continue;
            }
            if (fence is not null) raw = lines[i] = trimmed;
            var decoded = WebUtility.HtmlDecode(raw);
            var htmlDestination = HtmlDestinationAttribute().IsMatch(decoded);
            if (decoded.Contains('<'))
                decoded = HtmlTag().Replace(decoded, tag => " " + string.Join(' ', InspectionToken().Matches(tag.Value)
                    .Where(m => m.Groups["url"].Success).Select(m => m.Groups["url"].Value)) + " ");
            var quoted = decoded.TrimStart().StartsWith('>');
            // These spans are not citation sources, but an explicitly marked caption still vetoes
            // its own destination if another field repeats it. Ordinary quoted links are not vetoes.
            IEnumerable<string> inert = quoted || raw.StartsWith('\t') || raw.StartsWith("    ", StringComparison.Ordinal)
                ? [decoded] : InlineCode().Matches(decoded).Select(m => m.Value);
            foreach (var span in inert)
                foreach (Match token in LinkToken().Matches(span))
                    if (IsOffAirCaption(token) && token.Groups["url"] is { Success: true } url) yield return url.Value;
            // A complete Markdown citation already has caption-specific rules. Don't turn
            // its label into a directive affecting a separate link later on the same line.
            var labels = LinkToken().Replace(decoded, m => m.Value.StartsWith('[') && m.Groups["url"].Success ? " " : m.Value);
            var note = HasOffAirLine(labels);
            quotedNotes = quoted && (quotedNotes || note);
            if (!quotedNotes && !note && !htmlDestination) continue;
            var exposed = InspectionToken().Replace(decoded, m =>
            {
                if (m.Groups["url"] is not { Success: true } url) return "";
                return url.Value.StartsWith("//", StringComparison.Ordinal) ? " http:" + url.Value + " https:" + url.Value + " " : " " + url.Value + " ";
            });
            var line = Spaces().Replace(exposed, " ").Trim();
            lines[i] = OffAirNotesHeading().IsMatch(line) ? line : PublicNoteLabel().Replace(line, " Off-air: ").Trim();
            changed |= fence is null && lines[i] != raw;
        }
        if (fence is not null) scopes.Add((fenceStart, lines.Length - fenceStart));
        if (changed) scopes.Add((0, lines.Length));
        foreach (var (start, count) in scopes)
            foreach (var (literal, _, restricted) in Citations(string.Join('\n', lines, start, count), submitted: true))
                if (restricted) yield return literal;
    }

    private static bool HasHiddenDestination(Uri article)
    {
        var literal = article.OriginalString;
        var start = literal.IndexOf('/', literal.IndexOf(':') + 3);
        if (start < 0) return true;
        var query = literal.IndexOf('?', start);
        var path = Uri.UnescapeDataString(literal[start..(query < 0 ? literal.Length : query)]);
        return path.Contains("//", StringComparison.Ordinal) || path.Split('/').Any(part => part is "." or "..");
    }

    private static bool HasFlattenedNote(string body)
    {
        // Older unconfirmed excerpts removed colons and joined the source lines. Only in that
        // exact writer's envelope is a staff marker without its delimiter ambiguous.
        const string prefix = "Unconfirmed submitted note: “", suffix = "”. Supporting details could not be verified.";
        if (!body.StartsWith(prefix, StringComparison.Ordinal) || !body.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var excerpt = body.AsSpan(prefix.Length, body.Length - prefix.Length - suffix.Length);
        return excerpt.Length is > 0 and <= 241 && FlattenedNoteMarker().IsMatch(excerpt);
    }

    private const string ExcerptChar = @"[\p{L}\p{M}\p{N} ,'’\-]";
    [GeneratedRegex(@"\A" + ExcerptChar + @"*\b" + NoteLabel + @"\b" + ExcerptChar + @"*…?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FlattenedNoteMarker();

    [GeneratedRegex("""'(?<url>(?:https?:)?//[^\s<>"'`\\]+)'|(?<url>(?:https?:)?//[^\s<>"`\\]+)|[*_`~>]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex InspectionToken();
    [GeneratedRegex(@"\b(?:href|src|srcset|action|poster|cite)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HtmlDestinationAttribute();
    [GeneratedRegex(@"</?[a-z][a-z0-9-]*(?:\s+[^<>]*)?\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HtmlTag();

    // Unlike the report, the visitor would see captions, quotations and code as well as ordinary paragraphs.
    private const string OffAirCall = @"(?:^\W*|\[\s*|[.!?;]\s+)(?:(?:producer|presenter) notes? )?(?:please )?call the (?:producer|presenter) off[ -]air\b";
    [GeneratedRegex(@"\b" + NoteLabel + @"\s*[:：]|\[\s*" + NoteLabel + @"\s*\]|^\W*(?:\d+[.)]\s+)?" + NoteLabel + @"\W*$|" + OffAirCall, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PublicNoteLabel();

    [GeneratedRegex(@"\b" + NoteLabel + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PossibleJoinedHeading();

    [GeneratedRegex(@"[*_`~]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Spaces();

    // Standalone initialisms, figures and newsworthy @mentions aren't destinations. Never mask a prefix of a URL.
    // Match the same emphasis delimiter on both sides of a complete figure; don't strip markup from arbitrary text.
    [GeneratedRegex(@"(?<!\S)(?:(?:[A-Za-z]\.){2,}|\(?(?<style>\*{1,3}|_{1,3}|~~|)(?:\p{Sc}\d+\.\d+|\d+\.\d+%?|\d+/\d+)\k<style>\)?|@[A-Za-z][A-Za-z0-9_]{0,31})(?=[.,;!?]?(?:\s|$))", RegexOptions.CultureInvariant)]
    private static partial Regex ProseNotation();

    // Unsupported link syntax is ambiguous even inside a quotation, code span or HTML example.
    [GeneratedRegex("""
        [\x00/\\<\[\]@]                              # a path, HTML, unsupported Markdown or email
        | [?#][\w%~.-] | \burl\s*\( | \w\s*=         # relative query, fragment, CSS or an attribute value
        | :: | (?:\b[\da-f]{1,4}:){3} | \b(?:\d{3,}:\d+|\d+:\d{3,}) # numeric host/port or IPv6
        | %[\da-f]{2} | &(?:[a-z]+;|[#][x\da-f])    # encoded destination syntax
        | \b[a-z][a-z0-9+.\-]*:[*_~`]*[^\s*_~`]     # URI scheme, not an emphasized label before a space
        | [\p{L}\p{N}][.。．｡][\p{L}\p{N}]             # a bare hostname, including numeric hosts
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UnresolvedDestination();
}
