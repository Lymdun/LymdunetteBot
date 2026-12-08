using System.Text.Json;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class ModelsDevSource : IModelSource {
    const string MODELS_URL = "https://models.dev/models.json";

    public string Key => "models-dev";
    public string DisplayName => "Models.dev";
    public SourceTier Tier => SourceTier.TierD;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(15);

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
            throw new InvalidDataException("Models.dev returned no major-lab models");
        }

        return SourceFetchResult.Snapshot(models, response.ETag);
    }

    internal List<DetectedModel> ParseModels(string json) {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Models.dev models.json root is not an object");
        }

        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);

        foreach (JsonProperty property in doc.RootElement.EnumerateObject()) {
            if (property.Value.ValueKind != JsonValueKind.Object) {
                continue;
            }

            string rawId = property.Name.Trim();
            int slashIndex = rawId.IndexOf('/');
            if (slashIndex <= 0 || slashIndex >= rawId.Length - 1) {
                continue;
            }

            string provider = rawId[..slashIndex];
            string slug = rawId[(slashIndex + 1)..];
            MajorLab? lab = ModelNormalizer.TryMapProvider(provider, slug);
            if (!lab.HasValue) {
                continue;
            }

            string? name = property.Value.TryGetProperty("name", out JsonElement nameElement)
                && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()?.Trim()
                : null;

            List<string> tags = ExtractTags(property.Value);

            DetectedModel? model = ModelNormalizer.TryCreate(
                lab.Value,
                rawId,
                slug,
                Key,
                DisplayName,
                name,
                "https://models.dev/",
                tags);

            if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                results.Add(model);
            }
        }

        return results;
    }

    static List<string> ExtractTags(JsonElement item) {
        var tags = new List<string>();
        if (item.TryGetProperty("modalities", out JsonElement modalities)
            && modalities.ValueKind == JsonValueKind.Object
            && modalities.TryGetProperty("output", out JsonElement outputs)
            && outputs.ValueKind == JsonValueKind.Array) {
            foreach (JsonElement modality in outputs.EnumerateArray()) {
                string? value = modality.GetString()?.Trim().ToLowerInvariant();
                if (value is "image" or "video" or "audio") {
                    tags.Add(value);
                }
            }
        }

        return tags;
    }
}
