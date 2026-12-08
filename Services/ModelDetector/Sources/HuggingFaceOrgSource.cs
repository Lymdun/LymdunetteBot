using System.Text.Json;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class HuggingFaceOrgSource(string organization, MajorLab lab) : IModelSource {
    const int PAGE_LIMIT = 25;

    public string Key => $"hf-{organization.ToLowerInvariant()}";
    public string DisplayName => $"Hugging Face ({organization})";
    public SourceTier Tier => SourceTier.TierA;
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
        CancellationToken cancellationToken) {
        string url = $"https://huggingface.co/api/models?author={Uri.EscapeDataString(organization)}&sort=createdAt&direction=-1&limit={PAGE_LIMIT}";
        ConditionalHttpResponse response = await httpClient.GetStringAsync(url, etag, cancellationToken);
        if (response.NotModified) {
            return SourceFetchResult.Unchanged(response.ETag);
        }

        List<DetectedModel> models = ParseModels(response.Content ?? string.Empty);
        if (models.Count == 0) {
            throw new InvalidDataException($"Hugging Face org {organization} returned no models");
        }

        return SourceFetchResult.Snapshot(models, response.ETag);
    }

    internal List<DetectedModel> ParseModels(string json) {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) {
            throw new InvalidDataException($"Hugging Face org {organization} response is not an array");
        }

        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);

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

            string slug = rawId.Contains('/')
                ? rawId[(rawId.IndexOf('/') + 1)..]
                : rawId;

            // Strip precision/quant suffixes so e.g. GLM-5.3-Flash-BF16 collapses into GLM-5.3-Flash.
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
                Key,
                DisplayName,
                url: $"https://huggingface.co/{rawId}",
                tags: tags);

            if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                results.Add(model);
            }
        }

        return results;
    }
}
