using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace RadioManager.Web;

// A deliberately small Markdown subset: encode every source character before adding our own markup.
// Raw HTML and remote images never become active content. Only absolute HTTP(S) links are clickable.
public static partial class SafeMarkdown
{
    public static bool IsExternal(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) && !value.Any(char.IsControl);
    public static string Render(string value)
    {
        var output = new StringBuilder();
        foreach (var line in value.Replace("\r", "").Split('\n'))
        {
            var text = line; var tag = "p";
            if (text.StartsWith("### ")) { tag = "h3"; text = text[4..]; }
            else if (text.StartsWith("## ")) { tag = "h2"; text = text[3..]; }
            else if (text.StartsWith("# ")) { tag = "h1"; text = text[2..]; }
            else if (text.StartsWith("> ")) { tag = "blockquote"; text = text[2..]; }
            else if (text.StartsWith("- ") || text.StartsWith("* ")) { tag = "ul"; text = text[2..]; }
            else if (Regex.IsMatch(text, @"^\d+\. ")) { tag = "ol"; text = Regex.Replace(text, @"^\d+\. ", ""); }
            var encoded = WebUtility.HtmlEncode(text);
            encoded = Links().Replace(encoded, m => IsExternal(WebUtility.HtmlDecode(m.Groups[2].Value))
                ? $"<a href=\"{m.Groups[2].Value}\" target=\"_blank\" rel=\"noopener noreferrer\">{m.Groups[1].Value}</a>" : m.Value);
            encoded = Bold().Replace(encoded, "<strong>$1</strong>");
            encoded = Italic().Replace(encoded, "<em>$1</em>");
            output.Append('<').Append(tag).Append('>');
            if (tag is "ul" or "ol") output.Append("<li>");
            output.Append(encoded);
            if (tag is "ul" or "ol") output.Append("</li>");
            output.Append("</").Append(tag).Append('>');
        }
        return output.ToString();
    }
    [GeneratedRegex(@"(?<!!)\[([^\[\]<>]+)\]\(([^\s()<>]+)\)")]
    private static partial Regex Links();
    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex Bold();
    [GeneratedRegex(@"(?<!\*)\*([^*]+)\*(?!\*)")]
    private static partial Regex Italic();
}
