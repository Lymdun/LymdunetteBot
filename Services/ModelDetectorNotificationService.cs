using System.Text;
using Disqord;
using Disqord.Bot.Hosting;
using Disqord.Rest;
using LymdunetteBot.Services.ModelDetector;
using LymdunetteBot.Services.ModelDetector.Sources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LymdunetteBot.Services;

public class ModelDetectorNotificationService(IConfiguration configuration) : DiscordBotService {
    const ulong DEFAULT_CHANNEL_ID = 1495814979138617535;
    static readonly TimeSpan tickInterval = TimeSpan.FromMinutes(1);
    static readonly string defaultStatePath = Path.Combine(
        AppContext.BaseDirectory,
        "data",
        "model-detector-state.json");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await Bot.WaitUntilReadyAsync(stoppingToken);

            ulong channelId = ResolveChannelId();
            string statePath = configuration["MODEL_DETECTOR_STATE_PATH"] ?? defaultStatePath;
            var stateStore = new ModelDetectorStateStore(statePath);

            using HttpClient rawHttpClient = CreateHttpClient();
            var conditionalHttp = new ConditionalHttpClient(rawHttpClient);
            IReadOnlyList<IModelSource> sources = CreateDefaultSources();
            var coordinator = new ModelDetectorCoordinator(sources, conditionalHttp, Logger);

            ModelDetectorState state = await LoadStateSafelyAsync(stateStore, stoppingToken);

            Logger.LogInformation(
                "Watching {SourceCount} AI model sources across Tiers A-D for channel {ChannelId}; state: {StatePath}",
                sources.Count,
                channelId,
                stateStore.StatePath);

            while (!stoppingToken.IsCancellationRequested) {
                try {
                    await RunCycleAsync(coordinator, stateStore, state, channelId, stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    Logger.LogError(ex, "Model detector poll cycle failed; retrying");
                }

                await Task.Delay(tickInterval, stoppingToken);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Normal host shutdown.
        } finally {
            Logger.LogInformation("ModelDetectorNotificationService has stopped");
        }
    }

    async Task RunCycleAsync(
        ModelDetectorCoordinator coordinator,
        ModelDetectorStateStore stateStore,
        ModelDetectorState state,
        ulong channelId,
        CancellationToken stoppingToken) {
        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, DateTimeOffset.UtcNow, stoppingToken);
        bool stateChanged = outcome.StateChanged;
        var deliveredLabs = new HashSet<MajorLab>();

        foreach (ProviderAlertBatch batch in outcome.AlertBatches) {
            try {
                LocalMessage message = CreateProviderAlertMessage(batch);
                await Bot.SendMessageAsync(channelId, message, cancellationToken: stoppingToken);

                ModelDetectorCoordinator.CommitDeliveredBatch(state, batch, outcome.PendingCommits);
                deliveredLabs.Add(batch.Lab);
                stateChanged = true;

                Logger.LogInformation(
                    "Posted new {Lab} model alert ({ModelCount} models: {Models})",
                    ModelNormalizer.GetLabDisplayName(batch.Lab),
                    batch.Models.Count + batch.TruncatedCount,
                    string.Join(", ", batch.Models.Select(m => m.DisplayId)));
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                Logger.LogError(
                    ex,
                    "Failed to post {Lab} model alert; remaining models for this lab will be retried",
                    ModelNormalizer.GetLabDisplayName(batch.Lab));
            }
        }

        if (outcome.PendingCommits.Count > 0) {
            ModelDetectorCoordinator.FinalizeSourceCommits(state, outcome.PendingCommits, deliveredLabs);
            stateChanged = true;
        }

        if (stateChanged) {
            await stateStore.SaveAsync(state, stoppingToken);
        }
    }

    internal static IReadOnlyList<IModelSource> CreateDefaultSources() {
        var list = new List<IModelSource> {
            // Tier A — Structured zero-key JSON APIs (5 min)
            new OpenRouterSource(),
            new FalAiSource()
        };

        list.AddRange(HuggingFaceOrgSource.CreateDefaultSources());

        // Tier B — First-party SDK enum files on GitHub (5 min, ETag)
        list.AddRange(GitHubSdkEnumSource.CreateDefaultSources());

        // Tier C — First-party public docs & web assets (10 min, ETag where supported)
        list.AddRange(OfficialDocsAndWebSource.CreateDefaultSources());

        // Tier D — Broad canonical fallback catalogs (15 min, ETag)
        list.Add(new ModelsDevSource());
        list.Add(new LiteLlmCatalogSource());

        return list;
    }

    internal static LocalMessage CreateProviderAlertMessage(ProviderAlertBatch batch) {
        string labName = ModelNormalizer.GetLabDisplayName(batch.Lab);
        var description = new StringBuilder();

        foreach (ModelAlertItem model in batch.Models) {
            string idText = $"`{EscapeInlineCode(model.DisplayId)}`";
            string line = !string.IsNullOrWhiteSpace(model.Url)
                ? $"• [{idText}]({model.Url})"
                : $"• {idText}";

            string[] visibleTags = model.Tags
                .Where(tag => tag is not "official-docs" and not "sdk" and not "web")
                .Take(3)
                .ToArray();

            if (visibleTags.Length > 0) {
                line += $" — {string.Join(", ", visibleTags)}";
            }

            if (description.Length + line.Length + 2 > 3_800) {
                break;
            }

            if (description.Length > 0) {
                description.AppendLine();
            }

            description.Append(line);
        }

        if (batch.TruncatedCount > 0) {
            description.AppendLine();
            description.Append($"*…and {batch.TruncatedCount} more*");
        }

        string[] sources = batch.Models
            .SelectMany(model => model.SourceNames)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        string footerText = sources.Length > 0
            ? $"Spotted via {string.Join(", ", sources)}"
            : "Model Detector";

        var embed = new LocalEmbed()
            .WithTitle($"🆕 {labName} Models")
            .WithDescription(description.ToString())
            .WithColor(ModelNormalizer.GetLabColor(batch.Lab))
            .WithFooter(footerText)
            .WithTimestamp(DateTimeOffset.UtcNow);

        return new LocalMessage()
            .WithEmbeds(embed)
            .WithAllowedMentions(LocalAllowedMentions.None);
    }

    async Task<ModelDetectorState> LoadStateSafelyAsync(
        ModelDetectorStateStore stateStore,
        CancellationToken cancellationToken) {
        try {
            return await stateStore.LoadAsync(cancellationToken);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            Logger.LogError(
                ex,
                "Could not read model detector state from {StatePath}; establishing fresh baselines",
                stateStore.StatePath);
            return new ModelDetectorState();
        }
    }

    ulong ResolveChannelId() {
        string? configured = configuration["MODEL_DETECTOR_CHANNEL_ID"];
        return ulong.TryParse(configured, out ulong parsed) && parsed != 0
            ? parsed
            : DEFAULT_CHANNEL_ID;
    }

    static HttpClient CreateHttpClient() {
        var client = new HttpClient {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "LymdunetteBot/1.0 (+https://github.com/Zerotistic/LymdunetteBot)");
        return client;
    }

    static string EscapeInlineCode(string value) => value.Replace("`", "'", StringComparison.Ordinal);
}
