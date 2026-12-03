using Disqord;
using Disqord.Bot.Hosting;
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
    // Discord shows at most four images in one embed
    const int MAX_GALLERY_IMAGES = 4;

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

        foreach (LocalMessage message in CreateMessages(post)) {
            await Bot.SendMessageAsync(CHANNEL_ID, message, cancellationToken: cancellationToken);
        }

        Logger.LogInformation("Sent r/a/dio news {NewsId}: {Title}", post.Id, post.Title);
    }

    /// <summary>
    /// Creates the news embed, split over several messages when the text is too long for one embed.
    /// The title is on the first embed; the images and the author are on the last one, after the text.
    /// </summary>
    internal static List<LocalMessage> CreateMessages(RadioNewsPost post) {
        RadioNewsContent content = RadioNewsFormatter.Convert(post.Html, post.Url);
        string newsUrl = post.Url.AbsoluteUri;

        var textParts = new List<string>();
        if (content.Markdown.Length > 0) {
            textParts.Add(content.Markdown);
        }

        List<string> extraImages = content.Images.Skip(MAX_GALLERY_IMAGES).ToList();
        if (extraImages.Count > 0) {
            textParts.Add(string.Join(" · ", extraImages.Select((url, index) => $"[Image {MAX_GALLERY_IMAGES + index + 1}]({url})")));
        }

        if (post.IsSummary) {
            textParts.Add($"[Lire la suite sur r/a/dio]({newsUrl})");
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
                embed.WithAuthor("r/a/dio", LOGO_URL, $"{RadioNewsTracker.BASE_URL}/news")
                    .WithTitle(Truncate(post.Title, Discord.Limits.Message.Embed.MaxTitleLength))
                    .WithUrl(newsUrl);
            }

            if (isLast) {
                if (!string.IsNullOrWhiteSpace(post.Author)) {
                    embed.WithFooter(Truncate($"Publiée par {post.Author}", Discord.Limits.Message.Embed.Footer.MaxTextLength));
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
    /// </summary>
    static List<string> SplitText(string text, int maxLength) {
        var parts = new List<string>();
        text = text.Trim();

        while (text.Length > maxLength) {
            int cut = FindCut(text, "\n\n", maxLength);
            if (cut <= 0) {
                cut = FindCut(text, "\n", maxLength);
            }

            if (cut <= 0) {
                cut = FindCut(text, " ", maxLength);
            }

            if (cut <= 0) {
                cut = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
            }

            parts.Add(text[..cut].TrimEnd());
            text = text[cut..].TrimStart();
        }

        if (text.Length > 0) {
            parts.Add(text);
        }

        return parts;
    }

    static int FindCut(string text, string separator, int maxLength) {
        return text.LastIndexOf(separator, maxLength - separator.Length, StringComparison.Ordinal);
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
