using System.Text.Json;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class FalAiSource : IModelSource {
    const string BASE_URL = "https://api.fal.ai/v1/models?status=active&limit=100";
    const int MAX_PAGES = 5;

    public string Key => "fal-ai";
    public string DisplayName => "fal.ai";
    public SourceTier Tier => SourceTier.TierA;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(5);

    public async Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        CancellationToken cancellationToken) {
        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        for (int page = 0; page < MAX_PAGES; page++) {
            string url = string.IsNullOrWhiteSpace(cursor)
                ? BASE_URL
                : $"{BASE_URL}&cursor={Uri.EscapeDataString(cursor)}";

            ConditionalHttpResponse response = await httpClient.GetStringAsync(url, null, cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(response.Content ?? string.Empty);

            if (!doc.RootElement.TryGetProperty("models", out JsonElement modelsElement)
                || modelsElement.ValueKind != JsonValueKind.Array) {
                throw new InvalidDataException("fal.ai response does not contain a models array");
            }

            foreach (JsonElement item in modelsElement.EnumerateArray()) {
                DetectedModel? model = ParseModelItem(item);
                if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                    results.Add(model);
                }
            }

            bool hasMore = doc.RootElement.TryGetProperty("has_more", out JsonElement hasMoreElement)
                && hasMoreElement.ValueKind == JsonValueKind.True;
            cursor = doc.RootElement.TryGetProperty("next_cursor", out JsonElement cursorElement)
                && cursorElement.ValueKind == JsonValueKind.String
                ? cursorElement.GetString()
                : null;

            if (!hasMore || string.IsNullOrWhiteSpace(cursor)) {
                break;
            }
        }

        if (results.Count == 0) {
            throw new InvalidDataException("fal.ai returned no major-lab models");
        }

        return SourceFetchResult.Snapshot(results, null);
    }

    DetectedModel? ParseModelItem(JsonElement item) {
        if (!item.TryGetProperty("endpoint_id", out JsonElement idElement)
            || idElement.ValueKind != JsonValueKind.String) {
            return null;
        }

        string endpointId = idElement.GetString()?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(endpointId)) {
            return null;
        }

        string baseEndpoint = ModelNormalizer.StripFalActionSegments(endpointId);
        int slashIndex = baseEndpoint.IndexOf('/');
        if (slashIndex <= 0 || slashIndex >= baseEndpoint.Length - 1) {
            return null;
        }

        string prefix = baseEndpoint[..slashIndex];
        string rest = baseEndpoint[(slashIndex + 1)..];

        MajorLab? lab = ModelNormalizer.TryMapProvider(prefix, rest);
        if (!lab.HasValue) {
            return null;
        }

        // Convert remaining path segments like "flux/schnell" into "flux-schnell".
        string displaySlug = rest.Replace('/', '-');
        string? displayName = null;
        var tags = new List<string>();

        if (item.TryGetProperty("metadata", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object) {
            if (meta.TryGetProperty("display_name", out JsonElement dn) && dn.ValueKind == JsonValueKind.String) {
                displayName = dn.GetString()?.Trim();
            }

            if (meta.TryGetProperty("category", out JsonElement cat) && cat.ValueKind == JsonValueKind.String) {
                string? category = cat.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(category)) {
                    tags.Add(category);
                }
            }
        }

        return ModelNormalizer.TryCreate(
            lab.Value,
            baseEndpoint,
            displaySlug,
            Key,
            DisplayName,
            displayName,
            $"https://fal.ai/models/{endpointId}",
            tags);
    }
}
