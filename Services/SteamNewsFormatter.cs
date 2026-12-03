using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LymdunetteBot.Services;

/// <summary>
/// Converts the BBCode of a Steam announcement into Discord markdown, by turning it into HTML for
/// <see cref="HtmlMarkdownFormatter"/>. Images and videos are left out; YouTube videos become links.
/// </summary>
internal static class SteamNewsFormatter {
    static readonly TimeSpan regexTimeout = TimeSpan.FromSeconds(1);

    // [b], [/b], [*], [url=https://...], [url="https://..."], [previewyoutube=ID;full], [img src="..."]
    static readonly Regex tagRegex = new(@"\[(/?)(\*|[a-zA-Z][a-zA-Z0-9]*)(=[^\]]*|\s[^\]]*)?\]",
        RegexOptions.CultureInvariant, regexTimeout);

    static readonly Regex youTubeIdRegex = new(@"^[a-zA-Z0-9_-]+$", RegexOptions.CultureInvariant, regexTimeout);

    static readonly Dictionary<string, string> htmlElements = new() {
        ["b"] = "b", ["i"] = "i", ["u"] = "u", ["strike"] = "s",
        ["h1"] = "h1", ["h2"] = "h2", ["h3"] = "h3", ["h4"] = "h4", ["h5"] = "h5", ["h6"] = "h6",
        ["p"] = "p", ["quote"] = "blockquote",
        ["table"] = "table", ["tr"] = "tr", ["td"] = "td", ["th"] = "td"
    };

    // Tags whose content is not read as BBCode: shown as it is (code, noparse) or left out (an image URL...)
    static readonly HashSet<string> contentElements = ["code", "noparse", "img", "video", "previewyoutube"];

    // Tags left out, keeping their text
    static readonly HashSet<string> ignoredTags = ["spoiler"];

    internal static string Convert(string bbCode, Uri newsUri) {
        return HtmlMarkdownFormatter.Convert(ToHtml(bbCode), newsUri).Markdown;
    }

    static string ToHtml(string bbCode) {
        bbCode = bbCode.Replace("\r\n", "\n").Replace('\r', '\n');

        var html = new StringBuilder();
        // The open lists, with whether their last item is still open: older posts do not close [*]
        var lists = new List<(string Element, bool ItemOpen)>();
        int position = 0;

        void AppendText(string text) {
            html.Append(WebUtility.HtmlEncode(text).Replace("\n", "<br>"));
        }

        void OpenList(string element) {
            lists.Add((element, false));
            html.Append($"<{element}>");
        }

        void CloseItem() {
            if (lists.Count > 0 && lists[^1].ItemOpen) {
                html.Append("</li>");
                lists[^1] = (lists[^1].Element, false);
            }
        }

        for (Match match = tagRegex.Match(bbCode); match.Success; match = tagRegex.Match(bbCode, position)) {
            AppendText(bbCode[position..match.Index]);
            position = match.Index + match.Length;

            bool closing = match.Groups[1].Value == "/";
            string name = match.Groups[2].Value.ToLowerInvariant();
            string value = ReadValue(match.Groups[3].Value);

            if (contentElements.Contains(name)) {
                if (!closing) {
                    int end = bbCode.IndexOf($"[/{name}]", position, StringComparison.OrdinalIgnoreCase);
                    string content = end >= 0 ? bbCode[position..end] : string.Empty;
                    position = end >= 0 ? end + $"[/{name}]".Length : position;
                    AppendContentElement(html, name, value, content);
                }

                continue;
            }

            switch (name) {
                case "list" or "olist" when !closing:
                    OpenList(name == "olist" ? "ol" : "ul");
                    break;
                case "list" or "olist":
                    if (lists.Count > 0) {
                        CloseItem();
                        html.Append($"</{lists[^1].Element}>");
                        lists.RemoveAt(lists.Count - 1);
                    }

                    break;
                case "*" when !closing:
                    if (lists.Count == 0) {
                        OpenList("ul");
                    }

                    CloseItem();
                    html.Append("<li>");
                    lists[^1] = (lists[^1].Element, true);
                    break;
                case "*":
                    CloseItem();
                    break;
                case "url" when !closing:
                    // [url]https://...[/url] is a bare URL, which Discord already turns into a link
                    if (value.Length > 0) {
                        html.Append($"<a href=\"{WebUtility.HtmlEncode(value)}\">");
                    }

                    break;
                case "url":
                    html.Append("</a>");
                    break;
                case "hr":
                    if (!closing) {
                        html.Append("<hr>");
                    }

                    break;
                default:
                    if (htmlElements.TryGetValue(name, out string? element)) {
                        html.Append(closing ? $"</{element}>" : $"<{element}>");
                    } else if (!ignoredTags.Contains(name)) {
                        // Not BBCode, e.g. "[CLOSED BETA]" in the text
                        AppendText(match.Value);
                    }

                    break;
            }
        }

        AppendText(bbCode[position..]);
        return html.ToString();
    }

    static void AppendContentElement(StringBuilder html, string name, string value, string content) {
        switch (name) {
            case "code":
                html.Append("<pre>").Append(WebUtility.HtmlEncode(content)).Append("</pre>");
                break;
            case "noparse":
                html.Append(WebUtility.HtmlEncode(content).Replace("\n", "<br>"));
                break;
            case "previewyoutube":
                // [previewyoutube=ID;full]: Discord shows the video of a bare YouTube link
                string id = value.Split(';')[0];
                if (youTubeIdRegex.IsMatch(id)) {
                    html.Append($"<p>https://www.youtube.com/watch?v={id}</p>");
                }

                break;
        }
    }

    /// <summary>
    /// Reads the value of a tag written <c>[tag=value]</c> or <c>[tag="value" other="..."]</c>.
    /// </summary>
    static string ReadValue(string attributes) {
        if (!attributes.StartsWith('=')) {
            return string.Empty;
        }

        string value = attributes[1..].Trim();
        if (value.StartsWith('"')) {
            int end = value.IndexOf('"', 1);
            return end > 0 ? value[1..end] : value[1..];
        }

        return value;
    }
}
