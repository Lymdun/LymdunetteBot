using LymdunetteBot.Services;
using LymdunetteBot.Services.ModelDetector;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LymdunetteBot.Tests;

public sealed class ModelDetectorCoordinatorTests {
    static readonly DateTimeOffset baseTime = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FirstPoll_EstablishesSilentBaselineAcrossFirstPartyAndSecondary() {
        var firstParty = new FakeSource(
            "openai-sdk", "OpenAI SDK", SourceTier.TierB, SourceAuthority.FirstParty,
            [MakeModel(MajorLab.OpenAI, "gpt-6", "gpt-6", "OpenAI SDK", "https://github.com/openai")]);
        var secondary = new FakeSource(
            "openrouter", "OpenRouter", SourceTier.TierA, SourceAuthority.Secondary,
            [MakeModel(MajorLab.Google, "google/gemini-4", "gemini-4", "OpenRouter", "https://openrouter.ai/google/gemini-4")]);

        ModelDetectorCoordinator coordinator = CreateCoordinator(firstParty, secondary);
        var state = new ModelDetectorState();

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        Assert.True(outcome.StateChanged);
        Assert.Empty(outcome.AlertBatches);
        Assert.True(state.Sources["openai-sdk"].Initialized);
        Assert.True(state.Sources["openrouter"].Initialized);
        Assert.Contains("openai:gpt-6", state.SeenCanonicalKeys);
        Assert.Contains("google:gemini-4", state.SeenCanonicalKeys);
    }

    [Fact]
    public async Task SecondarySoloDiscovery_DoesNotAlertUntilCorroboratedBySecondSecondaryOrFirstParty() {
        var openRouter = new FakeSource(
            "openrouter", "OpenRouter", SourceTier.TierA, SourceAuthority.Secondary,
            [MakeModel(MajorLab.Google, "google/gemini-3", "gemini-3", "OpenRouter", "https://openrouter.ai/google/gemini-3")]);
        var modelsDev = new FakeSource(
            "models-dev", "Models.dev", SourceTier.TierD, SourceAuthority.Secondary,
            [MakeModel(MajorLab.Google, "google/gemini-3", "gemini-3", "Models.dev", "https://models.dev/")]);

        ModelDetectorCoordinator coordinator = CreateCoordinator(openRouter, modelsDev);
        var state = new ModelDetectorState();

        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        // Only OpenRouter sees a new model at +5m -> buffered in PendingCorroborations, no alert yet.
        openRouter.Models.Add(MakeModel(
            MajorLab.Google, "google/gemini-4-pro", "gemini-4-pro", "OpenRouter",
            "https://openrouter.ai/google/gemini-4-pro", ["1M ctx"]));
        openRouter.ETag = "or-v2";

        CycleOutcome second = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(5), CancellationToken.None);

        Assert.Empty(second.AlertBatches);
        Assert.Single(state.PendingCorroborations);
        Assert.True(state.PendingCorroborations.ContainsKey("google:gemini-4-pro"));
        Assert.Equal("or-v2", state.Sources["openrouter"].ETag);

        // Models.dev sees the same model at +15m -> 2nd independent secondary source corroborates and alerts!
        modelsDev.Models.Add(MakeModel(
            MajorLab.Google, "google/gemini-4-pro", "gemini-4-pro", "Models.dev",
            "https://models.dev/", ["image"]));
        modelsDev.ETag = "md-v2";

        CycleOutcome third = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(15), CancellationToken.None);

        Assert.Single(third.AlertBatches);
        ModelAlertItem item = Assert.Single(third.AlertBatches[0].Models);
        Assert.Equal("gemini-4-pro", item.DisplayId);
        Assert.Equal("https://openrouter.ai/google/gemini-4-pro", item.Url);
        Assert.Equal(["Models.dev", "OpenRouter"], item.SourceNames);
        Assert.Contains("1M ctx", item.Tags);
        Assert.Contains("image", item.Tags);

        // Committing delivery clears PendingCorroborations and records canonical key.
        ModelDetectorCoordinator.CommitDeliveredBatch(state, third.AlertBatches[0], third.PendingCommits);
        ModelDetectorCoordinator.FinalizeSourceCommits(state, third.PendingCommits, new HashSet<MajorLab> { MajorLab.Google });
        Assert.Empty(state.PendingCorroborations);
        Assert.Contains("google:gemini-4-pro", state.SeenCanonicalKeys);
    }

    [Fact]
    public async Task FirstPartySource_AlertsSoloAndWinsUrlOverSecondaryTierA() {
        var openRouter = new FakeSource(
            "openrouter", "OpenRouter", SourceTier.TierA, SourceAuthority.Secondary,
            [MakeModel(MajorLab.Anthropic, "anthropic/claude-4", "claude-4", "OpenRouter", "https://openrouter.ai/anthropic/claude-4")]);
        var anthropicDocs = new FakeSource(
            "anthropic-docs", "Anthropic Docs", SourceTier.TierC, SourceAuthority.FirstParty,
            [MakeModel(MajorLab.Anthropic, "claude-4", "claude-4", "Anthropic Docs", "https://platform.claude.com/docs/models")]);

        ModelDetectorCoordinator coordinator = CreateCoordinator(openRouter, anthropicDocs);
        var state = new ModelDetectorState();
        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        // Both detect claude-sonnet-4.6 / claude-sonnet-4-6 in the same cycle.
        openRouter.Models.Add(MakeModel(
            MajorLab.Anthropic, "anthropic/claude-sonnet-4.6", "claude-sonnet-4.6", "OpenRouter",
            "https://openrouter.ai/anthropic/claude-sonnet-4.6", ["200k ctx"]));
        anthropicDocs.Models.Add(MakeModel(
            MajorLab.Anthropic, "claude-sonnet-4-6", "claude-sonnet-4-6", "Anthropic Docs",
            "https://platform.claude.com/docs/models", ["official-docs"]));

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(15), CancellationToken.None);

        ProviderAlertBatch batch = Assert.Single(outcome.AlertBatches);
        ModelAlertItem alert = Assert.Single(batch.Models);
        Assert.Equal("https://platform.claude.com/docs/models", alert.Url);
        Assert.Equal("claude-sonnet-4-6", alert.DisplayId);
        Assert.Equal(["Anthropic Docs", "OpenRouter"], alert.SourceNames);
        Assert.Contains("200k ctx", alert.Tags);
    }

    [Fact]
    public async Task OpenRouterStealthModel_AlertsSoloWithoutCorroboration() {
        var openRouter = new FakeSource(
            "openrouter", "OpenRouter", SourceTier.TierA, SourceAuthority.Secondary,
            [MakeModel(MajorLab.Google, "google/gemini-3", "gemini-3", "OpenRouter", "https://openrouter.ai/google/gemini-3")]);

        ModelDetectorCoordinator coordinator = CreateCoordinator(openRouter);
        var state = new ModelDetectorState();
        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        openRouter.Models.Add(MakeModel(
            MajorLab.Stealth, "openrouter/quasar-alpha", "quasar-alpha", "OpenRouter",
            "https://openrouter.ai/openrouter/quasar-alpha", ["stealth"]));

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(5), CancellationToken.None);

        ProviderAlertBatch batch = Assert.Single(outcome.AlertBatches);
        Assert.Equal(MajorLab.Stealth, batch.Lab);
        Assert.Equal("quasar-alpha", Assert.Single(batch.Models).DisplayId);
    }

    [Fact]
    public async Task PartialDeliveryFailure_CommitsSucceededLabOnlyAndHoldsBackETag() {
        var multiLabSource = new FakeSource(
            "first-party-multi", "First Party", SourceTier.TierB, SourceAuthority.FirstParty,
            [MakeModel(MajorLab.Google, "gemini-3", "gemini-3", "First Party", "https://ai.google.dev")],
            etag: "v1");

        ModelDetectorCoordinator coordinator = CreateCoordinator(multiLabSource);
        var state = new ModelDetectorState();
        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        // Two different labs appear in one snapshot with new ETag "v2".
        multiLabSource.Models.Add(MakeModel(MajorLab.Google, "gemini-4", "gemini-4", "First Party", "https://ai.google.dev"));
        multiLabSource.Models.Add(MakeModel(MajorLab.OpenAI, "gpt-7", "gpt-7", "First Party", "https://developers.openai.com"));
        multiLabSource.ETag = "v2";

        CycleOutcome second = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(5), CancellationToken.None);
        Assert.Equal(2, second.AlertBatches.Count);

        // Simulate Google embed succeeding, OpenAI embed failing.
        ProviderAlertBatch googleBatch = second.AlertBatches.Single(b => b.Lab == MajorLab.Google);
        ModelDetectorCoordinator.CommitDeliveredBatch(state, googleBatch, second.PendingCommits);
        ModelDetectorCoordinator.FinalizeSourceCommits(state, second.PendingCommits, new HashSet<MajorLab> { MajorLab.Google });

        Assert.Contains("google:gemini-4", state.SeenCanonicalKeys);
        Assert.DoesNotContain("openai:gpt-7", state.SeenCanonicalKeys);
        // ETag MUST remain "v1" so next poll re-fetches and retries OpenAI!
        Assert.Equal("v1", state.Sources["first-party-multi"].ETag);

        // Next poll: only OpenAI should alert (Google already committed).
        CycleOutcome retry = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(10), CancellationToken.None);
        ProviderAlertBatch openAiBatch = Assert.Single(retry.AlertBatches);
        Assert.Equal(MajorLab.OpenAI, openAiBatch.Lab);

        ModelDetectorCoordinator.CommitDeliveredBatch(state, openAiBatch, retry.PendingCommits);
        ModelDetectorCoordinator.FinalizeSourceCommits(state, retry.PendingCommits, new HashSet<MajorLab> { MajorLab.OpenAI });

        Assert.Contains("openai:gpt-7", state.SeenCanonicalKeys);
        Assert.Equal("v2", state.Sources["first-party-multi"].ETag);
    }

    [Fact]
    public async Task ProviderBatchOver15Models_TruncatesVisibleListButCommitsAllCanonicalKeys() {
        var source = new FakeSource(
            "google-docs", "Google Docs", SourceTier.TierC, SourceAuthority.FirstParty,
            [MakeModel(MajorLab.Google, "gemini-base", "gemini-base", "Google Docs", "https://ai.google.dev")]);

        ModelDetectorCoordinator coordinator = CreateCoordinator(source);
        var state = new ModelDetectorState();
        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        for (int i = 1; i <= 18; i++) {
            source.Models.Add(MakeModel(MajorLab.Google, $"gemini-new-{i:D2}", $"gemini-new-{i:D2}", "Google Docs", "https://ai.google.dev"));
        }

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(10), CancellationToken.None);

        ProviderAlertBatch batch = Assert.Single(outcome.AlertBatches);
        Assert.Equal(15, batch.Models.Count);
        Assert.Equal(3, batch.TruncatedCount);
        Assert.Equal(18, batch.AllCanonicalKeys.Count);

        var message = ModelDetectorNotificationService.CreateProviderAlertMessage(batch);
        Assert.Single(message.Embeds.Value);
        Assert.Contains("and 3 more", message.Embeds.Value[0].Description.Value);

        ModelDetectorCoordinator.CommitDeliveredBatch(state, batch, outcome.PendingCommits);
        Assert.Contains("google:gemini-new-18", state.SeenCanonicalKeys);
    }

    [Fact]
    public async Task SanityCapExceeded_QuarantinesSnapshotWithoutPoisoningStateOrAdvancingETag() {
        var buggySource = new FakeSource(
            "buggy-docs", "Buggy Docs", SourceTier.TierC, SourceAuthority.FirstParty,
            [MakeModel(MajorLab.Google, "gemini-3", "gemini-3", "Buggy Docs", "https://ai.google.dev")],
            etag: "good-etag");

        ModelDetectorCoordinator coordinator = CreateCoordinator(buggySource);
        var state = new ModelDetectorState();
        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        // Parser breaks and returns 45 bogus models (including one that might later be real).
        for (int i = 1; i <= 45; i++) {
            buggySource.Models.Add(MakeModel(MajorLab.Google, $"gemini-bogus-{i}", $"gemini-bogus-{i}", "Buggy Docs", "https://ai.google.dev"));
        }

        buggySource.ETag = "bad-etag";

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(10), CancellationToken.None);

        Assert.Empty(outcome.AlertBatches);
        Assert.Equal("good-etag", state.Sources["buggy-docs"].ETag);
        Assert.DoesNotContain("google:gemini-bogus-1", state.SeenCanonicalKeys);
        Assert.DoesNotContain("gemini-bogus-1", state.Sources["buggy-docs"].SeenRawIds);
        Assert.Empty(state.PendingCorroborations);
    }

    [Fact]
    public async Task IncompleteSnapshot_DoesNotAdvanceStateOrETag() {
        var source = new FakeSource(
            "hf-zai-org", "HF zai-org", SourceTier.TierA, SourceAuthority.FirstParty,
            [MakeModel(MajorLab.Zai, "zai-org/GLM-5", "GLM-5", "HF zai-org", "https://huggingface.co/zai-org/GLM-5")],
            etag: "hf-v1");

        ModelDetectorCoordinator coordinator = CreateCoordinator(source);
        var state = new ModelDetectorState();
        await coordinator.PollDueSourcesAsync(state, baseTime, CancellationToken.None);

        source.NextResultOverride = SourceFetchResult.Incomplete("pagination cap reached");

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime.AddMinutes(5), CancellationToken.None);

        Assert.Empty(outcome.AlertBatches);
        Assert.Equal("hf-v1", state.Sources["hf-zai-org"].ETag);
        Assert.Equal(baseTime.AddMinutes(5), state.Sources["hf-zai-org"].LastCheckedUtc);
    }

    [Fact]
    public async Task StateStore_RoundTripsAndThrowsOnCorruptState() {
        string path = Path.Combine(Path.GetTempPath(), $"model-detector-test-{Guid.NewGuid():N}.json");
        try {
            var store = new ModelDetectorStateStore(path);
            var original = new ModelDetectorState {
                SeenCanonicalKeys = new HashSet<string>(["google:gemini-4-neon"], StringComparer.Ordinal),
                Sources = new Dictionary<string, SourceMonitorState>(StringComparer.Ordinal) {
                    ["openrouter"] = new() {
                        Initialized = true,
                        ETag = "\"abc\"",
                        LastCheckedUtc = baseTime,
                        SeenRawIds = new HashSet<string>(["google/gemini-4-neon"], StringComparer.Ordinal)
                    }
                },
                PendingCorroborations = new Dictionary<string, PendingCorroboration>(StringComparer.Ordinal) {
                    ["openai:gpt-7"] = new() {
                        Lab = MajorLab.OpenAI,
                        DisplayId = "gpt-7",
                        Url = "https://openrouter.ai/openai/gpt-7",
                        BestTier = SourceTier.TierA,
                        FirstSeenUtc = baseTime,
                        SourceKeys = new HashSet<string>(["openrouter"], StringComparer.Ordinal),
                        SourceNames = ["OpenRouter"],
                        Tags = new HashSet<string>(["200k ctx"], StringComparer.OrdinalIgnoreCase)
                    }
                }
            };

            await store.SaveAsync(original, CancellationToken.None);
            ModelDetectorState reloaded = await store.LoadAsync(CancellationToken.None);

            Assert.Contains("google:gemini-4-neon", reloaded.SeenCanonicalKeys);
            Assert.Equal("\"abc\"", reloaded.Sources["openrouter"].ETag);
            Assert.True(reloaded.PendingCorroborations.ContainsKey("openai:gpt-7"));

            await File.WriteAllTextAsync(path, "{ not valid json");
            await Assert.ThrowsAnyAsync<Exception>(() => store.LoadAsync(CancellationToken.None));
        } finally {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task ExpiredPendingCorroborations_ArePruned() {
        var source = new FakeSource(
            "openrouter", "OpenRouter", SourceTier.TierA, SourceAuthority.Secondary,
            [MakeModel(MajorLab.Google, "google/gemini-3", "gemini-3", "OpenRouter", "https://openrouter.ai/google/gemini-3")]);

        ModelDetectorCoordinator coordinator = CreateCoordinator(source);
        var state = new ModelDetectorState {
            Sources = new Dictionary<string, SourceMonitorState>(StringComparer.Ordinal) {
                ["openrouter"] = new() {
                    Initialized = true,
                    LastCheckedUtc = baseTime.AddDays(15),
                    SeenRawIds = new HashSet<string>(["google/gemini-3"], StringComparer.Ordinal)
                }
            },
            PendingCorroborations = new Dictionary<string, PendingCorroboration>(StringComparer.Ordinal) {
                ["google:stale-model"] = new() {
                    Lab = MajorLab.Google,
                    DisplayId = "stale-model",
                    FirstSeenUtc = baseTime,
                    SourceKeys = new HashSet<string>(["openrouter"], StringComparer.Ordinal),
                    SourceNames = ["OpenRouter"]
                }
            }
        };

        CycleOutcome outcome = await coordinator.PollDueSourcesAsync(state, baseTime.AddDays(15), CancellationToken.None);

        Assert.True(outcome.StateChanged);
        Assert.Empty(state.PendingCorroborations);
    }

    static ModelDetectorCoordinator CreateCoordinator(params IModelSource[] sources) {
        var httpClient = new HttpClient();
        return new ModelDetectorCoordinator(sources, new ConditionalHttpClient(httpClient), NullLogger.Instance);
    }

    static DetectedModel MakeModel(
        MajorLab lab,
        string rawId,
        string displaySlug,
        string sourceName,
        string? url = null,
        IReadOnlyList<string>? tags = null) {
        return ModelNormalizer.TryCreate(lab, rawId, displaySlug, sourceName, url, tags)!;
    }

    sealed class FakeSource(
        string key,
        string displayName,
        SourceTier tier,
        SourceAuthority authority,
        List<DetectedModel> models,
        string? etag = null) : IModelSource {
        public string Key => key;
        public string DisplayName => displayName;
        public SourceTier Tier => tier;
        public SourceAuthority Authority => authority;
        public TimeSpan PollInterval => TimeSpan.FromMinutes(5);
        public List<DetectedModel> Models { get; } = models;
        public string? ETag { get; set; } = etag;
        public SourceFetchResult? NextResultOverride { get; set; }

        public Task<SourceFetchResult> FetchAsync(
            ConditionalHttpClient httpClient,
            string? requestEtag,
            IReadOnlySet<string> knownRawIds,
            CancellationToken cancellationToken) {
            if (NextResultOverride != null) {
                SourceFetchResult result = NextResultOverride;
                NextResultOverride = null;
                return Task.FromResult(result);
            }

            if (requestEtag != null && requestEtag == ETag) {
                return Task.FromResult(SourceFetchResult.Unchanged(ETag));
            }

            return Task.FromResult(SourceFetchResult.Complete(Models.ToList(), ETag));
        }
    }
}
