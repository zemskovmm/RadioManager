using System.Text.RegularExpressions;

namespace RadioManager.Backend;

internal static class PreparationHeadline
{
    private const int TitleLimit = 500;
    private const string Labels = @"^(?:unconfirmed(?: lead| submitted note| title| headline)?|headline|verification|final location|inbox|review|duplicates|parsing errors|raw input|(?:ai )?processing|attachment|attached file|original (?:image|voice))\s*(?:[:：]|[.!?]*$)";
    private const string Boilerplate = @"^(?:fyi|heads up|see (?:attached|link)|untitled|no title|image|photo|voice (?:message|note)|video|file)[:.!?]*$";
    // Only metadata after an already complete claim: retain e.g. “according to @reporter”.
    private const string TrailingMetadata = @"(?<=[.!?][""”’]?)(?: +(?:https?://\S+|@[A-Za-z0-9_]+))+$";
    // Recognize detachable background, not all possible qualifications. An unknown
    // continuation (e.g. “Weather permitting.”) stays with the claim, or we abstain.
    private const string Day = @"(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday|tomorrow)";
    private const string Schedule = @"(?:(?:\p{Lu}\p{L}+|The \p{L}+) (?:will meet|meets?)|(?:A further|Another|The next) (?:notice|update|bulletin) (?:is due|will follow)) (?:on )?" + Day;
    private const string Measure = @"(?:costs?|serves?|seats?|holds?|covers?)";
    private const string ReportedMeasure = @"(?:The )?\p{L}+(?: \p{L}+)? (?:said|says?|reported|reports?|estimated|estimates?) (?:that )?it (?:may |might |could |will )?" + Measure +
        @" \p{Sc}?\d[\d,]*(?:\.\d+)?(?: (?:thousand|million|billion))?(?: (?:dollars?|euros?|pounds?|residents?|people|visitors?|passengers?|seats?))?(?:, but (?:that|the) (?:estimate|figure) is (?:not confirmed|unconfirmed))?";
    private const string PlainOpening = @"\A(?:[\p{L}’'-]+ ){1,12}(?:opened|reopened|opens|reopens) (?:an?|the) [\p{L}’'-]+(?: (?:on )?" + Day + @")?\.\z";
    private const string OpeningQualifier = @"\b(?:no|not|never|free|complimentary|price|fees?|fares?|charges?|paid|zero|capacity|budget|estimate|may|might|could|if|unless|until|after|before|while|without|said|says?|reports?|reported|claims?|claimed|alleged|" + Measure + @")\b";
    private const string Abbreviation = @"\b(?:\p{L}|Mr|Mrs|Ms|Dr|Prof|St|Mt|Rep|Sen|Gov|Rev|vs|etc|No|Fig|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept?|Oct|Nov|Dec)\.$";
    private const string HeadingLine = @"^\p{Lu}[\p{L}\p{M}'’\-]*(?: \p{L}[\p{L}\p{M}'’\-]*){1,9}$";
    private const string DependentEnding = @"\b(?:and|or|but|to|of|from|if|unless|because|и|или|но|для|при|если|что|по словам)[.!?]?$";
    // A sentence identifying what “this” was can reframe the heading even without a negation.
    private const string DependentStart = @"(?:^|[.!?]\s+)(?:only if|if|unless|provided|subject to|depending on|weather permitting|but|however|although|not|according to|this depends|(?:this|that|it) (?:is|was)|(?:these|those|they) (?:are|were)|это (?:был[аои]?|будет)|только если|если|при условии|в зависимости от|но|однако|хотя|не|по словам)\b";
    private const string Correction = @"^(?:correction|retraction|опровержение|поправка|уточнение)\s*[:：—–]";
    private const string Retraction = @"\b(?:correction|retract\w*|false alarm|no longer|not|never|(?:is|was|were|won)['’]t|cancel\w*|remains? closed|опроверж\w*|поправка|ошибка|уточнение|отмен\w*|не (?:будет|состоится|откро[ею]т\w*|пройд[её]т|подтвердилось))\b";

    // A later reader question followed by an optional action is not a condition on the story itself.
    private const string ReaderAside = @"^(?:если у [^,.!?;]+\b(?:сомнен\w*|вопрос\w*)\b[^,.!?;]*,[^,.!?;]*\b(?:можно|может|могут|сможет|достаточно)\b|if (?:you|readers?) have (?:any )?(?:questions|doubts)\b[^,.!?;]*, (?:you|they) (?:can|may)\b)";
    private const string CompleteEnding = @"[.!?][""”’»]?$";
    private const RegexOptions CaseInsensitive = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string CoverItem = @"(?:article|story|piece|link)";
    private const string CoverLead = @"(?:please |(?:can|could|should|shall|would) (?:we|you) )?(?:cover|put|include|use|discuss|read|take a look at) " +
        @"(?:(?:this|that|it)(?: " + CoverItem + @")?|the linked " + CoverItem + @")\b";

    // Conservative offline distinction: an unambiguous instruction to the show is not a news claim.
    // Never discard an additional sentence, a qualification, or substantive prose as a sender request.
    internal static bool IsCoverRequest(string text)
    {
        const string slot = @"(?:in |on |for )?(?:the |our )?(?:next |upcoming |this )?(?:show|week|episode|edition)";
        return Regex.IsMatch(Regex.Replace(text.Trim(), @"\s+", " "),
            @"\A(?:fyi|for (?:the |our )?(?:next )?(?:show|episode)|" + CoverLead + @"(?: (?:" + slot + @"|(?:on |this |next )?" + Day + @"))?)[?!.]*\z",
            CaseInsensitive | RegexOptions.NonBacktracking);
    }

    internal static bool IsNewsTitle(string? value, IReadOnlyList<AttachmentInfo> attachments, bool rejectTrailingMetadata = true) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= TitleLimit && !Regex.IsMatch(value, @"[\p{Cc}\p{Zl}\p{Zp}]")
        && !IsMetadata(value.Trim(), attachments) && !ReportArticleLink.HasOffAirNote(value)
        // A qualified request is not permission to choose the page, nor is the request itself news.
        && !Regex.IsMatch(Regex.Replace(value.Trim(), @"\s+", " "), @"\A" + CoverLead, CaseInsensitive | RegexOptions.NonBacktracking)
        && (!rejectTrailingMetadata || !Regex.IsMatch(value.TrimEnd(), TrailingMetadata, CaseInsensitive))
        && WebSourceService.ExtractLinks(value).Count == 0;

    internal static (string? Title, PreparationDiagnosticCode Code) Fallback(Topic topic, IReadOnlyList<PreparationSource> sources, string submission)
    {
        // Telegram supplies the receiving bot's validated spans. A different trailing
        // handle can be an actual identity after an abbreviation, not a routing tag.
        var telegram = topic.SourceUniqueId?.StartsWith("telegram:", StringComparison.Ordinal) == true;
        var inputs = new[] { submission }.Concat(sources
            .Where(s => s.SourceId.StartsWith("voice:", StringComparison.Ordinal))
            .Select(s => s.Text));
        var anyProse = false;
        foreach (var input in inputs)
        {
            var text = Regex.Replace(input, @"^\s*/add_news(?:@[A-Za-z0-9_]+)?(?=\s|$)", "", CaseInsensitive);
            // Keep the paragraph boundaries until we've checked for a standalone heading.
            var lines = Regex.Split(text, @"\r\n?|[\n\u2028\u2029]").Select(l => Regex.Replace(l, @"\s+", " ").Trim()).ToArray();
            var first = Array.FindIndex(lines, l => !IsMetadata(l, topic.Attachments));
            if (first < 0) continue;
            anyProse = true;
            if (lines.Any(l => MayHideContext(l) || Regex.IsMatch(l, Correction, CaseInsensitive))) continue;

            var last = Array.FindLastIndex(lines, l => l.Length > 0);
            var separateParagraph = last > first && Array.IndexOf(lines, "", first + 1, last - first - 1) >= 0;
            // Prefer a distinct subject heading even if the whole note would fit. A short
            // first line alone is not proof: e.g. an event claim can be qualified below.
            var label = lines[first];
            if (separateParagraph && label.Length <= 80 && Regex.IsMatch(label, HeadingLine) && IsNeutralTopicHeading(label)
                && !Regex.IsMatch(label, DependentEnding, CaseInsensitive) && !Regex.IsMatch(label, Retraction, CaseInsensitive))
            {
                var body = lines.Skip(first + 1).Where(l => !IsMetadata(l, topic.Attachments)).ToArray();
                if (body.Length > 0 && Regex.IsMatch(body[0], @"^[«“""]?\p{Lu}.*" + CompleteEnding) && SourceFidelity.Tokens(body[0]).Length >= 4
                    && !body.Where((line, i) => HasDependentText(line, allowReaderAside: i > 0) || Regex.IsMatch(line, Retraction, CaseInsensitive)
                        || Regex.IsMatch(line, @"^(?:[,:;\-—–]|\p{Ll})")).Any())
                    return (label, PreparationDiagnosticCode.RecoveredSourceHeading);
            }
            text = string.Join(' ', lines.Skip(first).Where(l => !IsMetadata(l, topic.Attachments)));
            text = Regex.Replace(text, telegram ? @"(?<=[.!?][""”’]?)(?: +https?://\S+)+$" : TrailingMetadata, "", CaseInsensitive);
            // Without a heading or independent review, don't discard source prose to fit.
            // Even a paragraph marked “For context” can qualify or contradict the first.
            if (text.Length > TitleLimit) continue;
            if (!separateParagraph)
            {
                var schedule = Regex.Match(text, @"(?<=[.!?])(?: +" + Schedule + @"\.)+\z", RegexOptions.CultureInvariant);
                if (schedule.Success && !Regex.IsMatch(text.AsSpan(0, schedule.Index), Abbreviation, CaseInsensitive)) text = text[..schedule.Index];
                // Figures can contradict a claim without digits (e.g. “entry is complimentary”).
                // Detach them only from an independent opening event, never from an unknown claim.
                var figures = Regex.Match(text, @"(?<=[.!?])(?: +" + ReportedMeasure + @"\.)+\z", RegexOptions.CultureInvariant);
                if (figures.Success && Regex.IsMatch(text.AsSpan(0, figures.Index), PlainOpening, CaseInsensitive)
                    && !Regex.IsMatch(text.AsSpan(0, figures.Index), OpeningQualifier, CaseInsensitive)) text = text[..figures.Index];
            }
            // A period inside a question (Dr. Chen, 2.5) is not an answer. Check
            // the actual candidate, not any scheduling detail removed above.
            if (Regex.IsMatch(text, @"[?？؟][?!！？؟]*[\p{Pf}\p{Pe}""']*\z", RegexOptions.NonBacktracking)) continue;
            if (IsNewsTitle(text, topic.Attachments, rejectTrailingMetadata: !telegram) && text[^1] is not (',' or ':' or ';' or '…')
                && !text.EndsWith("...", StringComparison.Ordinal) && !Regex.IsMatch(text, DependentEnding, CaseInsensitive)
                && text.Count(c => c is '"' or '“' or '”' or '«' or '»') % 2 == 0)
                return (text, PreparationDiagnosticCode.RecoveredSourceClaim);
        }
        return (null, anyProse ? PreparationDiagnosticCode.NoSafeTitle : PreparationDiagnosticCode.NoTitleEvidence);
    }

    private static bool IsNeutralTopicHeading(string label)
    {
        // Positive noun-phrase forms, not a list of news subjects. Don't assume every
        // short unpunctuated line is a subject: retain the full claim or abstain.
        // A preposition does not make an arbitrary noun a topic: an order to act
        // or an announcement of an event can imply the event is real. Only detach
        // familiar subject introductions; keep unfamiliar forms with their context.
        if (Regex.IsMatch(label, @"^(?:A|An|The) (?:(?:guide|introduction) to|(?:history|overview|survey|map|profile) of) [a-z]+(?: [a-z]+){0,4}$")) return true;
        var nominal = Regex.Match(label, @"^(?<adjective>[А-ЯЁ][а-яё]+(?:ый|ий|ой|ая|яя|ое|ее|ые|ие)) (?<noun>[а-яё]+) для [а-яё]+(?: [а-яё]+){0,2}$", RegexOptions.CultureInvariant);
        return nominal.Success && !Regex.IsMatch(nominal.Groups["adjective"].Value, @"^(?:нов|перв|готов|подтвержд|гарантир)", CaseInsensitive)
            && !Regex.IsMatch(nominal.Groups["noun"].Value, @"(?:ется|ится|ются|ятся|ет|ёт|ит|ут|ют|ать|ять|ить|лся|лась|лось|лись)$");
    }

    private static bool HasDependentText(string line, bool allowReaderAside) =>
        Regex.Matches(line, DependentStart, CaseInsensitive).Any(match => match.Index != 0 || !allowReaderAside
            || !Regex.IsMatch(line, ReaderAside, CaseInsensitive) || Regex.IsMatch(line, @"[,;]\s*(?:но|однако|если|только|but|however|if|only)\b", CaseInsensitive));

    // A label or unknown command is not itself a title, but its value can qualify the news.
    private static bool MayHideContext(string line)
    {
        if (line.StartsWith('/')) return true;
        var label = Regex.Match(line, Labels, CaseInsensitive);
        return label.Success && (label.Length < line.Length || line.StartsWith("unconfirmed", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMetadata(string text, IReadOnlyList<AttachmentInfo> attachments) =>
        !Regex.IsMatch(text, @"[\p{L}\p{N}]") || text.StartsWith('/') || Guid.TryParse(text, out _)
        || Regex.IsMatch(text, Labels, CaseInsensitive) || Regex.IsMatch(text, Boilerplate, CaseInsensitive)
        || Regex.IsMatch(text, @"^(?:[@#][\p{L}\p{M}\p{N}_-]+[\s,;.!?]*)+$")
        || Regex.IsMatch(text, @"^(?:[\w+.-]+://\S+|[^\s]+\.[\p{L}][\p{L}\p{N}]{1,15}(?:[/?#]\S*)?)[.!?]*$")
        || attachments.Any(a => text.Equals(a.FileName, StringComparison.OrdinalIgnoreCase));
}
