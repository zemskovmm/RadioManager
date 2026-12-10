using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal static partial class ReportArticleLink
{
    internal static IEnumerable<string> FindAll(Topic topic)
    {
        // Preparation can repeat a submitted URL. Read both fields' explicit restrictions before emitting either.
        var withheldOrEmitted = new HashSet<Uri>();
        var publicLinks = new List<Uri>();
        var rich = topic.RichSubmission;
        var submitted = rich?.Markup ?? topic.OriginalContent;
        var prepared = topic.FinalContent == topic.OriginalContent ? submitted : topic.FinalContent;
        foreach (var (literal, bare, restricted) in Citations(submitted, submitted: true).Concat(Citations(prepared)))
        {
            var intake = WebSourceService.TrimLinkPunctuation(literal);
            var prose = BareSpelling(literal, intake);
            if (restricted)
            {
                // Only a veto gets aliases. Preparation may append the intake spelling even for a Markdown destination.
                Withhold(literal);
                if (prose != literal) Withhold(prose);
                if (intake != prose) Withhold(intake);
            }
            else if (ArticleUri(bare ? prose : literal) is { } url) publicLinks.Add(url);
        }

        if (publicLinks.Count == 0) yield break;
        var unbound = rich is null ? UnboundTelegramTrailer() : rich.Withheld;
        foreach (var literal in MarkupVetoes(submitted).Concat(MarkupVetoes(prepared)).Concat(unbound))
        {
            var intake = WebSourceService.TrimLinkPunctuation(literal);
            Withhold(literal); Withhold(intake); Withhold(BareSpelling(literal, intake));
        }
        foreach (var url in publicLinks)
            if (!HasHiddenDestination(url) && withheldOrEmitted.Add(url)) yield return url.OriginalString;

        void Withhold(string spelling) { if (ArticleUri(spelling) is { } url) withheldOrEmitted.Add(url); }

        IEnumerable<string> UnboundTelegramTrailer()
        {
            if (topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) != true) yield break;
            // The predecessor appended every hidden destination after the submitted words.
            // Without its receipt, a lone URL following a private marker could be from that
            // trailer. A later line, even a malformed or non-HTTP target, cannot clear it.
            var afterMarker = false;
            foreach (var line in submitted.ReplaceLineEndings("\n").Split('\n'))
            {
                afterMarker = afterMarker || HasOffAirLine(line);
                var value = line.Trim();
                if (afterMarker && (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                    !value.Any(char.IsWhiteSpace)) yield return value;
            }
        }
    }

    private static string BareSpelling(string literal, string intake)
    {
        if (intake.Length == literal.Length) return literal;
        var end = intake.Length;
        if (literal.AsSpan(end).Contains(')'))
        {
            // In Ferry_(1970)). the first ')' belongs to the URL, even though intake stripped both.
            var depth = 0;
            for (var i = 0; i < literal.Length; i++)
                if (literal[i] == '(') depth++;
                else if (literal[i] == ')' && depth > 0) { depth--; if (i >= end) end = i + 1; }
        }
        // A final '?' can end a sentence. Never drop a nonempty query to manufacture a public path.
        var query = literal.IndexOf('?');
        if (query >= end && query < literal.Length - 1) return literal;
        return end == intake.Length ? intake : literal[..end];
    }

    private enum OffAir { None, Paragraph, Section, Remainder }
    private enum Footer { Body, Entries, Ended }

    private static IEnumerable<(string Literal, bool Bare, bool Restricted)> Citations(string markdown, bool submitted = false)
    {
        string? fence = null;
        var footer = Footer.Body;
        var offAir = OffAir.None;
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
            if (raw.StartsWith('\t') || raw.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('>')) continue;
            if (line.Length == 0) { if (offAir == OffAir.Paragraph) offAir = OffAir.None; continue; }
            if (line == ResearchReferences.FooterHeading.Trim())
            {
                if (offAir != OffAir.None) offAir = OffAir.Remainder;
                if (footer != Footer.Ended || offAir != OffAir.None) footer = Footer.Entries;
                continue;
            }
            if (footer == Footer.Entries)
            {
                if (line.StartsWith("- ", StringComparison.Ordinal))
                {
                    // A provider entry includes attribution; its title and inert original are not editorial labels.
                    if (line.Contains(" — ", StringComparison.Ordinal))
                    {
                        if (FooterLink(line) is { } citation) yield return (citation, false, offAir != OffAir.None);
                        continue;
                    }
                }
                else footer = Footer.Ended; // Later prose is not a citation, but can still explicitly restrict a URL.
            }
            var heading = OffAirNotesHeading().Match(NormalizeNoteMarkup(line));
            if (heading.Success)
            {
                if (offAir != OffAir.Remainder) offAir = heading.Groups["privateSection"].Success ? OffAir.Section : OffAir.Remainder;
                continue;
            }
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)) line = line[2..].TrimStart();
            if (line.Contains('`')) line = InlineCode().Replace(line, " ").Trim();
            var sourceLabel = SourceLabel().Match(line);
            if (sourceLabel.Success)
            {
                if (offAir != OffAir.Remainder) offAir = OffAir.None;
                line = line[sourceLabel.Length..];
            }
            var token = LinkToken().Match(line);
            if (offAir == OffAir.None && HasNotePrefix(line, token)) offAir = OffAir.Paragraph;
            while (token.Success)
            {
                if (token.Groups["directive"].Success)
                {
                    var start = token.Index + token.Length;
                    // A caption's text_link destinations may follow its label on separate lines.
                    if (offAir is OffAir.None or OffAir.Paragraph)
                        offAir = line.AsSpan(start).Trim(" \t*_~#").IsEmpty ? OffAir.Section : OffAir.Paragraph;
                    // Start a new token boundary even when the URL directly follows the colon.
                    token = LinkToken().Match(line, start, line.Length - start);
                    continue;
                }
                var next = token.NextMatch();
                var restricted = offAir != OffAir.None || IsOffAirCaption(token);
                if (restricted || footer == Footer.Body)
                {
                    // A standalone prepared URL is a citation, including before an inline private aside.
                    var standalone = token.Index == 0 && token.Groups["bare"].Success && (token.Length == line.Length ||
                        next.Groups["directive"].Success && line.AsSpan(token.Length, next.Index - token.Length).IsWhiteSpace());
                    if (TokenDestination(token, standalone || restricted || submitted || sourceLabel.Success) is { } url)
                        yield return (url, token.Groups["bare"].Success, restricted);
                }
                token = next;
            }
        }
    }

    private static string? TokenDestination(Match match, bool allowBare)
    {
        if (match.Groups["discard"].Success) return null; // An image or escaped Markdown link.
        if (match.Groups["url"] is { Success: true } url) return url.Value;
        if (!allowBare) return null;
        return match.Groups["wrapped"] is { Success: true } wrapped ? wrapped.Value : match.Groups["bare"].Value;
    }

    private static string? FooterLink(string line)
    {
        // Read a legacy bare entry or the primary clickable citation, never the inert original or attribution.
        var separator = line.LastIndexOf(" — ", StringComparison.Ordinal);
        if (separator < 2) return null;
        var legacy = line[(separator + 3)..];
        if (ArticleUri(legacy) is not null) return legacy;
        var citation = line[2..separator];
        if (citation.StartsWith('['))
        {
            var match = LinkToken().Match(citation);
            if (match.Length == citation.Length) return TokenDestination(match, allowBare: false);
        }
        return legacy.StartsWith('`') ? null : legacy;
    }

    private static Uri? ArticleUri(string value)
    {
        // Offline vetting only: don't export opaque queries/fragments (which can carry private
        // access tokens), non-public destinations, protected app routes or direct media.
        if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '\\' or '`' or '"' or '#')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()) return null;

        try
        {
            var host = uri.IdnHost.TrimEnd('.');
            if (!WebSourceService.SafeUri(uri) || NonArticleHost().IsMatch(host)) return null;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (SocialHost().IsMatch(host) && path.Trim('/').Split('/') is [_] or ["in" or "company" or "people", _]) return null;
            var query = value.IndexOf('?');
            if (query >= 0)
            {
                // Reject the whole URL rather than constructing a different link by deleting parameters.
                var articleEndpoint = ArticleEndpoint().IsMatch(path) || host.Equals("news.ycombinator.com", StringComparison.OrdinalIgnoreCase) && path == "/item";
                // On an exact repository URL, utm_source is attribution, not routing or access.
                // Share the destination without the tracking value. Never salvage unknown/mixed queries.
                if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort &&
                    GitHubRepositoryPath().IsMatch(uri.AbsolutePath) && OnlyCampaignSource().IsMatch(value.AsSpan(query)))
                    uri = new Uri(value[..query]);
                else if (!articleEndpoint || !NumericArticleId().IsMatch(value.AsSpan(query))) return null;
            }
            return path.Trim('/').Length > 0 && !path.Any(c => char.IsControl(c) || c is '%' or '\\' or '?' or '#')
                && !NonArticlePath().IsMatch(path) ? uri : null;
        }
        catch (UriFormatException) { return null; }
    }

    [GeneratedRegex(@"\A\?id=[0-9]{1,19}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumericArticleId();
    [GeneratedRegex(@"\A/[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}/?\z", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubRepositoryPath();
    [GeneratedRegex(@"\A\?utm_source=[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OnlyCampaignSource();

    [GeneratedRegex(@"/(?:article|story|news)(?:\.(?:php|aspx?))?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleEndpoint();

    // The notes label can stand alone or be a heading; Markdown emphasis doesn't make its links public.
    private const string PrivateSection = @"private(?: callback| notes?| links?)?";
    private const string StaffNote = @"(?:producer|presenter) notes?|(?:off[ -]air|(?:producer|presenter)[ -]only)(?: notes?)?";
    [GeneratedRegex(@"^[#\s]*(?:(?<privateSection>" + PrivateSection + @")|" + StaffNote + @")[#:：\s]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OffAirNotesHeading();

    [GeneratedRegex(@"(?<!\\)(?<ticks>`+).*?(?:\k<ticks>(?!`)|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"^(?:sources?|articles?)\s*[:：]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceLabel();

    private const string NoteLabel = @"(?:" + StaffNote + "|" + PrivateSection + @"|call[ -]?back|call[ -]sheet|attachments?)";
    private const string Directive = @"(?<directive>(?<!\S)[#*_~]*" + NoteLabel + @"[*_~]*\s*[:：])";
    private const string Caption = @"\[(?<caption>(?:\\.|[^\[\]\\])*)\]";
    private static bool IsOffAirCaption(Match token) => token.Groups["caption"] is { Success: true } caption && HasNoteMarker(caption.Value);

    // A closing parenthesis in a destination belongs to the URL only if it closes one of its own.
    private const string BalancedUrl = """https?://(?>[^\s()<>`"\\]+|(?<depth>\()|(?<-depth>\)))+(?(depth)(?!))""";
    [GeneratedRegex("""(?<discard>[!\\])?""" + Caption + """\((?:<(?<url>https?://[^\s<>]+)>|(?<url>""" + BalancedUrl + """))\)""" +
        """|(?<!\S)(?:<(?<url>https?://[^\s<>]+)>|\((?<wrapped>""" + BalancedUrl + """)\)|(?<quote>['"])(?<wrapped>https?://[^\s<>]+?)\k<quote>|(?<bare>https?://[^\s<>"`]+))|""" + Directive, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkToken();

    [GeneratedRegex(@"(?:^|\.)(?:blob\.core\.windows\.net|dfs\.core\.windows\.net|file\.core\.windows\.net|docs\.google\.com|drive\.google\.com|meet\.google\.com|dropbox\.com|sharepoint\.com|api\.telegram\.org|t\.me|telegram\.me|instagram\.com|tiktok\.com|youtu\.be|youtube\.com|vimeo\.com|soundcloud\.com)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonArticleHost();

    [GeneratedRegex(@"(?:^|\.)(?:facebook|linkedin|twitter|x)\.com$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SocialHost();

    [GeneratedRegex(@"/(?:admin|api|attachments?|audio|auth|callback|call[-_]?sheets?|contacts?|downloads?|embed|images|internal|login|media|off-air|private|profiles?|settings|signin(?:-google)?|streams?|uploads?|users?|videos?|watch)(?:/|$)|^/@[^/]+/?$|\.(?:aac|avif|docx?|flac|gif|heic|ico|jpe?g|m3u8?|m4[av]|mkv|mov|mp[34]|og[agv]|opus|pdf|png|svg|tiff?|wav|web[mp]|zip)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonArticlePath();
}
