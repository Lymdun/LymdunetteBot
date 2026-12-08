using Microsoft.Extensions.Logging;

namespace LymdunetteBot.Services.ModelDetector;

internal sealed record CycleOutcome(
    bool StateChanged,
    IReadOnlyList<ProviderAlertBatch> AlertBatches,
    IReadOnlyDictionary<string, PendingSourceCommit> PendingCommits);

internal sealed record PendingSourceCommit(
    string SourceKey,
    string? NewETag,
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<DetectedModel> AllModels,
    IReadOnlySet<MajorLab> AlertedLabs);

internal sealed class ModelDetectorCoordinator(
    IReadOnlyList<IModelSource> sources,
    ConditionalHttpClient httpClient,
    ILogger logger) {
    const int MAX_CONCURRENT_FETCHES = 4;
    const int MAX_MODELS_PER_PROVIDER_EMBED = 15;
    const int MAX_NEW_MODELS_PER_SOURCE_SANITY_CAP = 40;
    const int REQUIRED_SECONDARY_SOURCES = 2;
    static readonly TimeSpan pendingCorroborationTtl = TimeSpan.FromDays(14);

    internal async Task<CycleOutcome> PollDueSourcesAsync(
        ModelDetectorState state,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken) {
        bool stateChanged = PruneExpiredCorroborations(state, utcNow);

        List<IModelSource> dueSources = sources
            .Where(source => IsSourceDue(source, state, utcNow))
            .ToList();

        if (dueSources.Count == 0) {
            return new CycleOutcome(stateChanged, [], new Dictionary<string, PendingSourceCommit>(StringComparer.Ordinal));
        }

        using var semaphore = new SemaphoreSlim(MAX_CONCURRENT_FETCHES);
        Task<SourcePollOutcome>[] tasks = dueSources
            .Select(source => FetchOneAsync(source, state, semaphore, cancellationToken))
            .ToArray();

        SourcePollOutcome[] pollOutcomes = await Task.WhenAll(tasks);

        // Stage 1: Validate source health, apply baselines, and gather novel models from healthy snapshots.
        var healthyNovelSources = new List<(IModelSource Source, SourceFetchResult Snapshot, List<DetectedModel> NovelModels)>();

        foreach (SourcePollOutcome poll in pollOutcomes) {
            SourceMonitorState sourceState = GetOrCreateSourceState(state, poll.Source.Key);

            if (poll.Error != null) {
                logger.LogWarning(
                    poll.Error,
                    "Model detector source {SourceKey} ({SourceName}) failed; will retry next cycle",
                    poll.Source.Key,
                    poll.Source.DisplayName);
                sourceState.LastCheckedUtc = utcNow;
                stateChanged = true;
                continue;
            }

            SourceFetchResult fetchResult = poll.Result!;
            if (fetchResult.Status == SourceFetchStatus.NotModified) {
                RecordSuccessfulCheck(sourceState, fetchResult.NewETag, utcNow);
                stateChanged = true;
                continue;
            }

            if (fetchResult.Status == SourceFetchStatus.IncompleteSnapshot) {
                logger.LogError(
                    "Model detector source {SourceKey} returned an incomplete snapshot ({Reason}); state and ETag were not advanced",
                    poll.Source.Key,
                    fetchResult.IncompleteReason ?? "unknown reason");
                sourceState.LastCheckedUtc = utcNow;
                stateChanged = true;
                continue;
            }

            if (!sourceState.Initialized) {
                foreach (DetectedModel model in fetchResult.Models) {
                    sourceState.SeenRawIds.Add(model.RawId);
                    state.SeenCanonicalKeys.Add(model.CanonicalKey);
                    state.PendingCorroborations.Remove(model.CanonicalKey);
                }

                sourceState.Initialized = true;
                RecordSuccessfulCheck(sourceState, fetchResult.NewETag, utcNow);
                stateChanged = true;

                logger.LogInformation(
                    "Initialized model source {SourceKey} ({Tier}, {Authority}) with {ModelCount} existing models",
                    poll.Source.Key,
                    poll.Source.Tier,
                    poll.Source.Authority,
                    fetchResult.Models.Count);
                continue;
            }

            List<DetectedModel> unseenFromSource = fetchResult.Models
                .Where(model => !sourceState.SeenRawIds.Contains(model.RawId))
                .ToList();

            if (unseenFromSource.Count == 0) {
                RecordSuccessfulCheck(sourceState, fetchResult.NewETag, utcNow);
                stateChanged = true;
                continue;
            }

            List<DetectedModel> novelCanonical = unseenFromSource
                .Where(model => !state.SeenCanonicalKeys.Contains(model.CanonicalKey))
                .ToList();

            if (novelCanonical.Count > MAX_NEW_MODELS_PER_SOURCE_SANITY_CAP) {
                // Quarantine suspicious bursts without poisoning global SeenCanonicalKeys or advancing ETag.
                logger.LogError(
                    "Quarantined source {SourceKey}: {NovelCount} unseen canonical models exceeded safety cap ({Cap}); state and ETag were not advanced",
                    poll.Source.Key,
                    novelCanonical.Count,
                    MAX_NEW_MODELS_PER_SOURCE_SANITY_CAP);
                sourceState.LastCheckedUtc = utcNow;
                stateChanged = true;
                continue;
            }

            if (novelCanonical.Count == 0) {
                foreach (DetectedModel model in unseenFromSource) {
                    sourceState.SeenRawIds.Add(model.RawId);
                }

                RecordSuccessfulCheck(sourceState, fetchResult.NewETag, utcNow);
                stateChanged = true;
                continue;
            }

            healthyNovelSources.Add((poll.Source, fetchResult, novelCanonical));
        }

        // Stage 2: Aggregate and corroborate candidates across sources (and previously buffered secondary sightings).
        var candidates = new Dictionary<string, CandidateAccumulator>(StringComparer.Ordinal);
        foreach ((IModelSource source, _, List<DetectedModel> novelModels) in healthyNovelSources) {
            foreach (DetectedModel model in novelModels) {
                if (!candidates.TryGetValue(model.CanonicalKey, out CandidateAccumulator? acc)) {
                    acc = new CandidateAccumulator(model, source.Key, source.Authority, source.Tier);
                    if (state.PendingCorroborations.TryGetValue(model.CanonicalKey, out PendingCorroboration? prior)) {
                        acc.MergePendingCorroboration(prior);
                    }

                    candidates[model.CanonicalKey] = acc;
                } else {
                    acc.Merge(model, source.Key, source.Authority, source.Tier);
                }
            }
        }

        var promotedCanonicalKeys = new HashSet<string>(StringComparer.Ordinal);
        var promotedItems = new List<ModelAlertItem>();

        foreach (CandidateAccumulator acc in candidates.Values) {
            if (acc.IsCorroborated()) {
                promotedCanonicalKeys.Add(acc.CanonicalKey);
                promotedItems.Add(acc.ToAlertItem());
            } else {
                // Buffer uncorroborated secondary sighting until a 2nd secondary or 1st-party source confirms it.
                state.PendingCorroborations[acc.CanonicalKey] = acc.ToPendingCorroboration(utcNow);
                stateChanged = true;
            }
        }

        // Stage 3: Sources with alerted models wait for delivery before advancing ETag; secondary-only buffered sources commit now.
        var pendingCommits = new Dictionary<string, PendingSourceCommit>(StringComparer.Ordinal);
        foreach ((IModelSource source, SourceFetchResult snapshot, List<DetectedModel> novelModels) in healthyNovelSources) {
            HashSet<MajorLab> alertedLabs = novelModels
                .Where(model => promotedCanonicalKeys.Contains(model.CanonicalKey))
                .Select(model => model.Lab)
                .ToHashSet();

            if (alertedLabs.Count == 0) {
                SourceMonitorState sourceState = GetOrCreateSourceState(state, source.Key);
                foreach (DetectedModel model in snapshot.Models) {
                    sourceState.SeenRawIds.Add(model.RawId);
                }

                RecordSuccessfulCheck(sourceState, snapshot.NewETag, utcNow);
                stateChanged = true;
            } else {
                pendingCommits[source.Key] = new PendingSourceCommit(
                    source.Key,
                    snapshot.NewETag,
                    utcNow,
                    snapshot.Models,
                    alertedLabs);
            }
        }

        List<ProviderAlertBatch> batches = promotedItems
            .GroupBy(item => item.Lab)
            .OrderBy(group => group.Key)
            .Select(group => {
                List<ModelAlertItem> ordered = group
                    .OrderBy(item => item.DisplayId, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int truncated = Math.Max(0, ordered.Count - MAX_MODELS_PER_PROVIDER_EMBED);
                IReadOnlyList<ModelAlertItem> visible = truncated > 0
                    ? ordered.Take(MAX_MODELS_PER_PROVIDER_EMBED).ToArray()
                    : ordered;

                string[] allKeys = ordered.Select(item => item.CanonicalKey).ToArray();
                return new ProviderAlertBatch(group.Key, visible, truncated, allKeys);
            })
            .ToList();

        return new CycleOutcome(stateChanged, batches, pendingCommits);
    }

    internal static void CommitDeliveredBatch(
        ModelDetectorState state,
        ProviderAlertBatch deliveredBatch,
        IReadOnlyDictionary<string, PendingSourceCommit> pendingCommits) {
        foreach (string canonicalKey in deliveredBatch.AllCanonicalKeys) {
            state.SeenCanonicalKeys.Add(canonicalKey);
            state.PendingCorroborations.Remove(canonicalKey);
        }

        foreach (PendingSourceCommit commit in pendingCommits.Values) {
            SourceMonitorState sourceState = GetOrCreateSourceState(state, commit.SourceKey);
            foreach (DetectedModel model in commit.AllModels) {
                if (model.Lab == deliveredBatch.Lab) {
                    sourceState.SeenRawIds.Add(model.RawId);
                }
            }
        }
    }

    internal static void FinalizeSourceCommits(
        ModelDetectorState state,
        IReadOnlyDictionary<string, PendingSourceCommit> pendingCommits,
        ISet<MajorLab> deliveredLabs) {
        foreach (PendingSourceCommit commit in pendingCommits.Values) {
            if (!commit.AlertedLabs.All(deliveredLabs.Contains)) {
                continue;
            }

            SourceMonitorState sourceState = GetOrCreateSourceState(state, commit.SourceKey);
            foreach (DetectedModel model in commit.AllModels) {
                sourceState.SeenRawIds.Add(model.RawId);
            }

            RecordSuccessfulCheck(sourceState, commit.NewETag, commit.CheckedAtUtc);
        }
    }

    async Task<SourcePollOutcome> FetchOneAsync(
        IModelSource source,
        ModelDetectorState state,
        SemaphoreSlim semaphore,
        CancellationToken cancellationToken) {
        await semaphore.WaitAsync(cancellationToken);
        try {
            SourceMonitorState? sourceState = state.Sources.TryGetValue(source.Key, out SourceMonitorState? existing)
                ? existing
                : null;

            string? etag = sourceState is { Initialized: true } ? sourceState.ETag : null;
            IReadOnlySet<string> knownRawIds = sourceState is { Initialized: true }
                ? sourceState.SeenRawIds
                : emptySet;

            SourceFetchResult result = await source.FetchAsync(httpClient, etag, knownRawIds, cancellationToken);
            return SourcePollOutcome.Success(source, result);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            return SourcePollOutcome.Failure(source, ex);
        } finally {
            semaphore.Release();
        }
    }

    static bool PruneExpiredCorroborations(ModelDetectorState state, DateTimeOffset utcNow) {
        List<string> expired = state.PendingCorroborations
            .Where(kvp => utcNow - kvp.Value.FirstSeenUtc > pendingCorroborationTtl)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (string key in expired) {
            state.PendingCorroborations.Remove(key);
        }

        return expired.Count > 0;
    }

    static void RecordSuccessfulCheck(SourceMonitorState sourceState, string? newETag, DateTimeOffset utcNow) {
        if (!string.IsNullOrWhiteSpace(newETag)) {
            sourceState.ETag = newETag;
        }

        sourceState.LastCheckedUtc = utcNow;
    }

    static bool IsSourceDue(IModelSource source, ModelDetectorState state, DateTimeOffset utcNow) {
        if (!state.Sources.TryGetValue(source.Key, out SourceMonitorState? sourceState) || !sourceState.LastCheckedUtc.HasValue) {
            return true;
        }

        return utcNow - sourceState.LastCheckedUtc.Value >= source.PollInterval;
    }

    static SourceMonitorState GetOrCreateSourceState(ModelDetectorState state, string sourceKey) {
        if (!state.Sources.TryGetValue(sourceKey, out SourceMonitorState? sourceState)) {
            sourceState = new SourceMonitorState();
            state.Sources[sourceKey] = sourceState;
        }

        return sourceState;
    }

    static readonly IReadOnlySet<string> emptySet = new HashSet<string>(StringComparer.Ordinal);

    sealed record SourcePollOutcome(IModelSource Source, SourceFetchResult? Result, Exception? Error) {
        internal static SourcePollOutcome Success(IModelSource source, SourceFetchResult result) =>
            new(source, result, null);

        internal static SourcePollOutcome Failure(IModelSource source, Exception error) =>
            new(source, null, error);
    }

    sealed class CandidateAccumulator {
        DetectedModel _best;
        SourceAuthority _bestAuthority;
        SourceTier _bestTier;
        bool _hasFirstParty;
        DateTimeOffset? _earliestFirstSeenUtc;
        readonly HashSet<string> _secondarySourceKeys = new(StringComparer.Ordinal);
        readonly List<string> _sourceNames = [];
        readonly HashSet<string> _tags = new(StringComparer.OrdinalIgnoreCase);

        internal string CanonicalKey => _best.CanonicalKey;

        internal CandidateAccumulator(
            DetectedModel initial,
            string sourceKey,
            SourceAuthority authority,
            SourceTier tier) {
            _best = initial;
            _bestAuthority = authority;
            _bestTier = tier;
            RecordSource(sourceKey, initial.SourceName, authority);
            AddTags(initial.Tags);
        }

        internal void Merge(
            DetectedModel candidate,
            string sourceKey,
            SourceAuthority authority,
            SourceTier tier) {
            RecordSource(sourceKey, candidate.SourceName, authority);
            AddTags(candidate.Tags);

            // Authority beats tier/metadata: official docs & SDKs win the URL over OpenRouter/LiteLLM.
            bool betterAuthority = authority < _bestAuthority;
            bool sameAuthorityBetterTier = authority == _bestAuthority && tier < _bestTier;
            bool sameAuthoritySameTierBetterUrl = authority == _bestAuthority
                && tier == _bestTier
                && string.IsNullOrWhiteSpace(_best.Url)
                && !string.IsNullOrWhiteSpace(candidate.Url);

            if (betterAuthority || sameAuthorityBetterTier || sameAuthoritySameTierBetterUrl) {
                _best = candidate;
                _bestAuthority = authority;
                _bestTier = tier;
            }
        }

        internal void MergePendingCorroboration(PendingCorroboration prior) {
            _earliestFirstSeenUtc = prior.FirstSeenUtc;
            foreach (string key in prior.SourceKeys) {
                _secondarySourceKeys.Add(key);
            }

            foreach (string name in prior.SourceNames) {
                if (!_sourceNames.Contains(name, StringComparer.Ordinal)) {
                    _sourceNames.Add(name);
                }
            }

            foreach (string tag in prior.Tags) {
                _tags.Add(tag);
            }

            if (_bestAuthority == SourceAuthority.Secondary
                && (prior.BestTier < _bestTier || (string.IsNullOrWhiteSpace(_best.Url) && !string.IsNullOrWhiteSpace(prior.Url)))) {
                _best = _best with {
                    DisplayId = string.IsNullOrWhiteSpace(prior.DisplayId) ? _best.DisplayId : prior.DisplayId,
                    Url = prior.Url ?? _best.Url
                };
                _bestTier = prior.BestTier;
            }
        }

        internal bool IsCorroborated() {
            // First-party sources and OpenRouter stealth/cloaked models fire immediately;
            // secondary catalogs require 2 independent secondary sources or 1 first-party source.
            return _hasFirstParty
                || _best.Lab == MajorLab.Stealth
                || _secondarySourceKeys.Count >= REQUIRED_SECONDARY_SOURCES;
        }

        internal ModelAlertItem ToAlertItem() {
            return new ModelAlertItem(
                _best.Lab,
                _best.CanonicalKey,
                _best.DisplayId,
                _best.Url,
                _tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToArray(),
                _sourceNames.OrderBy(n => n, StringComparer.Ordinal).ToArray());
        }

        internal PendingCorroboration ToPendingCorroboration(DateTimeOffset utcNow) {
            return new PendingCorroboration {
                Lab = _best.Lab,
                DisplayId = _best.DisplayId,
                Url = _best.Url,
                BestTier = _bestTier,
                FirstSeenUtc = _earliestFirstSeenUtc ?? utcNow,
                SourceKeys = new HashSet<string>(_secondarySourceKeys, StringComparer.Ordinal),
                SourceNames = [.. _sourceNames],
                Tags = new HashSet<string>(_tags, StringComparer.OrdinalIgnoreCase)
            };
        }

        void RecordSource(string sourceKey, string sourceName, SourceAuthority authority) {
            if (authority == SourceAuthority.FirstParty) {
                _hasFirstParty = true;
            } else {
                _secondarySourceKeys.Add(sourceKey);
            }

            if (!_sourceNames.Contains(sourceName, StringComparer.Ordinal)) {
                _sourceNames.Add(sourceName);
            }
        }

        void AddTags(IReadOnlyList<string>? tags) {
            if (tags == null) {
                return;
            }

            foreach (string tag in tags) {
                if (!string.IsNullOrWhiteSpace(tag)) {
                    _tags.Add(tag.Trim());
                }
            }
        }
    }
}
