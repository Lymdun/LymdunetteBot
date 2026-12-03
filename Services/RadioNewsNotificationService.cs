using Disqord;
using Disqord.Bot.Hosting;
using Disqord.Http;
using Disqord.Rest;
using Microsoft.Extensions.Logging;

namespace LymdunetteBot.Services;

/// <summary>
/// Posts the new r/a/dio news (https://r-a-d.io/news) in the channel of the other r/a/dio notifications.
/// </summary>
public class RadioNewsNotificationService : DiscordBotService {
    const ulong CHANNEL_ID = StreamerNotificationService.CHANNEL_ID;
    static readonly TimeSpan pollInterval = TimeSpan.FromMinutes(10);
    static readonly string statePath = Path.Combine(AppContext.BaseDirectory, "data", "radio-news-state.json");

    const string LOGO_URL = $"{RadioNewsTracker.BASE_URL}/assets/images/logo_image_small.png";
    // Under Discord's limit of 4096 characters per embed description
    const int MAX_DESCRIPTION_LENGTH = 4000;
    // Keeps the title, description, author and footer under Discord's limit of 6000 characters per message
    const int MAX_FOOTER_LENGTH = 256;
    // Discord shows at most four images in one embed
    const int MAX_GALLERY_IMAGES = 4;
    const string CODE_FENCE = "```";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await Bot.WaitUntilReadyAsync(stoppingToken);

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LymdunetteBot/1.0");
            var tracker = new RadioNewsTracker(httpClient, statePath);

            Logger.LogInformation("Watching r/a/dio news for channel {ChannelId}; state: {StatePath}", CHANNEL_ID, statePath);

            while (!stoppingToken.IsCancellationRequested) {
                try {
                    await tracker.CheckForUpdatesAsync(SendNewsAsync, stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    Logger.LogError(ex, "Failed to check or deliver r/a/dio news; retrying in {PollInterval}", pollInterval);
                }

                await Task.Delay(pollInterval, stoppingToken);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Normal host shutdown, including cancellation while waiting for Discord.
        }
    }

    async Task SendNewsAsync(RadioNewsPost post, CancellationToken cancellationToken) {
        if (post.IsSummary) {
            Logger.LogWarning("Could not read the text of r/a/dio news {NewsId} from {Url}, posting its summary instead",
                post.Id, post.Url);
        }

        List<LocalMessage> messages = CreateMessages(post);

        // Until the first message is sent, a failure leaves the news unseen, to be sent again at the next poll.
        try {
            await Bot.SendMessageAsync(CHANNEL_ID, messages[0], cancellationToken: cancellationToken);
        } catch (RestApiException ex) when (ex.StatusCode == HttpResponseStatusCode.BadRequest) {
            // Discord would reject the news again at every poll, blocking the next ones: link to it instead.
            Logger.LogError(ex, "Discord rejected r/a/dio news {NewsId}, posting a link to it instead", post.Id);
            await Bot.SendMessageAsync(CHANNEL_ID, CreateLinkMessage(post), cancellationToken: cancellationToken);
            return;
        }

        // Once the news has started to be posted, it is not sent again, which would repeat its first messages.
        for (int index = 1; index < messages.Count; index++) {
            try {
                await Bot.SendMessageAsync(CHANNEL_ID, messages[index], cancellationToken: cancellationToken);
            } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                Logger.LogError(ex, "Failed to send part {Part}/{PartCount} of r/a/dio news {NewsId}; skipping the rest of it",
                    index + 1, messages.Count, post.Id);
                return;
            }
        }

        Logger.LogInformation("Sent r/a/dio news {NewsId}: {Title}", post.Id, post.Title);
    }

    static LocalMessage CreateLinkMessage(RadioNewsPost post) {
        return new LocalMessage()
            .WithContent($"📻 Nouvelle news sur **r/a/dio** : {post.Url.AbsoluteUri}")
            .WithAllowedMentions(LocalAllowedMentions.None);
    }

    /// <summary>
    /// Creates the news embed, split over several messages when the text is too long for one embed.
    /// The title is on the first embed; the images and the author are on the last one, after the text.
    /// </summary>
    internal static List<LocalMessage> CreateMessages(RadioNewsPost post) {
        MarkdownContent content = HtmlMarkdownFormatter.Convert(post.Html, post.Url);
        string newsUrl = post.Url.AbsoluteUri;

        var textParts = new List<string>();
        if (content.Markdown.Length > 0) {
            textParts.Add(content.Markdown);
        }

        List<string> extraImages = content.Images.Skip(MAX_GALLERY_IMAGES).ToList();
        if (extraImages.Count > 0) {
            textParts.Add(string.Join(" · ", extraImages.Select((url, index) =>
                HtmlMarkdownFormatter.MarkdownLink($"Image {MAX_GALLERY_IMAGES + index + 1}", url))));
        }

        if (post.IsSummary) {
            textParts.Add(HtmlMarkdownFormatter.MarkdownLink("Lire la suite sur r/a/dio", newsUrl));
        }

        List<string> descriptions = SplitText(string.Join("\n\n", textParts), MAX_DESCRIPTION_LENGTH);
        if (descriptions.Count == 0) {
            descriptions.Add(string.Empty);
        }

        List<string> images = content.Images.Take(MAX_GALLERY_IMAGES).ToList();
        var messages = new List<LocalMessage>();

        for (int index = 0; index < descriptions.Count; index++) {
            bool isFirst = index == 0;
            bool isLast = index == descriptions.Count - 1;

            var embed = new LocalEmbed().WithColor(Color.Orange);
            if (descriptions[index].Length > 0) {
                embed.WithDescription(descriptions[index]);
            }

            var embeds = new List<LocalEmbed> { embed };

            if (isFirst) {
                // Without a title, Discord would not show the link to the news
                string title = string.IsNullOrWhiteSpace(post.Title) ? $"News #{post.Id}" : post.Title;

                embed.WithAuthor("r/a/dio", LOGO_URL, $"{RadioNewsTracker.BASE_URL}/news")
                    .WithTitle(Truncate(title, Discord.Limits.Message.Embed.MaxTitleLength))
                    .WithUrl(newsUrl);
            }

            if (isLast) {
                if (!string.IsNullOrWhiteSpace(post.Author)) {
                    embed.WithFooter(Truncate($"Publiée par {post.Author}", MAX_FOOTER_LENGTH));
                }

                if (post.PublishedAt.HasValue) {
                    embed.WithTimestamp(post.PublishedAt.Value);
                }

                if (images.Count > 0) {
                    // Embeds of one message sharing the same URL are shown as one embed with an image gallery
                    embed.WithUrl(newsUrl).WithImageUrl(images[0]);
                    embeds.AddRange(images.Skip(1).Select(image => new LocalEmbed().WithUrl(newsUrl).WithImageUrl(image)));
                }
            }

            var message = new LocalMessage()
                .WithEmbeds(embeds)
                .WithAllowedMentions(LocalAllowedMentions.None);

            if (isFirst) {
                message.WithContent("📻 Nouvelle news sur **r/a/dio** !");
            }

            messages.Add(message);
        }

        return messages;
    }

    /// <summary>
    /// Splits the text into parts of at most <paramref name="maxLength"/> characters,
    /// preferably between paragraphs, then between lines, then between words.
    /// A code block cut in two is closed at the end of a part and opened again at the start of the next one.
    /// </summary>
    static List<string> SplitText(string text, int maxLength) {
        const string REOPENED_CODE_BLOCK = CODE_FENCE + "\n";

        var parts = new List<string>();
        text = text.Trim();

        // Leave room to close a code block
        int partLength = maxLength - ("\n" + CODE_FENCE).Length;

        while (text.Length > maxLength) {
            // Cut after a reopened code block's fence, so that every part moves the text forward
            int minCut = REOPENED_CODE_BLOCK.Length;
            (int cut, int separatorLength) = FindCut(text, "\n\n", partLength, minCut)
                ?? FindCut(text, "\n", partLength, minCut)
                ?? FindCut(text, " ", partLength, minCut)
                ?? (char.IsHighSurrogate(text[partLength - 1]) ? partLength - 1 : partLength, 0);

            string part = text[..cut].TrimEnd();
            text = text[(cut + separatorLength)..];

            if (CountOccurrences(part, CODE_FENCE) % 2 == 1) {
                part += "\n" + CODE_FENCE;
                text = REOPENED_CODE_BLOCK + text;
            }

            parts.Add(part);
        }

        if (text.Trim().Length > 0) {
            parts.Add(text);
        }

        return parts;
    }

    static (int Cut, int SeparatorLength)? FindCut(string text, string separator, int maxLength, int minCut) {
        int cut = text.LastIndexOf(separator, maxLength - separator.Length, StringComparison.Ordinal);
        return cut > minCut ? (cut, separator.Length) : null;
    }

    static int CountOccurrences(string text, string value) {
        int count = 0;
        for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)) {
            count++;
        }

        return count;
    }

    static string Truncate(string value, int maxLength) {
        if (value.Length <= maxLength) {
            return value;
        }

        int length = maxLength - 1;
        if (char.IsHighSurrogate(value[length - 1])) {
            length--;
        }

        return value[..length] + "…";
    }
}
