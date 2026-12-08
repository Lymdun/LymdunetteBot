using System.Text.Json;
using System.Text.RegularExpressions;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class HuggingFaceOrgSource(
    string organization,
    MajorLab lab,
    int maxIncrementalPages = HuggingFaceOrgSource.DEFAULT_MAX_INCREMENTAL_PAGES) : IModelSource {
    const int PAGE_LIMIT = 50;
    const int DEFAULT_MAX_INCREMENTAL_PAGES = 10;

    static readonly Regex nextLinkRegex = new(
        @"<(?<url>https://huggingface\.co/[^>]+)>;\s*rel=""next""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public string Key => $"hf-{organization.ToLowerInvariant()}";
    public string DisplayName => $"Hugging Face ({organization})";
    public SourceTier Tier => SourceTier.TierA;
    public SourceAuthority Authority => SourceAuthority.FirstParty;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(5);

    internal static IReadOnlyList<IModelSource> CreateDefaultSources() {
        return [
            new HuggingFaceOrgSource("zai-org", MajorLab.Zai),
            new HuggingFaceOrgSource("deepseek-ai", MajorLab.DeepSeek),
            new HuggingFaceOrgSource("Qwen", MajorLab.Qwen),
            new HuggingFaceOrgSource("google", MajorLab.Google),
            new HuggingFaceOrgSource("openai", MajorLab.OpenAI),
            new HuggingFaceOrgSource("moonshotai", MajorLab.Moonshot),
            new HuggingFaceOrgSource("MiniMaxAI", MajorLab.MiniMax),
            new HuggingFaceOrgSource("mistralai", MajorLab.Mistral),
            new HuggingFaceOrgSource("meta-llama", MajorLab.Meta),
            new HuggingFaceOrgSource("black-forest-labs", MajorLab.BlackForestLabs)
        ];
    }

    public async Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        IReadOnlySet<string> knownRawIds,
        CancellationToken cancellationToken) {
        string firstPageUrl = $"https://huggingface.co/api/models?author={Uri.EscapeDataString(organization)}&sort=createdAt&direction=-1&limit={PAGE_LIMIT}";
        bool isBaseline = knownRawIds.Count == 0;

        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);
        string? nextUrl = firstPageUrl;
        string? firstPageETag = null;
        bool reachedWatermark = isBaseline;
        int pagesFetched = 0;
        int maxPages = isBaseline ? 1 : maxIncrementalPages;

        while (!string.IsNullOrWhiteSpace(nextUrl) && pagesFetched < maxPages) {
            string? requestETag = pagesFetched == 0 ? etag : null;
            ConditionalHttpResponse response = await httpClient.GetStringAsync(nextUrl, requestETag, cancellationToken);

            if (pagesFetched == 0 && response.NotModified) {
                return SourceFetchResult.Unchanged(response.ETag);
            }

            if (pagesFetched == 0) {
                firstPageETag = response.ETag;
            }

            pagesFetched++;
            (List<DetectedModel> pageModels, bool pageHitWatermark) = ParsePage(response.Content ?? string.Empty, knownRawIds);
            foreach (DetectedModel model in pageModels) {
                if (seenCanonical.Add(model.CanonicalKey)) {
                    results.Add(model);
                }
            }

            if (pageHitWatermark) {
                reachedWatermark = true;
                break;
            }

            nextUrl = ExtractNextPageUrl(response.LinkHeader);
        }

        if (!isBaseline && !reachedWatermark && !string.IsNullOrWhiteSpace(nextUrl)) {
            return SourceFetchResult.Incomplete(
                $"Reached {maxPages}-page pagination cap for {organization} without encountering a previously seen repository");
        }

        if (results.Count == 0) {
            throw new InvalidDataException($"Hugging Face org {organization} returned no models");
        }

        return SourceFetchResult.Complete(results, firstPageETag);
    }

    internal (List<DetectedModel> Models, bool HitWatermark) ParsePage(string json, IReadOnlySet<string> knownRawIds) {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) {
            throw new InvalidDataException($"Hugging Face org {organization} response is not an array");
        }

        var results = new List<DetectedModel>();
        bool hitWatermark = false;

        foreach (JsonElement item in doc.RootElement.EnumerateArray()) {
            if (item.TryGetProperty("private", out JsonElement priv) && priv.ValueKind == JsonValueKind.True) {
                continue;
            }

            if (!item.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.String) {
                continue;
            }

            string rawId = idElement.GetString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawId)) {
                continue;
            }

            if (knownRawIds.Contains(rawId)) {
                hitWatermark = true;
            }

            string slug = rawId.Contains('/')
                ? rawId[(rawId.IndexOf('/') + 1)..]
                : rawId;

            string baseSlug = ModelNormalizer.StripQuantSuffixes(slug);
            var tags = new List<string> { "open-weights" };
            if (item.TryGetProperty("pipeline_tag", out JsonElement pipeline) && pipeline.ValueKind == JsonValueKind.String) {
                string? pipelineTag = pipeline.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(pipelineTag) && pipelineTag != "text-generation") {
                    tags.Add(pipelineTag);
                }
            }

            DetectedModel? model = ModelNormalizer.TryCreate(
                lab,
                rawId,
                baseSlug,
                DisplayName,
                url: $"https://huggingface.co/{rawId}",
                tags: tags);

            if (model != null) {
                results.Add(model);
            }
        }

        return (results, hitWatermark);
    }

    internal static string? ExtractNextPageUrl(string? linkHeader) {
        if (string.IsNullOrWhiteSpace(linkHeader)) {
            return null;
        }

        Match match = nextLinkRegex.Match(linkHeader);
        return match.Success ? match.Groups["url"].Value : null;
    }
}
