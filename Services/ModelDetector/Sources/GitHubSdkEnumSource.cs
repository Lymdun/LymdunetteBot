using System.Text.RegularExpressions;

namespace LymdunetteBot.Services.ModelDetector.Sources;

internal sealed class GitHubSdkEnumSource(
    string key,
    string displayName,
    MajorLab lab,
    string rawUrl,
    string docsUrl,
    Regex extractionRegex,
    Func<string, bool>? filter = null) : IModelSource {
    static readonly Regex pythonLiteralBlockRegex = new(
        @"Literal\s*\[(?<body>.*?)\]",
        RegexOptions.Singleline | RegexOptions.Compiled);

    static readonly Regex quotedStringRegex = new(
        "\"(?<id>[a-zA-Z0-9][a-zA-Z0-9._-]{1,64})\"",
        RegexOptions.Compiled);

    static readonly Regex geminiQuotedSlugRegex = new(
        "['\"](?<id>gemini-[a-z0-9._-]+)['\"]",
        RegexOptions.Compiled);

    public string Key => key;
    public string DisplayName => displayName;
    public SourceTier Tier => SourceTier.TierB;
    public SourceAuthority Authority => SourceAuthority.FirstParty;
    public TimeSpan PollInterval => TimeSpan.FromMinutes(5);

    internal static IReadOnlyList<IModelSource> CreateDefaultSources() {
        return [
            new GitHubSdkEnumSource(
                "openai-sdk-chat",
                "OpenAI Python SDK (chat_model.py)",
                MajorLab.OpenAI,
                "https://raw.githubusercontent.com/openai/openai-python/main/src/openai/types/shared/chat_model.py",
                "https://github.com/openai/openai-python/blob/main/src/openai/types/shared/chat_model.py",
                quotedStringRegex,
                IsOpenAiSdkModelId),
            new GitHubSdkEnumSource(
                "openai-sdk-responses",
                "OpenAI Python SDK (responses_model.py)",
                MajorLab.OpenAI,
                "https://raw.githubusercontent.com/openai/openai-python/main/src/openai/types/shared/responses_model.py",
                "https://github.com/openai/openai-python/blob/main/src/openai/types/shared/responses_model.py",
                quotedStringRegex,
                IsOpenAiSdkModelId),
            new GitHubSdkEnumSource(
                "anthropic-sdk",
                "Anthropic Python SDK (model_param.py)",
                MajorLab.Anthropic,
                "https://raw.githubusercontent.com/anthropics/anthropic-sdk-python/main/src/anthropic/types/model_param.py",
                "https://github.com/anthropics/anthropic-sdk-python/blob/main/src/anthropic/types/model_param.py",
                quotedStringRegex,
                id => id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)),
            new GitHubSdkEnumSource(
                "gemini-cli-sdk",
                "Google Gemini CLI (models.ts)",
                MajorLab.Google,
                "https://raw.githubusercontent.com/google-gemini/gemini-cli/main/packages/core/src/config/models.ts",
                "https://github.com/google-gemini/gemini-cli/blob/main/packages/core/src/config/models.ts",
                geminiQuotedSlugRegex,
                id => !id.EndsWith("-x", StringComparison.OrdinalIgnoreCase) && !id.Contains(".x", StringComparison.OrdinalIgnoreCase))
        ];
    }

    public async Task<SourceFetchResult> FetchAsync(
        ConditionalHttpClient httpClient,
        string? etag,
        IReadOnlySet<string> knownRawIds,
        CancellationToken cancellationToken) {
        ConditionalHttpResponse response = await httpClient.GetStringAsync(rawUrl, etag, cancellationToken);
        if (response.NotModified) {
            return SourceFetchResult.Unchanged(response.ETag);
        }

        List<DetectedModel> models = ParseSource(response.Content ?? string.Empty);
        if (models.Count == 0) {
            throw new InvalidDataException($"{DisplayName} yielded no model IDs");
        }

        return SourceFetchResult.Complete(models, response.ETag);
    }

    internal List<DetectedModel> ParseSource(string content) {
        string scanTarget = content;
        if (rawUrl.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) {
            Match literalMatch = pythonLiteralBlockRegex.Match(content);
            if (!literalMatch.Success) {
                throw new InvalidDataException($"{DisplayName} does not contain a Literal[...] block");
            }

            scanTarget = literalMatch.Groups["body"].Value;
        }

        var results = new List<DetectedModel>();
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in extractionRegex.Matches(scanTarget)) {
            string id = match.Groups["id"].Value.Trim();
            if (string.IsNullOrWhiteSpace(id) || (filter != null && !filter(id))) {
                continue;
            }

            DetectedModel? model = ModelNormalizer.TryCreate(
                lab,
                id,
                id,
                DisplayName,
                url: docsUrl,
                tags: ["sdk"]);

            if (model != null && seenCanonical.Add(model.CanonicalKey)) {
                results.Add(model);
            }
        }

        return results;
    }

    static bool IsOpenAiSdkModelId(string id) {
        string lower = id.ToLowerInvariant();
        return lower.StartsWith("gpt-", StringComparison.Ordinal)
            || lower.StartsWith("chatgpt-", StringComparison.Ordinal)
            || lower.StartsWith("o1", StringComparison.Ordinal)
            || lower.StartsWith("o3", StringComparison.Ordinal)
            || lower.StartsWith("o4", StringComparison.Ordinal)
            || lower.StartsWith("computer-use", StringComparison.Ordinal)
            || lower.StartsWith("codex-", StringComparison.Ordinal)
            || lower.StartsWith("sora-", StringComparison.Ordinal);
    }
}
