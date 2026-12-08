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
    IReadOnlyList<DetectedModel> AllModels);

internal sealed class ModelDetectorCoordinator(
    IReadOnlyList<IModelSource> sources,
    ConditionalHttpClient httpClient,
    ILogger logger) {
    const int MAX_CONCURRENT_FETCHES = 4;
    const int MAX_MODELS_PER_PROVIDER_EMBED = 15;
    const int MAX_NEW_MODELS_PER_SOURCE_SANITY_CAP = 40;

    internal async Task<CycleOutcome> PollDueSourcesAsync(
        ModelDetectorState state,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken) {
        List<IModelSource> dueSources = sources
            .Where(source => IsSourceDue(source, state, utcNow))
            .ToList();

        if (dueSources.Count == 0) {
            return new CycleOutcome(false, [], new Dictionary<string, PendingSourceCommit>(StringComparer.Ordinal));
        }

        using var semaphore = new SemaphoreSlim(MAX_CONCURRENT_FETCHES);
        Task<(IModelSource Source, SourceFetchResult? Result, Exception? Error)>[] tasks = dueSources
            .Select(source => FetchOneAsync(source, state, semaphore, cancellationToken))
            .ToArray();

        (IModelSource Source, SourceFetchResult? Result, Exception? Error)[] results = await Task.WhenAll(tasks);

        bool stateChanged = false;
        var newlyDiscoveredByCanonical = new Dictionary<string, CandidateAccumulator>(StringComparer.Ordinal);
        var pendingCommits = new Dictionary<string, PendingSourceCommit>(StringComparer.Ordinal);

        foreach ((IModelSource source, SourceFetchResult? fetchResult, Exception? error) in results) {
            SourceMonitorState sourceState = GetOrCreateSourceState(state, source.Key);

            if (error != null) {
                logger.LogWarning(error, "Model detector source {SourceKey} ({SourceName}) failed; will retry next cycle",
                    source.Key,
                    source.DisplayName);
                sourceState.LastCheckedUtc = utcNow;
                stateChanged = true;
                continue;
            }

            if (fetchResult == null || fetchResult.NotModified) {
                sourceState.LastCheckedUtc = utcNow;
                sourceState.LastSuccessUtc = utcNow;
                if (fetchResult?.NewETag != null && sourceState.ETag != fetchResult.NewETag) {
                    sourceState.ETag = fetchResult.NewETag;
                }

                stateChanged = true;
                continue;
            }

            if (!sourceState.Initialized) {
                // Silent baseline on first successful poll for this source.
                foreach (DetectedModel model in fetchResult.Models) {
                    sourceState.SeenRawIds.Add(model.RawId);
                    state.SeenCanonicalKeys.Add(model.CanonicalKey);
                }

                sourceState.Initialized = true;
                sourceState.ETag = fetchResult.NewETag;
                sourceState.LastCheckedUtc = utcNow;
                sourceState.LastSuccessUtc = utcNow;
                stateChanged = true;

                logger.LogInformation(
                    "Initialized model source {SourceKey} ({Tier}) with {ModelCount} existing models",
                    source.Key,
                    source.Tier,
                    fetchResult.Models.Count);
                continue;
            }

            List<DetectedModel> unseenFromSource = fetchResult.Models
                .Where(model => !sourceState.SeenRawIds.Contains(model.RawId))
                .ToList();

            if (unseenFromSource.Count == 0) {
                sourceState.ETag = fetchResult.NewETag;
                sourceState.LastCheckedUtc = utcNow;
                sourceState.LastSuccessUtc = utcNow;
                stateChanged = true;
                continue;
            }

            // Guard against a site restructuring its HTML/docs and dumping dozens of already-known or bogus strings.
            List<DetectedModel> novelCanonical = unseenFromSource
                .Where(model => !state.SeenCanonicalKeys.Contains(model.CanonicalKey))
                .ToList();

            if (novelCanonical.Count > MAX_NEW_MODELS_PER_SOURCE_SANITY_CAP) {
                logger.LogWarning(
                    "Source {SourceKey} returned {NovelCount} unseen canonical models in a single poll (exceeds safety cap {Cap}); re-baselining silently to avoid channel flood",
                    source.Key,
                    novelCanonical.Count,
                    MAX_NEW_MODELS_PER_SOURCE_SANITY_CAP);

                foreach (DetectedModel model in fetchResult.Models) {
                    sourceState.SeenRawIds.Add(model.RawId);
                    state.SeenCanonicalKeys.Add(model.CanonicalKey);
                }

                sourceState.ETag = fetchResult.NewETag;
                sourceState.LastCheckedUtc = utcNow;
                sourceState.LastSuccessUtc = utcNow;
                stateChanged = true;
                continue;
            }

            if (novelCanonical.Count == 0) {
                // Every unseen raw ID was already spotted via an earlier/faster source; record silently.
                foreach (DetectedModel model in unseenFromSource) {
                    sourceState.SeenRawIds.Add(model.RawId);
                }

                sourceState.ETag = fetchResult.NewETag;
                sourceState.LastCheckedUtc = utcNow;
                sourceState.LastSuccessUtc = utcNow;
                stateChanged = true;
                continue;
            }

            pendingCommits[source.Key] = new PendingSourceCommit(
                source.Key,
                fetchResult.NewETag,
                utcNow,
                fetchResult.Models);

            foreach (DetectedModel model in novelCanonical) {
                if (!newlyDiscoveredByCanonical.TryGetValue(model.CanonicalKey, out CandidateAccumulator? acc)) {
                    acc = new CandidateAccumulator(model, source.Tier);
                    newlyDiscoveredByCanonical[model.CanonicalKey] = acc;
                } else {
                    acc.Merge(model, source.Tier);
                }
            }
        }

        List<ProviderAlertBatch> batches = newlyDiscoveredByCanonical.Values
            .Select(acc => acc.ToAlertItem())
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

                return new ProviderAlertBatch(group.Key, visible, truncated);
            })
            .ToList();

        return new CycleOutcome(stateChanged, batches, pendingCommits);
    }

    internal static void CommitDeliveredBatch(
        ModelDetectorState state,
        ProviderAlertBatch deliveredBatch,
        IReadOnlyDictionary<string, PendingSourceCommit> pendingCommits) {
        foreach (ModelAlertItem model in deliveredBatch.Models) {
            state.SeenCanonicalKeys.Add(model.CanonicalKey);
        }

        foreach (PendingSourceCommit commit in pendingCommits.Values) {
            SourceMonitorState sourceState = GetOrCreateSourceState(state, commit.SourceKey);
            foreach (DetectedModel model in commit.AllModels) {
                if (model.Lab == deliveredBatch.Lab) {
                    sourceState.SeenRawIds.Add(model.RawId);
                    state.SeenCanonicalKeys.Add(model.CanonicalKey);
                }
            }
        }
    }

    internal static void FinalizeSourceCommits(
        ModelDetectorState state,
        IReadOnlyDictionary<string, PendingSourceCommit> pendingCommits,
        ISet<MajorLab> deliveredLabs) {
        foreach (PendingSourceCommit commit in pendingCommits.Values) {
            // Only advance ETag if every newly discovered lab from this source was delivered cleanly.
            bool allDelivered = commit.AllModels.All(model =>
                state.SeenCanonicalKeys.Contains(model.CanonicalKey) || deliveredLabs.Contains(model.Lab));

            if (!allDelivered) {
                continue;
            }

            SourceMonitorState sourceState = GetOrCreateSourceState(state, commit.SourceKey);
            foreach (DetectedModel model in commit.AllModels) {
                sourceState.SeenRawIds.Add(model.RawId);
            }

            sourceState.ETag = commit.NewETag;
            sourceState.LastCheckedUtc = commit.CheckedAtUtc;
            sourceState.LastSuccessUtc = commit.CheckedAtUtc;
        }
    }

    async Task<(IModelSource Source, SourceFetchResult? Result, Exception? Error)> FetchOneAsync(
        IModelSource source,
        ModelDetectorState state,
        SemaphoreSlim semaphore,
        CancellationToken cancellationToken) {
        await semaphore.WaitAsync(cancellationToken);
        try {
            string? etag = state.Sources.TryGetValue(source.Key, out SourceMonitorState? sourceState) && sourceState.Initialized
                ? sourceState.ETag
                : null;

            SourceFetchResult result = await source.FetchAsync(httpClient, etag, cancellationToken);
            return (source, result, null);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            return (source, null, ex);
        } finally {
            semaphore.Release();
        }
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

    sealed class CandidateAccumulator {
        DetectedModel _best;
        SourceTier _bestTier;
        readonly List<string> _sources = [];
        readonly HashSet<string> _tags = new(StringComparer.OrdinalIgnoreCase);

        internal CandidateAccumulator(DetectedModel initial, SourceTier tier) {
            _best = initial;
            _bestTier = tier;
            _sources.Add(initial.SourceName);
            AddTags(initial.Tags);
        }

        internal void Merge(DetectedModel candidate, SourceTier tier) {
            if (!_sources.Contains(candidate.SourceName, StringComparer.Ordinal)) {
                _sources.Add(candidate.SourceName);
            }

            AddTags(candidate.Tags);

            // Prefer higher-priority tier (TierA < TierB < TierC < TierD), or an entry with a link/display name.
            bool betterTier = tier < _bestTier;
            bool betterMetadata = tier == _bestTier
                && (string.IsNullOrWhiteSpace(_best.Url) && !string.IsNullOrWhiteSpace(candidate.Url)
                    || string.IsNullOrWhiteSpace(_best.DisplayName) && !string.IsNullOrWhiteSpace(candidate.DisplayName));

            if (betterTier || betterMetadata) {
                _best = candidate;
                _bestTier = tier;
            }
        }

        internal ModelAlertItem ToAlertItem() {
            return new ModelAlertItem(
                _best.Lab,
                _best.CanonicalKey,
                _best.DisplayId,
                _best.DisplayName,
                _best.Url,
                _tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToArray(),
                _sources.ToArray());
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
