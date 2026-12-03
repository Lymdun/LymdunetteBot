using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LymdunetteBot.Services;

/// <summary>
/// Converts HTML into Discord markdown: the HTML of r/a/dio news posts, which the site renders from markdown,
/// and of Steam announcements, converted from their BBCode.
/// Images are taken out of the text and returned apart, to be shown as embed images.
/// </summary>
internal static class HtmlMarkdownFormatter {
    static readonly TimeSpan regexTimeout = TimeSpan.FromSeconds(1);

    static readonly Regex tagRegex = new(
        @"<!--.*?-->|<(/?)([a-zA-Z][a-zA-Z0-9]*)((?:[^>""']|""[^""]*""|'[^']*')*)>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, regexTimeout);

    static readonly Regex attributeRegex = new(
        @"([^\s""'=/<>]+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+)))?",
        RegexOptions.CultureInvariant, regexTimeout);

    // A tag ending with "/", except when the "/" ends an unquoted attribute value (e.g. <a href=https://r-a-d.io/>)
    static readonly Regex selfClosingRegex = new(@"(?:^|[\s""'])/$", RegexOptions.CultureInvariant, regexTimeout);

    static readonly Regex urlRegex = new(@"https?://[^\s<>]+", RegexOptions.CultureInvariant, regexTimeout);

    // Starts the lines of a block rendered inside an inline element, which must be left as they are when the
    // surrounding paragraph is finished. A private use character, removed from the text beforehand.
    const char FINISHED_LINE_MARKER = '';

    static readonly HashSet<string> voidElements = [
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"
    ];

    static readonly HashSet<string> blockElements = [
        "address", "article", "aside", "blockquote", "details", "dd", "div", "dl", "dt", "figcaption", "figure",
        "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "li", "main", "nav", "ol", "p", "pre",
        "section", "summary", "table", "tbody", "tfoot", "thead", "tr", "ul"
    ];

    static readonly HashSet<string> ignoredElements = [
        "button", "form", "iframe", "noscript", "object", "script", "select", "style", "svg", "template", "textarea"
    ];

    internal static MarkdownContent Convert(string html, Uri baseUri) {
        ElementNode root = Parse(html.Replace("\r\n", "\n").Replace('\r', '\n'));
        var context = new RenderContext(baseUri);

        string markdown = string.Join("\n\n", RenderBlocks(root.Children, context));
        markdown = Regex.Replace(markdown, @"\n{3,}", "\n\n", RegexOptions.None, regexTimeout).Trim();

        return new MarkdownContent(markdown, context.Images);
    }

    #region Parsing

    /// <summary>
    /// Builds a lenient element tree: unknown closing tags are ignored and unclosed elements end with their parent.
    /// </summary>
    static ElementNode Parse(string html) {
        var root = new ElementNode("#root", new Dictionary<string, string>());
        var openElements = new List<ElementNode> { root };
        int position = 0;

        foreach (Match match in tagRegex.Matches(html)) {
            if (match.Index > position) {
                openElements[^1].Children.Add(new TextNode(DecodeText(html[position..match.Index])));
            }

            position = match.Index + match.Length;

            if (match.Value.StartsWith("<!--", StringComparison.Ordinal)) {
                continue;
            }

            string name = match.Groups[2].Value.ToLowerInvariant();

            if (match.Groups[1].Value == "/") {
                int index = openElements.FindLastIndex(element => element.Name == name);
                if (index > 0) {
                    openElements.RemoveRange(index, openElements.Count - index);
                }

                continue;
            }

            string attributes = match.Groups[3].Value;
            bool selfClosing = selfClosingRegex.IsMatch(attributes);

            var element = new ElementNode(name, ParseAttributes(attributes));
            openElements[^1].Children.Add(element);

            if (!selfClosing && !voidElements.Contains(name)) {
                openElements.Add(element);
            }
        }

        if (position < html.Length) {
            openElements[^1].Children.Add(new TextNode(DecodeText(html[position..])));
        }

        return root;
    }

    static string DecodeText(string html) {
        return WebUtility.HtmlDecode(html).Replace(FINISHED_LINE_MARKER.ToString(), string.Empty);
    }

    static Dictionary<string, string> ParseAttributes(string attributes) {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in attributeRegex.Matches(attributes)) {
            string value = match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Success ? match.Groups[3].Value
                : match.Groups[4].Value;

            result.TryAdd(match.Groups[1].Value, WebUtility.HtmlDecode(value));
        }

        return result;
    }

    #endregion

    #region Block rendering

    /// <summary>
    /// Renders nodes as a list of blocks (paragraphs, lists, quotes...): consecutive inline nodes form one paragraph.
    /// </summary>
    static List<string> RenderBlocks(IEnumerable<Node> nodes, RenderContext context) {
        var blocks = new List<string>();
        var paragraph = new StringBuilder();

        void FlushParagraph() {
            string text = FinishParagraph(paragraph.ToString());
            if (text.Length > 0) {
                blocks.Add(text);
            }

            paragraph.Clear();
        }

        foreach (Node node in nodes) {
            if (node is ElementNode element && blockElements.Contains(element.Name)) {
                FlushParagraph();

                string block = RenderBlock(element, context);
                if (block.Length > 0) {
                    blocks.Add(block);
                }
            } else {
                paragraph.Append(RenderInline(node, context));
            }
        }

        FlushParagraph();
        return blocks;
    }

    static string RenderBlock(ElementNode element, RenderContext context) {
        switch (element.Name) {
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6": {
                // Bold rather than a markdown header, which is too large for an embed
                string title = FinishParagraph(RenderInlineChildren(element, context)).Replace("**", string.Empty);
                return title.Length > 0 ? $"**{title}**" : string.Empty;
            }
            case "ul" or "ol":
                return RenderList(element, context);
            case "li":
                return RenderListItem("- ", element, context);
            case "blockquote": {
                string quote = string.Join("\n", RenderBlocks(element.Children, context));
                return quote.Length > 0
                    ? string.Join("\n", quote.Split('\n').Select(line => "> " + line))
                    : string.Empty;
            }
            case "pre": {
                string code = element.GetTextContent().Trim('\n', '\r').Replace("```", "`​``");
                return code.Length > 0 ? $"```\n{code}\n```" : string.Empty;
            }
            case "hr":
                return "────────────";
            case "tr": {
                IEnumerable<string> cells = element.Children
                    .Select(cell => FinishParagraph(RenderInline(cell, context)).Replace('\n', ' '))
                    .Where(cell => cell.Length > 0);
                return string.Join(" | ", cells);
            }
            case "table" or "thead" or "tbody" or "tfoot":
                return string.Join("\n", RenderBlocks(element.Children, context));
            default:
                return string.Join("\n\n", RenderBlocks(element.Children, context));
        }
    }

    static string RenderList(ElementNode list, RenderContext context) {
        bool ordered = list.Name == "ol";
        int number = ordered && int.TryParse(list.GetAttribute("start"), out int start) ? start : 1;

        var items = new List<string>();
        foreach (ElementNode item in list.Children.OfType<ElementNode>().Where(child => child.Name == "li")) {
            string marker = ordered ? $"{number}. " : "- ";
            string rendered = RenderListItem(marker, item, context);

            // Empty items (e.g. an image only) are left out without leaving a gap in the numbering
            if (rendered.Length > 0) {
                items.Add(rendered);
                number++;
            }
        }

        return string.Join("\n", items);
    }

    static string RenderListItem(string marker, ElementNode item, RenderContext context) {
        string content = string.Join("\n", RenderBlocks(item.Children, context));
        if (content.Length == 0) {
            return string.Empty;
        }

        // Indent the following lines (including nested lists) under the item's text
        string indent = new(' ', marker.Length);
        string[] lines = content.Split('\n');
        return marker + lines[0] + string.Concat(lines.Skip(1).Select(line => "\n" + (line.Length > 0 ? indent + line : line)));
    }

    /// <summary>
    /// Cleans up the whitespace of a paragraph and escapes what Discord would read as a block marker at a line start.
    /// </summary>
    static string FinishParagraph(string text) {
        return string.Join("\n", text.Split('\n').Select(FinishLine)).Trim('\n');
    }

    static string FinishLine(string line) {
        int markerIndex = line.IndexOf(FINISHED_LINE_MARKER);
        if (markerIndex >= 0) {
            // Line of a block rendered inside an inline element: already finished
            return line[..markerIndex].Trim(' ') + line[(markerIndex + 1)..].Replace(FINISHED_LINE_MARKER.ToString(), string.Empty);
        }

        line = Regex.Replace(line, " {2,}", " ", RegexOptions.None, regexTimeout).Trim(' ');
        return EscapeLineStart(line);
    }

    static string EscapeLineStart(string line) {
        if (line.Length == 0) {
            return line;
        }

        // Headers (#), subtext (-#), quotes (>) and lists (-, +, 1.)
        if (line[0] is '#' or '>' or '-' or '+') {
            return "\\" + line;
        }

        Match orderedListMatch = Regex.Match(line, @"^\d+\.", RegexOptions.None, regexTimeout);
        if (orderedListMatch.Success) {
            return line.Insert(orderedListMatch.Length - 1, "\\");
        }

        return line;
    }

    #endregion

    #region Inline rendering

    static string RenderInlineChildren(ElementNode element, RenderContext context) {
        var builder = new StringBuilder();
        foreach (Node child in element.Children) {
            builder.Append(RenderInline(child, context));
        }

        return builder.ToString();
    }

    static string RenderInline(Node node, RenderContext context) {
        if (node is TextNode text) {
            return EscapeText(Regex.Replace(text.Text, @"\s+", " ", RegexOptions.None, regexTimeout));
        }

        var element = (ElementNode)node;
        if (ignoredElements.Contains(element.Name)) {
            return string.Empty;
        }

        switch (element.Name) {
            case "br":
                return "\n";
            case "img":
                AddImage(element, context);
                return string.Empty;
            case "strong" or "b":
                return Wrap("**", RenderInlineChildren(element, context));
            case "em" or "i" or "cite":
                return Wrap("*", RenderInlineChildren(element, context));
            case "u" or "ins":
                return Wrap("__", RenderInlineChildren(element, context));
            case "del" or "s" or "strike":
                return Wrap("~~", RenderInlineChildren(element, context));
            case "code" or "kbd" or "samp":
                return RenderCode(element.GetTextContent());
            case "a":
                return RenderLink(element, context);
            case "time":
                return RenderTime(element, context);
            default:
                if (blockElements.Contains(element.Name)) {
                    // Block inside an inline element (e.g. a list in a link): render it as a block, on its own lines
                    string block = RenderBlock(element, context);
                    if (block.Length == 0) {
                        return string.Empty;
                    }

                    IEnumerable<string> lines = block.Split('\n').Select(line => FINISHED_LINE_MARKER + line);
                    return "\n" + string.Join("\n", lines) + "\n";
                }

                return RenderInlineChildren(element, context);
        }
    }

    /// <summary>
    /// Wraps the content in a markdown marker, leaving the surrounding spaces outside so that Discord still applies it.
    /// </summary>
    static string Wrap(string marker, string content) {
        return KeepOuterWhitespace(content, trimmed => marker + trimmed + marker);
    }

    /// <summary>
    /// Renders the trimmed content, then puts its leading and trailing whitespace back around it.
    /// </summary>
    static string KeepOuterWhitespace(string content, Func<string, string> render) {
        string trimmed = content.Trim();
        if (trimmed.Length == 0) {
            return content;
        }

        string leading = content[..(content.Length - content.TrimStart().Length)];
        string trailing = content[content.TrimEnd().Length..];
        return leading + render(trimmed) + trailing;
    }

    static string RenderCode(string code) {
        code = Regex.Replace(code, @"\s+", " ", RegexOptions.None, regexTimeout);
        if (code.Trim().Length == 0) {
            return code;
        }

        return code.Contains('`') ? $"`` {code} ``" : $"`{code}`";
    }

    static string RenderLink(ElementNode element, RenderContext context) {
        string content = RenderInlineChildren(element, context);
        string? url = ResolveUrl(element.GetAttribute("href"), context.BaseUri);

        // A link around an image only (already collected) is left out by KeepOuterWhitespace
        if (url == null) {
            return content;
        }

        return KeepOuterWhitespace(content, label => {
            label = label.Replace('\n', ' ');

            // Discord already turns bare URLs into links
            return label == url || label == element.GetAttribute("href") ? url : MarkdownLink(label, url);
        });
    }

    /// <summary>
    /// Creates a masked link, escaping the URL characters that would end it early.
    /// </summary>
    internal static string MarkdownLink(string label, string url) {
        string escapedUrl = url.Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29");
        return $"[{label}]({escapedUrl})";
    }

    /// <summary>
    /// Turns the times (e.g. a stream schedule) into Discord timestamps, which every reader sees in their own time zone.
    /// The site shows "start - end" when the time has a duration.
    /// </summary>
    static string RenderTime(ElementNode element, RenderContext context) {
        const long MAX_UNIX_SECONDS = 253402300799; // 9999-12-31

        if (!long.TryParse(element.GetAttribute("datetime"), out long start) || start <= 0 || start > MAX_UNIX_SECONDS) {
            return RenderInlineChildren(element, context);
        }

        string timestamp = $"<t:{start}:f>";

        if (long.TryParse(element.GetAttribute("data-dur"), out long durationMs) && durationMs > 0) {
            long end = start + durationMs / 1000;
            if (end <= MAX_UNIX_SECONDS) {
                string endFormat = durationMs < TimeSpan.FromDays(1).TotalMilliseconds ? "t" : "f";
                timestamp += $" - <t:{end}:{endFormat}>";
            }
        }

        return timestamp;
    }

    static void AddImage(ElementNode element, RenderContext context) {
        string? url = ResolveUrl(element.GetAttribute("src"), context.BaseUri);
        if (url != null && !context.Images.Contains(url)) {
            context.Images.Add(url);
        }
    }

    static string? ResolveUrl(string? value, Uri baseUri) {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(baseUri, value.Trim(), out Uri? uri)) {
            return null;
        }

        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    /// <summary>
    /// Escapes Discord markdown in text, except in URLs which Discord would no longer recognize.
    /// </summary>
    static string EscapeText(string text) {
        var builder = new StringBuilder(text.Length);
        int position = 0;

        foreach (Match match in urlRegex.Matches(text)) {
            AppendEscaped(builder, text[position..match.Index]);
            builder.Append(match.Value);
            position = match.Index + match.Length;
        }

        AppendEscaped(builder, text[position..]);
        return builder.ToString();
    }

    static void AppendEscaped(StringBuilder builder, string text) {
        foreach (char character in text) {
            if (character is '\\' or '*' or '_' or '~' or '`' or '|' or '[' or ']') {
                builder.Append('\\');
            }

            builder.Append(character);
        }
    }

    #endregion

    #region Nodes

    abstract class Node;

    sealed class TextNode(string text) : Node {
        public string Text { get; } = text;
    }

    sealed class ElementNode(string name, Dictionary<string, string> attributes) : Node {
        public string Name { get; } = name;

        public List<Node> Children { get; } = [];

        public string? GetAttribute(string attributeName) {
            return attributes.GetValueOrDefault(attributeName);
        }

        public string GetTextContent() {
            var builder = new StringBuilder();
            AppendTextContent(this, builder);
            return builder.ToString();
        }

        static void AppendTextContent(ElementNode element, StringBuilder builder) {
            foreach (Node child in element.Children) {
                switch (child) {
                    case TextNode text:
                        builder.Append(text.Text);
                        break;
                    case ElementNode { Name: "br" }:
                        builder.Append('\n');
                        break;
                    case ElementNode childElement:
                        AppendTextContent(childElement, builder);
                        break;
                }
            }
        }
    }

    sealed class RenderContext(Uri baseUri) {
        public Uri BaseUri { get; } = baseUri;

        public List<string> Images { get; } = [];
    }

    #endregion
}

/// <param name="Markdown">The text, as Discord markdown.</param>
/// <param name="Images">The absolute URLs of the images, in order of appearance.</param>
internal sealed record MarkdownContent(string Markdown, IReadOnlyList<string> Images);
