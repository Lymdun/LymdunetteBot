namespace LymdunetteBot.Services.ModelDetector;

internal enum SourceTier {
    TierA,
    TierB,
    TierC,
    TierD
}

internal enum SourceAuthority {
    FirstParty,
    Secondary
}

internal enum SourceFetchStatus {
    NotModified,
    CompleteSnapshot,
    IncompleteSnapshot
}

internal enum MajorLab {
    Google,
    OpenAI,
    Anthropic,
    Zai,
    Xai,
    DeepSeek,
    Qwen,
    Meta,
    Mistral,
    Moonshot,
    MiniMax,
    ByteDance,
    Cohere,
    BlackForestLabs,
    Kling,
    Stealth
}

internal sealed record DetectedModel(
    MajorLab Lab,
    string RawId,
    string DisplayId,
    string CanonicalKey,
    string SourceName,
    string? Url = null,
    IReadOnlyList<string>? Tags = null);

internal sealed record SourceFetchResult(
    SourceFetchStatus Status,
    IReadOnlyList<DetectedModel> Models,
    string? NewETag,
    string? IncompleteReason = null) {
    internal static SourceFetchResult Unchanged(string? etag) =>
        new(SourceFetchStatus.NotModified, [], etag);

    internal static SourceFetchResult Complete(IReadOnlyList<DetectedModel> models, string? etag) =>
        new(SourceFetchStatus.CompleteSnapshot, models, etag);

    internal static SourceFetchResult Incomplete(string reason) =>
        new(SourceFetchStatus.IncompleteSnapshot, [], null, reason);
}

internal interface IModelSource {
    string Key { get; }
    string DisplayName { get; }
    SourceTier Tier { get; }
    SourceAuthority Authority { get; }
    TimeSpan PollInterval { get; }

    Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        IReadOnlySet<string> knownRawIds,
        CancellationToken cancellationToken);
}

internal sealed record ModelAlertItem(
    MajorLab Lab,
    string CanonicalKey,
    string DisplayId,
    string? Url,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> SourceNames);

internal sealed record ProviderAlertBatch(
    MajorLab Lab,
    IReadOnlyList<ModelAlertItem> Models,
    int TruncatedCount,
    IReadOnlyList<string> AllCanonicalKeys);
