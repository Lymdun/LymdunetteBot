using System.Text.RegularExpressions;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class OfficialDocsAndWebSource(
    string key,
    string displayName,
    MajorLab lab,
    string url,
    string linkUrl,
    Regex extractionRegex,
    Func<string, bool>? filter = null,
    string tag = "official-docs") : IModelSource {
    static readonly HashSet<string> ignoredOpenAiDocSlugs = new(StringComparer.OrdinalIgnoreCase) {
        "all", "chat-latest", "overview", "compare", "deprecations", "pricing"
    };

    static readonly HashSet<string> ignoredDeepSeekSlugs = new(StringComparer.OrdinalIgnoreCase) {
        "deepseek-ai", "deepseek-agent", "deepseek-harness", "deepseek-api", "deepseek-docs", "deepseek-chat-api"
    };

    static readonly HashSet<string> ignoredZaiSlugs = new(StringComparer.OrdinalIgnoreCase) {
        "glm-new", "glm-models", "glm-api", "glm-coding"
    };

    public string Key => key;
    public string DisplayName => displayName;
    public SourceTier Tier => SourceTier.TierC;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(10);

    internal static IReadOnlyList<IModelSource> CreateDefaultSources() {
        return [
            new OfficialDocsAndWebSource(
                "google-aistudio-html",
                "Google AI Studio",
                MajorLab.Google,
                "https://aistudio.google.com/",
                "https://aistudio.google.com/",
                new Regex(@"\b(?<id>gemini-[a-z0-9][a-z0-9._-]{2,48})\b", RegexOptions.Compiled),
                IsLikelyGoogleModelSlug,
                "web"),
            new OfficialDocsAndWebSource(
                "google-gemini-docs",
                "Google Gemini API Docs",
                MajorLab.Google,
                "https://ai.google.dev/gemini-api/docs/models.md.txt",
                "https://ai.google.dev/gemini-api/docs/models",
                new Regex(@"`(?<id>(?:gemini|imagen|veo|gemma|lyria)-[a-z0-9._-]+)`", RegexOptions.Compiled),
                IsLikelyGoogleModelSlug),
            new OfficialDocsAndWebSource(
                "google-vertex-docs",
                "Google Vertex AI Docs",
                MajorLab.Google,
                "https://docs.cloud.google.com/vertex-ai/generative-ai/docs/models.md.txt",
                "https://cloud.google.com/vertex-ai/generative-ai/docs/models",
                new Regex(@"\b(?<id>(?:gemini|imagen|veo|lyria|medgemma|gemma)-[0-9][a-z0-9._-]{1,48})\b", RegexOptions.Compiled),
                IsLikelyGoogleModelSlug),
            new OfficialDocsAndWebSource(
                "openai-docs",
                "OpenAI Models Docs",
                MajorLab.OpenAI,
                "https://developers.openai.com/api/docs/models.md",
                "https://developers.openai.com/api/docs/models",
                new Regex(@"/api/docs/models/(?<id>[a-z0-9][a-z0-9._-]{1,50})(?:\.md)?\b", RegexOptions.Compiled),
                slug => !ignoredOpenAiDocSlugs.Contains(ModelNormalizer.CleanDisplaySlug(slug))),
            new OfficialDocsAndWebSource(
                "anthropic-docs",
                "Anthropic Models Docs",
                MajorLab.Anthropic,
                "https://platform.claude.com/docs/en/about-claude/models/overview.md",
                "https://platform.claude.com/docs/en/about-claude/models/overview",
                new Regex(@"`(?<id>claude-[a-z0-9._-]+)`", RegexOptions.Compiled)),
            new OfficialDocsAndWebSource(
                "zai-docs",
                "Z.ai Docs (llms.txt)",
                MajorLab.Zai,
                "https://docs.z.ai/llms.txt",
                "https://docs.z.ai/",
                new Regex(@"\b(?<id>GLM-[0-9A-Za-z][0-9A-Za-z._-]{1,36})\b", RegexOptions.Compiled),
                slug => !ignoredZaiSlugs.Contains(ModelNormalizer.CleanDisplaySlug(slug))),
            new OfficialDocsAndWebSource(
                "xai-docs",
                "xAI Models Docs",
                MajorLab.Xai,
                "https://docs.grok.com/developers/models.md",
                "https://docs.grok.com/developers/models",
                new Regex(@"`(?<id>grok-[a-z0-9._-]+)`|\b(?<id>grok-[0-9][a-z0-9._-]{1,40})\b", RegexOptions.Compiled)),
            new OfficialDocsAndWebSource(
                "deepseek-docs",
                "DeepSeek API Docs",
                MajorLab.DeepSeek,
                "https://api-docs.deepseek.com/quick_start/pricing",
                "https://api-docs.deepseek.com/quick_start/pricing",
                new Regex(@"\b(?<id>deepseek-(?:chat|reasoner|coder|flash|pro|v\d|r\d)[a-z0-9._-]{0,32})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                IsLikelyDeepSeekModelSlug)
        ];
    }

    public async Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        CancellationToken cancellationToken) {
        ConditionalHttpResponse response = await httpClient.GetStringAsync(url, etag, cancellationToken);
        if (response.NotModified) {
            return SourceFetchResult.Unchanged(response.ETag);
        }

        List<DetectedModel> models = ParseDocument(response.Content ?? string.Empty);
        if (models.Count == 0) {
            throw new InvalidDataException($"{DisplayName} returned no matching model IDs");
        }

        return SourceFetchResult.Snapshot(models, response.ETag);
    }

    internal List<DetectedModel> ParseDocument(string content) {
        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in extractionRegex.Matches(content)) {
            string rawId = match.Groups["id"].Value.Trim().TrimEnd('.', ',', ';', ')');
            if (string.IsNullOrWhiteSpace(rawId)) {
                continue;
            }

            if (filter != null && !filter(rawId)) {
                continue;
            }

            DetectedModel? model = ModelNormalizer.TryCreate(
                lab,
                rawId,
                rawId,
                Key,
                DisplayName,
                url: linkUrl,
                tags: [tag]);

            if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                results.Add(model);
            }
        }

        return results;
    }

    static bool IsLikelyGoogleModelSlug(string slug) {
        string lower = slug.Trim().ToLowerInvariant();
        if (lower.EndsWith("-api", StringComparison.Ordinal)
            || lower.EndsWith("-docs", StringComparison.Ordinal)
            || lower.EndsWith("-sdk", StringComparison.Ordinal)
            || lower.EndsWith("-cli", StringComparison.Ordinal)
            || lower.EndsWith("-code", StringComparison.Ordinal)
            || lower.Contains("favicon", StringComparison.Ordinal)
            || lower.Contains("logo", StringComparison.Ordinal)
            || lower.Contains("icon", StringComparison.Ordinal)
            || lower.Contains("banner", StringComparison.Ordinal)
            || lower.Contains("studio", StringComparison.Ordinal)) {
            return false;
        }

        // Model slugs always contain at least one digit (e.g. gemini-4-neon, gemini-nano-banana-3, veo-3.1).
        return lower.Any(char.IsDigit);
    }

    static bool IsLikelyDeepSeekModelSlug(string slug) {
        string lower = slug.Trim().ToLowerInvariant();
        if (ignoredDeepSeekSlugs.Contains(lower)
            || lower.EndsWith(".jpeg", StringComparison.Ordinal)
            || lower.EndsWith(".jpg", StringComparison.Ordinal)
            || lower.EndsWith(".png", StringComparison.Ordinal)
            || lower.EndsWith(".svg", StringComparison.Ordinal)
            || lower.EndsWith(".io", StringComparison.Ordinal)
            || lower.EndsWith(".com", StringComparison.Ordinal)) {
            return false;
        }

        return true;
    }
}
