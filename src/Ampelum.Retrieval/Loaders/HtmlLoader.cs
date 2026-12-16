using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;

namespace SignalGrid.Ampelum.Retrieval.Loaders;

/// <summary>Loads HTML into one document with a line for each block element and heading metadata. Script, style, title, noscript and comments are dropped.</summary>
/// <remarks>The file is scanned once from left to right and no tree is built, so no input makes it slow or deep. Markup is read by its tags only: a <c>&gt;</c> inside an attribute value ends the tag early.</remarks>
[Experimental("AMPELUM_V09_PREVIEW")]
public sealed class HtmlLoader : IDocumentLoader
{
    private const string CommentStart = "<!--";
    private const string CommentEnd = "-->";
    private const string EndMark = "</";

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "br", "caption", "dd", "details", "dialog", "div", "dl", "dt",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "li",
        "main", "nav", "ol", "p", "pre", "section", "summary", "table", "tbody", "tfoot", "thead", "tr", "ul",
    };

    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "title",
    };

    private static readonly HashSet<string> Headings = new(StringComparer.OrdinalIgnoreCase)
    {
        "h1", "h2", "h3", "h4", "h5", "h6",
    };

    /// <inheritdoc />
    public async IAsyncEnumerable<Document> LoadAsync(
        Stream source,
        DocumentLoadContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var activity = Diagnostics.Source.StartActivity("SignalGrid.Ampelum.loader.load");
        activity?.SetTag("SignalGrid.Ampelum.loader.kind", "html");

        // UTF-8 unless a byte order mark names another encoding.
        using var reader = new StreamReader(
            ByteBudgetStream.Guard(source, context.MaxDocumentBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var html = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

        var headings = new List<string>();
        var text = Lines(html, headings, ct);
        var meta = new Dictionary<string, object?> { ["headings"] = (IReadOnlyList<string>)headings };
        if (context.SourceUri is { } uri)
        {
            meta["source"] = uri;
        }
        yield return new Document(context.SourceUri ?? "html", text, meta);
    }

    // A new line at each block tag, a space at a table cell, and the line ends of a pre kept.
    private static string Lines(string html, List<string> headings, CancellationToken ct)
    {
        var text = new StringBuilder();
        var pre = 0;
        var headingStart = -1;
        var at = 0;
        while (at < html.Length)
        {
            ct.ThrowIfCancellationRequested();
            var open = html.IndexOf('<', at);
            var end = open < 0 ? html.Length : open;
            // Line ends inside the markup are only spaces; inside a pre they are kept.
            text.Append(html.AsSpan(at, end - at).ToString().ReplaceLineEndings(pre > 0 ? "\n" : " "));
            if (open < 0)
            {
                break;
            }

            if (html.AsSpan(open).StartsWith(CommentStart))
            {
                var closed = html.IndexOf(CommentEnd, open, StringComparison.Ordinal);
                at = closed < 0 ? html.Length : closed + CommentEnd.Length;
                continue;
            }

            // A "<" that no tag name, "/", "!" or "?" follows is plain text, such as "a < b".
            var next = open + 1 < html.Length ? html[open + 1] : ' ';
            if (!char.IsAsciiLetter(next) && next is not ('/' or '!' or '?'))
            {
                text.Append('<');
                at = open + 1;
                continue;
            }

            var close = html.IndexOf('>', open);
            if (close < 0)
            {
                break;
            }

            var closing = next == '/';
            var start = closing ? open + EndMark.Length : open + 1;
            var length = 0;
            while (start + length < close && char.IsAsciiLetterOrDigit(html[start + length]))
            {
                length++;
            }

            var tag = html.Substring(start, length);
            at = close + 1;
            if (Headings.Contains(tag))
            {
                if (closing && headingStart >= 0)
                {
                    headings.Add(Collapse(WebUtility.HtmlDecode(text.ToString(headingStart, text.Length - headingStart))));
                    headingStart = -1;
                }
                else if (!closing)
                {
                    text.Append('\n');
                    headingStart = text.Length;
                    continue;
                }
            }

            if (tag.Equals("pre", StringComparison.OrdinalIgnoreCase))
            {
                pre = closing ? Math.Max(0, pre - 1) : pre + 1;
            }

            if (Blocks.Contains(tag))
            {
                text.Append('\n');
            }
            else if (tag.Equals("td", StringComparison.OrdinalIgnoreCase) || tag.Equals("th", StringComparison.OrdinalIgnoreCase))
            {
                text.Append(' ');
            }
            else if (!closing && Dropped.Contains(tag))
            {
                // The text up to the matching end tag is not content. With no end tag the rest of the file is dropped.
                var dropEnd = html.IndexOf(EndMark + tag, at, StringComparison.OrdinalIgnoreCase);
                at = dropEnd < 0 ? html.Length : dropEnd;
            }
        }

        var lines = WebUtility.HtmlDecode(text.ToString()).Split('\n')
            .Select(Collapse)
            .Where(line => line.Length > 0);
        return string.Join('\n', lines);
    }

    // One space between words, none at either end.
    private static string Collapse(string line) =>
        string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
