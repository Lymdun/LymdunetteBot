namespace LymdunetteBot.Services.ModelDetector;

internal enum SourceTier {
    TierA,
    TierB,
    TierC,
    TierD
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
    string SourceKey,
    string SourceName,
    string? DisplayName = null,
    string? Url = null,
    IReadOnlyList<string>? Tags = null);

internal sealed record SourceFetchResult(
    bool NotModified,
    IReadOnlyList<DetectedModel> Models,
    string? NewETag) {
    internal static SourceFetchResult Unchanged(string? etag) => new(true, [], etag);
    internal static SourceFetchResult Snapshot(IReadOnlyList<DetectedModel> models, string? etag) => new(false, models, etag);
}

internal interface IModelSource {
    string Key { get; }
    string DisplayName { get; }
    SourceTier Tier { get; }
    TimeSpan PollInterval { get; }

    Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        CancellationToken cancellationToken);
}

internal sealed record ModelAlertItem(
    MajorLab Lab,
    string CanonicalKey,
    string DisplayId,
    string? DisplayName,
    string? Url,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> SourceNames);

internal sealed record ProviderAlertBatch(
    MajorLab Lab,
    IReadOnlyList<ModelAlertItem> Models,
    int TruncatedCount);
