using System.Text.Json;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class LiteLlmCatalogSource : IModelSource {
    const string CATALOG_URL = "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";
    const string DOCS_URL = "https://models.litellm.ai/";

    // Strictly first-party provider keys in LiteLLM (ignores Bedrock/Azure/Fireworks/Replicate reseller aliases).
    static readonly HashSet<string> firstPartyProviders = new(StringComparer.OrdinalIgnoreCase) {
        "openai",
        "anthropic",
        "gemini",
        "vertex_ai-language-models",
        "vertex_ai-image-models",
        "vertex_ai-video-models",
        "vertex_ai-vision-models",
        "xai",
        "deepseek",
        "zai",
        "zhipu",
        "mistral",
        "moonshot",
        "minimax",
        "cohere"
    };

    public string Key => "litellm";
    public string DisplayName => "LiteLLM Catalog";
    public SourceTier Tier => SourceTier.TierD;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(15);

    public async Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        CancellationToken cancellationToken) {
        ConditionalHttpResponse response = await httpClient.GetStringAsync(CATALOG_URL, etag, cancellationToken);
        if (response.NotModified) {
            return SourceFetchResult.Unchanged(response.ETag);
        }

        List<DetectedModel> models = ParseCatalog(response.Content ?? string.Empty);
        if (models.Count == 0) {
            throw new InvalidDataException("LiteLLM catalog returned no first-party models");
        }

        return SourceFetchResult.Snapshot(models, response.ETag);
    }

    internal List<DetectedModel> ParseCatalog(string json) {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("LiteLLM catalog root is not an object");
        }

        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);

        foreach (JsonProperty property in doc.RootElement.EnumerateObject()) {
            if (property.Name == "sample_spec" || property.Value.ValueKind != JsonValueKind.Object) {
                continue;
            }

            if (!property.Value.TryGetProperty("litellm_provider", out JsonElement providerElement)
                || providerElement.ValueKind != JsonValueKind.String) {
                continue;
            }

            string provider = providerElement.GetString()?.Trim() ?? string.Empty;
            if (!firstPartyProviders.Contains(provider)) {
                continue;
            }

            string rawKey = property.Name.Trim();
            // Skip regional/routing prefixes like "us.", "eu.", "global.", "ft:" fine-tunes, or wildcard keys.
            if (rawKey.Contains('*')
                || rawKey.StartsWith("ft:", StringComparison.OrdinalIgnoreCase)
                || rawKey.StartsWith("us.", StringComparison.OrdinalIgnoreCase)
                || rawKey.StartsWith("eu.", StringComparison.OrdinalIgnoreCase)
                || rawKey.StartsWith("global.", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            string slug = StripKnownPrefix(rawKey);
            MajorLab? lab = ModelNormalizer.TryMapProvider(provider, slug);
            if (!lab.HasValue) {
                continue;
            }

            // Vertex AI hosts third-party models too (e.g. vertex_ai/claude-...); attribute them to their true lab.
            if (lab.Value == MajorLab.Google) {
                MajorLab? inferred = ModelNormalizer.TryInferLabFromSlug(slug);
                if (inferred.HasValue) {
                    lab = inferred.Value;
                } else {
                    continue;
                }
            }

            var tags = new List<string>();
            if (property.Value.TryGetProperty("mode", out JsonElement modeElement) && modeElement.ValueKind == JsonValueKind.String) {
                string? mode = modeElement.GetString()?.Trim().ToLowerInvariant();
                if (mode is "image_generation" or "audio_speech" or "audio_transcription" or "video_generation") {
                    tags.Add(mode.Replace('_', '-'));
                } else if (mode is "embedding" or "rerank" or "moderation") {
                    continue;
                }
            }

            DetectedModel? model = ModelNormalizer.TryCreate(
                lab.Value,
                rawKey,
                slug,
                Key,
                DisplayName,
                url: DOCS_URL,
                tags: tags);

            if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                results.Add(model);
            }
        }

        return results;
    }

    static string StripKnownPrefix(string key) {
        int slashIndex = key.LastIndexOf('/');
        return slashIndex >= 0 && slashIndex < key.Length - 1
            ? key[(slashIndex + 1)..]
            : key;
    }
}
