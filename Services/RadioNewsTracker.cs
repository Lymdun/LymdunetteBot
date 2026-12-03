using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LymdunetteBot.Services;

/// <summary>
/// Watches the r/a/dio news (https://r-a-d.io/news) for new posts.
/// The news API (/api/news) gives neither the post IDs nor their links, so the posts are read from the HTML pages:
/// the news list for the IDs, title, author and date, and each post's own page for its full text.
/// </summary>
internal sealed class RadioNewsTracker(HttpClient httpClient, string statePath) {
    internal const string BASE_URL = "https://r-a-d.io";
    // Force the theme used to render the pages: holiday and DJ themes take priority over the default one
    // and could render the news differently.
    const string THEME_QUERY = "?theme=default-dark";

    static readonly TimeSpan regexTimeout = TimeSpan.FromSeconds(1);
    const RegexOptions REGEX_OPTIONS = RegexOptions.Singleline | RegexOptions.CultureInvariant;

    const long MAX_UNIX_SECONDS = 253402300799; // 9999-12-31

    static readonly Regex articleRegex = new(@"<article\b[^>]*>(.*?)</article>", REGEX_OPTIONS, regexTimeout);
    static readonly Regex newsLinkRegex = new(@"<a\b[^>]*\bhref=""/news/(\d+)""", REGEX_OPTIONS, regexTimeout);
    static readonly Regex titleRegex = new(@"<span\b[^>]*\bclass=""(?:[^""]*\s)?news-title(?:\s[^""]*)?""[^>]*>(.*?)</span>", REGEX_OPTIONS, regexTimeout);
    static readonly Regex authorRegex = new(@"<span\b[^>]*\bclass=""(?:[^""]*\s)?page-home-news-author(?:\s[^""]*)?""[^>]*>([^<]*)", REGEX_OPTIONS, regexTimeout);
    static readonly Regex dateRegex = new(@"<time\b[^>]*\bdatetime=""(\d+)""", REGEX_OPTIONS, regexTimeout);
    static readonly Regex messageBodyRegex = new(@"<div\b[^>]*\bclass=""(?:[^""]*\s)?message-body(?:\s[^""]*)?""[^>]*>", REGEX_OPTIONS, regexTimeout);
    static readonly Regex divTagRegex = new(@"<(/?)div\b[^>]*>", REGEX_OPTIONS, regexTimeout);
    // "x days ago" shown above the text of a post's page
    static readonly Regex postAgeRegex = new(@"^\s*<strong>\s*<time\b[^>]*\bhas-timeago\b[^>]*>.*?</time>\s*</strong>", REGEX_OPTIONS, regexTimeout);

    readonly string _statePath = Path.GetFullPath(statePath);
    RadioNewsState? _state;
    bool _stateNeedsSave;

    internal async Task CheckForUpdatesAsync(
        Func<RadioNewsPost, CancellationToken, Task> notify,
        CancellationToken cancellationToken) {
        _state ??= await ReadStateAsync(cancellationToken);

        // Finish any failed save before sending another notification.
        await SavePendingStateAsync(cancellationToken);
        List<RadioNewsSummary> news = await FetchNewsListAsync(cancellationToken);

        if (_state == null) {
            // The first successful poll establishes a baseline without posting old news.
            _state = new RadioNewsState {
                MinBaselineId = news.Min(summary => summary.Id),
                SeenIds = news.Select(summary => summary.Id).ToHashSet()
            };
            _stateNeedsSave = true;
            await SavePendingStateAsync(cancellationToken);
            return;
        }

        // The news page only lists the latest posts: when one of them is deleted, an older post that was never
        // seen comes back into the list. Posts older than the baseline are therefore never announced.
        IEnumerable<RadioNewsSummary> newNews = news
            .Where(summary => summary.Id >= _state.MinBaselineId && !_state.SeenIds.Contains(summary.Id))
            .OrderBy(summary => summary.Id);

        foreach (RadioNewsSummary summary in newNews) {
            RadioNewsPost post = await FetchPostAsync(summary, cancellationToken);
            await notify(post, cancellationToken);

            _state.SeenIds.Add(summary.Id);
            _stateNeedsSave = true;
            await SavePendingStateAsync(cancellationToken);
        }
    }

    async Task<List<RadioNewsSummary>> FetchNewsListAsync(CancellationToken cancellationToken) {
        string html = await httpClient.GetStringAsync($"{BASE_URL}/news{THEME_QUERY}", cancellationToken);

        var news = new List<RadioNewsSummary>();
        foreach (Match articleMatch in articleRegex.Matches(html)) {
            string article = articleMatch.Groups[1].Value;

            Match linkMatch = newsLinkRegex.Match(article);
            Match titleMatch = titleRegex.Match(article);
            if (!linkMatch.Success || !titleMatch.Success || !int.TryParse(linkMatch.Groups[1].Value, out int id)) {
                continue;
            }

            Match authorMatch = authorRegex.Match(article);
            Match dateMatch = dateRegex.Match(article);

            news.Add(new RadioNewsSummary(
                id,
                PlainText(titleMatch.Groups[1].Value),
                authorMatch.Success ? PlainText(authorMatch.Groups[1].Value) : null,
                dateMatch.Success && long.TryParse(dateMatch.Groups[1].Value, out long unixSeconds)
                                  && unixSeconds > 0 && unixSeconds <= MAX_UNIX_SECONDS
                    ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                    : null,
                ExtractMessageBody(article) ?? string.Empty));
        }

        if (news.Count == 0) {
            throw new InvalidDataException("The r/a/dio news page contains no news.");
        }

        return news.DistinctBy(summary => summary.Id).ToList();
    }

    async Task<RadioNewsPost> FetchPostAsync(RadioNewsSummary summary, CancellationToken cancellationToken) {
        var url = new Uri($"{BASE_URL}/news/{summary.Id}");
        string html = await httpClient.GetStringAsync($"{url.AbsoluteUri}{THEME_QUERY}", cancellationToken);

        string? text = ExtractPostText(html);

        // Should the page layout change, post the summary shown in the news list rather than nothing.
        return new RadioNewsPost(
            summary.Id,
            url,
            summary.Title,
            summary.Author,
            summary.PublishedAt,
            text ?? summary.SummaryHtml,
            IsSummary: text == null);
    }

    static string? ExtractPostText(string html) {
        int pageStart = html.IndexOf("id=\"page-news-single\"", StringComparison.Ordinal);
        if (pageStart < 0) {
            return null;
        }

        Match articleMatch = articleRegex.Match(html, pageStart);
        if (!articleMatch.Success) {
            return null;
        }

        string? body = ExtractMessageBody(articleMatch.Groups[1].Value);
        return body == null ? null : postAgeRegex.Replace(body, string.Empty, 1);
    }

    /// <summary>
    /// Returns the inner HTML of the "message-body" div of a news article.
    /// </summary>
    static string? ExtractMessageBody(string article) {
        Match bodyMatch = messageBodyRegex.Match(article);
        if (!bodyMatch.Success) {
            return null;
        }

        // Find the matching closing tag, skipping the divs nested in the body
        int bodyStart = bodyMatch.Index + bodyMatch.Length;
        int depth = 1;
        for (Match tagMatch = divTagRegex.Match(article, bodyStart); tagMatch.Success; tagMatch = tagMatch.NextMatch()) {
            depth += tagMatch.Groups[1].Value == "/" ? -1 : 1;
            if (depth == 0) {
                return article[bodyStart..tagMatch.Index];
            }
        }

        return null;
    }

    static string PlainText(string html) {
        string text = Regex.Replace(html, "<[^>]*>", string.Empty, RegexOptions.None, regexTimeout);
        return WebUtility.HtmlDecode(text).Trim();
    }

    async Task<RadioNewsState?> ReadStateAsync(CancellationToken cancellationToken) {
        try {
            await using var stream = File.OpenRead(_statePath);
            var state = await JsonSerializer.DeserializeAsync<RadioNewsState>(stream, cancellationToken: cancellationToken);
            if (state == null || state.Version != 1 || state.MinBaselineId <= 0 || state.SeenIds == null) {
                throw new InvalidDataException($"Invalid r/a/dio news notification state: {_statePath}");
            }

            return state;
        } catch (FileNotFoundException) {
            return null;
        } catch (DirectoryNotFoundException) {
            return null;
        }
    }

    async Task SavePendingStateAsync(CancellationToken cancellationToken) {
        if (!_stateNeedsSave) {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        string temporaryPath = _statePath + ".tmp";
        try {
            await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(_state), cancellationToken);
            File.Move(temporaryPath, _statePath, overwrite: true);
            _stateNeedsSave = false;
        } finally {
            if (File.Exists(temporaryPath)) {
                File.Delete(temporaryPath);
            }
        }
    }

    sealed record RadioNewsSummary(int Id, string Title, string? Author, DateTimeOffset? PublishedAt, string SummaryHtml);

    sealed class RadioNewsState {
        [JsonRequired]
        public int Version { get; init; } = 1;

        // Oldest post listed on the first poll
        [JsonRequired]
        public int MinBaselineId { get; init; }

        [JsonRequired]
        public HashSet<int> SeenIds { get; init; } = [];
    }
}

/// <param name="Html">The HTML of the post's text, or of its summary when <paramref name="IsSummary"/> is true.</param>
/// <param name="IsSummary">Whether the full text could not be read from the post's page.</param>
internal sealed record RadioNewsPost(
    int Id,
    Uri Url,
    string Title,
    string? Author,
    DateTimeOffset? PublishedAt,
    string Html,
    bool IsSummary);
