using System.Text.Json;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class OpenRouterSource : IModelSource {
    const string MODELS_URL = "https://openrouter.ai/api/v1/models?output_modalities=all";

    public string Key => "openrouter";
    public string DisplayName => "OpenRouter";
    public SourceTier Tier => SourceTier.TierA;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(5);

    public async Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        CancellationToken cancellationToken) {
        ConditionalHttpResponse response = await httpClient.GetStringAsync(MODELS_URL, etag, cancellationToken);
        if (response.NotModified) {
            return SourceFetchResult.Unchanged(response.ETag);
        }

        List<DetectedModel> models = ParseModels(response.Content ?? string.Empty);
        if (models.Count == 0) {
            throw new InvalidDataException("OpenRouter returned no major-lab models");
        }

        return SourceFetchResult.Snapshot(models, response.ETag);
    }

    internal List<DetectedModel> ParseModels(string json) {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array) {
            throw new InvalidDataException("OpenRouter response does not contain a data array");
        }

        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);

        foreach (JsonElement item in data.EnumerateArray()) {
            if (!item.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.String) {
                continue;
            }

            string rawId = idElement.GetString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawId)) {
                continue;
            }

            string strippedId = ModelNormalizer.StripOpenRouterVariant(rawId);
            int slashIndex = strippedId.IndexOf('/');
            if (slashIndex <= 0 || slashIndex >= strippedId.Length - 1) {
                continue;
            }

            string provider = strippedId[..slashIndex];
            string slug = strippedId[(slashIndex + 1)..];
            MajorLab? lab = ModelNormalizer.TryMapProvider(provider, slug);
            if (!lab.HasValue) {
                continue;
            }

            string? name = item.TryGetProperty("name", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()?.Trim()
                : null;

            List<string> tags = ExtractTags(item, lab.Value);
            string url = $"https://openrouter.ai/{strippedId}";

            DetectedModel? model = ModelNormalizer.TryCreate(
                lab.Value,
                strippedId,
                slug,
                Key,
                DisplayName,
                name,
                url,
                tags);

            if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                results.Add(model);
            }
        }

        return results;
    }

    static List<string> ExtractTags(JsonElement item, MajorLab lab) {
        var tags = new List<string>();
        if (lab == MajorLab.Stealth) {
            tags.Add("stealth");
        }

        if (item.TryGetProperty("architecture", out JsonElement arch)
            && arch.ValueKind == JsonValueKind.Object
            && arch.TryGetProperty("output_modalities", out JsonElement outputs)
            && outputs.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement modality in outputs.EnumerateArray()) {
                string? value = modality.GetString()?.Trim().ToLowerInvariant();
                if (value is "image" or "video" or "audio" or "transcription") {
                    tags.Add(value);
                }
            }
        }

        if (item.TryGetProperty("context_length", out JsonElement ctx) && ctx.TryGetInt32(out int contextLength) && contextLength >= 32_000) {
            tags.Add(FormatContextLength(contextLength));
        }

        return tags;
    }

    static string FormatContextLength(int tokens) {
        if (tokens >= 1_000_000) {
            double millions = tokens / 1_000_000.0;
            return millions % 1 == 0 ? $"{(int)millions}M ctx" : $"{millions:0.#}M ctx";
        }

        return $"{tokens / 1000}k ctx";
    }
}
