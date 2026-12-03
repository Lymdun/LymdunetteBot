using System.Text.RegularExpressions;
using Disqord;
using Disqord.Bot.Hosting;
using Disqord.Gateway;
using Disqord.Rest;
using LymdunetteBot.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LymdunetteBot.Services;

public class SteamUpdateNotificationService(IConfiguration configuration) : DiscordBotService {
    const ulong CHANNEL_ID = 1372263024638824669;
    static readonly TimeSpan pollInterval = TimeSpan.FromMinutes(5);
    readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override ValueTask OnReady(ReadyEventArgs e) {
        _ready.TrySetResult();
        return default;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await _ready.Task.WaitAsync(stoppingToken);

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LymdunetteBot/1.0");
            string statePath = configuration["STEAM_NEWS_STATE_PATH"] ?? Path.Combine("data", "steam-news-3055070.json");
            var tracker = new SteamNewsTracker(httpClient, statePath);

            Logger.LogInformation("Watching Fateful Bullet Steam announcements for channel {ChannelId}; state: {StatePath}",
                CHANNEL_ID, Path.GetFullPath(statePath));

            while (!stoppingToken.IsCancellationRequested) {
                try {
                    await tracker.CheckForUpdatesAsync(SendNotificationAsync, stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    Logger.LogError(ex, "Failed to check or deliver Steam updates; retrying in five minutes");
                }

                await Task.Delay(pollInterval, stoppingToken);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Normal host shutdown, including cancellation while waiting for Discord.
        }
    }

    async Task SendNotificationAsync(SteamNewsItem item, CancellationToken cancellationToken) {
        await Bot.SendMessageAsync(CHANNEL_ID, CreateMessage(item), cancellationToken: cancellationToken);
        Logger.LogInformation("Sent Steam announcement {NewsId}: {Title}", item.Gid, item.Title);
    }

    internal static LocalMessage CreateMessage(SteamNewsItem item) {
        string title = Regex.Replace(item.Title, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        var embed = new LocalEmbed()
            .WithTitle(Truncate(title, Discord.Limits.Message.Embed.MaxTitleLength))
            .WithUrl(item.Url)
            .WithColor(Color.Orange)
            .WithTimestamp(DateTimeOffset.FromUnixTimeSeconds(item.Date));

        string description = FitDescription(SteamNewsFormatter.Convert(item.Contents, new Uri(item.Url)), item.Url);
        if (description.Length > 0)
            embed.WithDescription(description);

        return new LocalMessage()
            .WithContent("🎮 Nouvelle mise à jour de **Fateful Bullet** sur Steam !")
            .WithEmbeds(embed)
            .WithAllowedMentions(LocalAllowedMentions.None);
    }

    /// <summary>
    /// Cuts patch notes too long for one embed between two lines, keeping the markdown whole,
    /// and ends them with a link to the announcement.
    /// </summary>
    static string FitDescription(string markdown, string url) {
        const string CODE_FENCE = "```";

        if (markdown.Length <= Discord.Limits.Message.Embed.MaxDescriptionLength)
            return markdown;

        string readMore = "\n\n" + HtmlMarkdownFormatter.MarkdownLink("Lire la suite sur Steam", url);
        // Leave room to close a code block cut in two
        int maxLength = Discord.Limits.Message.Embed.MaxDescriptionLength - readMore.Length - ("\n" + CODE_FENCE).Length;

        int cut = markdown.LastIndexOf('\n', maxLength);
        if (cut <= 0)
            cut = char.IsHighSurrogate(markdown[maxLength - 1]) ? maxLength - 1 : maxLength;

        string text = markdown[..cut].TrimEnd();
        if (text.Split(CODE_FENCE).Length % 2 == 0)
            text += "\n" + CODE_FENCE;

        return text + readMore;
    }

    static string Truncate(string value, int maxLength) {
        if (value.Length <= maxLength)
            return value;

        int length = maxLength - 1;
        if (char.IsHighSurrogate(value[length - 1]))
            length--;

        return value[..length] + "…";
    }
}
