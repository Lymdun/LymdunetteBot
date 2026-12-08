using System.Text.RegularExpressions;
using Disqord;

namespace LymdunetteBot.Services.ModelDetector;

internal static class ModelNormalizer {
    static readonly HashSet<string> openRouterRoutingSuffixes = new(StringComparer.OrdinalIgnoreCase) {
        "free", "beta", "extended", "thinking", "online", "nitro", "floor", "exacto", "batch", "tee"
    };

    static readonly string[] quantSuffixes = [
        "-nvfp4", "-w4a16", "-w8a8", "-dynamic", "-original",
        "-bf16", "-fp16", "-fp8", "-fp4", "-int8", "-int4",
        "-awq", "-gptq", "-gguf", "-exl2", "-mlx", "-tee"
    ];

    static readonly HashSet<string> falActionSegments = new(StringComparer.OrdinalIgnoreCase) {
        "edit", "text-to-image", "image-to-image", "text-to-video", "image-to-video",
        "video-to-video", "reference-to-video", "first-last-frame-to-video",
        "text-to-audio", "audio-to-audio", "text-to-speech", "speech-to-text",
        "inpainting", "outpainting", "upscale", "multi-image-to-image"
    };

    static readonly Regex nonSlugCharsRegex = new(@"[^a-z0-9.\-]+", RegexOptions.Compiled);
    static readonly Regex multiDashRegex = new(@"-{2,}", RegexOptions.Compiled);
    static readonly Regex dateSeparatorRegex = new(@"^(?<prefix>.+?)-(?<year>20\d{2})-(?<month>\d{2})-(?<day>\d{2})$", RegexOptions.Compiled);

    internal static string GetLabDisplayName(MajorLab lab) {
        return lab switch {
            MajorLab.Google => "Google",
            MajorLab.OpenAI => "OpenAI",
            MajorLab.Anthropic => "Anthropic",
            MajorLab.Zai => "Z.ai",
            MajorLab.Xai => "xAI",
            MajorLab.DeepSeek => "DeepSeek",
            MajorLab.Qwen => "Qwen (Alibaba)",
            MajorLab.Meta => "Meta",
            MajorLab.Mistral => "Mistral",
            MajorLab.Moonshot => "Moonshot (Kimi)",
            MajorLab.MiniMax => "MiniMax",
            MajorLab.ByteDance => "ByteDance Seed",
            MajorLab.Cohere => "Cohere",
            MajorLab.BlackForestLabs => "Black Forest Labs",
            MajorLab.Kling => "Kling",
            MajorLab.Stealth => "Stealth / Cloaked",
            _ => lab.ToString()
        };
    }

    internal static Color GetLabColor(MajorLab lab) {
        return lab switch {
            MajorLab.Google => new Color(0x42, 0x85, 0xF4),
            MajorLab.OpenAI => new Color(0x10, 0xA3, 0x7F),
            MajorLab.Anthropic => new Color(0xD9, 0x77, 0x57),
            MajorLab.Zai => new Color(0x63, 0x66, 0xF1),
            MajorLab.Xai => new Color(0x94, 0xA3, 0xB8),
            MajorLab.DeepSeek => new Color(0x4D, 0x6B, 0xFE),
            MajorLab.Qwen => new Color(0xFF, 0x6A, 0x00),
            MajorLab.Meta => new Color(0x06, 0x68, 0xE1),
            MajorLab.Mistral => new Color(0xF5, 0x9E, 0x0B),
            MajorLab.Moonshot => new Color(0x38, 0xBD, 0xF8),
            MajorLab.MiniMax => new Color(0xEC, 0x48, 0x99),
            MajorLab.ByteDance => new Color(0x00, 0xD1, 0xB2),
            MajorLab.Cohere => new Color(0x39, 0x59, 0x4D),
            MajorLab.BlackForestLabs => new Color(0xA8, 0x55, 0xF7),
            MajorLab.Kling => new Color(0x22, 0xC5, 0x5E),
            MajorLab.Stealth => new Color(0xF4, 0x3F, 0x5E),
            _ => Color.Orange
        };
    }

    internal static MajorLab? TryMapProvider(string? provider, string? modelSlug = null) {
        string normalized = (provider ?? string.Empty).Trim().ToLowerInvariant();

        MajorLab? mapped = normalized switch {
            "google" or "gemini" or "google-deepmind" or "deepmind"
                or "vertex" or "vertex_ai" or "vertex_ai-language-models"
                or "vertex_ai-image-models" or "vertex_ai-video-models"
                or "vertex_ai-vision-models" or "vertex_ai-embedding-models" => MajorLab.Google,
            "openai" => MajorLab.OpenAI,
            "anthropic" or "claude" => MajorLab.Anthropic,
            "z-ai" or "zai" or "zai-org" or "zhipu" or "zhipuai" or "thudm" => MajorLab.Zai,
            "x-ai" or "xai" or "xai-org" => MajorLab.Xai,
            "deepseek" or "deepseek-ai" => MajorLab.DeepSeek,
            "qwen" or "alibaba" or "alibaba-cloud" or "alibaba-cn" => MajorLab.Qwen,
            "meta" or "meta-llama" => MajorLab.Meta,
            "mistral" or "mistralai" => MajorLab.Mistral,
            "moonshot" or "moonshotai" => MajorLab.Moonshot,
            "minimax" or "minimaxai" => MajorLab.MiniMax,
            "bytedance" or "bytedance-seed" => MajorLab.ByteDance,
            "cohere" => MajorLab.Cohere,
            "bfl" or "black-forest-labs" => MajorLab.BlackForestLabs,
            "kling" or "klingai" or "kuaishou" => MajorLab.Kling,
            "openrouter" or "stealth" => IsStealthSlug(modelSlug) ? MajorLab.Stealth : null,
            _ => null
        };

        if (mapped.HasValue) {
            return mapped;
        }

        // For Vertex / fal-ai hosted endpoints or bare slugs, infer major lab from the slug prefix.
        if (normalized is "" or "fal-ai" or "fal_ai") {
            return TryInferLabFromSlug(modelSlug);
        }

        return null;
    }

    internal static MajorLab? TryInferLabFromSlug(string? slug) {
        if (string.IsNullOrWhiteSpace(slug)) {
            return null;
        }

        string lower = slug.Trim().ToLowerInvariant();
        if (lower.StartsWith("gemini-", StringComparison.Ordinal)
            || lower.StartsWith("gemma-", StringComparison.Ordinal)
            || lower.StartsWith("medgemma-", StringComparison.Ordinal)
            || lower.StartsWith("imagen", StringComparison.Ordinal)
            || lower.StartsWith("veo", StringComparison.Ordinal)
            || lower.StartsWith("lyria", StringComparison.Ordinal)
            || lower.StartsWith("nano-banana", StringComparison.Ordinal)) {
            return MajorLab.Google;
        }

        if (lower.StartsWith("gpt-", StringComparison.Ordinal)
            || lower.StartsWith("chatgpt-", StringComparison.Ordinal)
            || lower.StartsWith("sora-", StringComparison.Ordinal)
            || lower.StartsWith("o1-", StringComparison.Ordinal)
            || lower.StartsWith("o3-", StringComparison.Ordinal)
            || lower.StartsWith("o4-", StringComparison.Ordinal)
            || lower is "o1" or "o3" or "o4-mini") {
            return MajorLab.OpenAI;
        }

        if (lower.StartsWith("claude-", StringComparison.Ordinal)) {
            return MajorLab.Anthropic;
        }

        if (lower.StartsWith("glm-", StringComparison.Ordinal)
            || lower.StartsWith("cogview", StringComparison.Ordinal)
            || lower.StartsWith("cogvideo", StringComparison.Ordinal)) {
            return MajorLab.Zai;
        }

        if (lower.StartsWith("grok-", StringComparison.Ordinal)) {
            return MajorLab.Xai;
        }

        if (lower.StartsWith("deepseek-", StringComparison.Ordinal)) {
            return MajorLab.DeepSeek;
        }

        if (lower.StartsWith("qwen", StringComparison.Ordinal)
            || lower.StartsWith("qwq-", StringComparison.Ordinal)
            || lower.StartsWith("wan-", StringComparison.Ordinal)
            || lower.StartsWith("wan2", StringComparison.Ordinal)) {
            return MajorLab.Qwen;
        }

        if (lower.StartsWith("llama-", StringComparison.Ordinal)
            || lower.StartsWith("llama3", StringComparison.Ordinal)
            || lower.StartsWith("llama4", StringComparison.Ordinal)
            || lower.StartsWith("muse-", StringComparison.Ordinal)) {
            return MajorLab.Meta;
        }

        if (lower.StartsWith("mistral-", StringComparison.Ordinal)
            || lower.StartsWith("ministral-", StringComparison.Ordinal)
            || lower.StartsWith("codestral", StringComparison.Ordinal)
            || lower.StartsWith("devstral", StringComparison.Ordinal)
            || lower.StartsWith("pixtral", StringComparison.Ordinal)
            || lower.StartsWith("magistral", StringComparison.Ordinal)
            || lower.StartsWith("voxtral", StringComparison.Ordinal)) {
            return MajorLab.Mistral;
        }

        if (lower.StartsWith("kimi-", StringComparison.Ordinal)
            || lower.StartsWith("moonshot-", StringComparison.Ordinal)) {
            return MajorLab.Moonshot;
        }

        if (lower.StartsWith("minimax-", StringComparison.Ordinal)
            || lower.StartsWith("hailuo", StringComparison.Ordinal)) {
            return MajorLab.MiniMax;
        }

        if (lower.StartsWith("seed-", StringComparison.Ordinal)
            || lower.StartsWith("seedance", StringComparison.Ordinal)
            || lower.StartsWith("seedream", StringComparison.Ordinal)
            || lower.StartsWith("ui-tars", StringComparison.Ordinal)) {
            return MajorLab.ByteDance;
        }

        if (lower.StartsWith("command-", StringComparison.Ordinal)
            || lower.StartsWith("c4ai-", StringComparison.Ordinal)
            || lower.StartsWith("transcribe-", StringComparison.Ordinal)) {
            return MajorLab.Cohere;
        }

        if (lower.StartsWith("flux", StringComparison.Ordinal)) {
            return MajorLab.BlackForestLabs;
        }

        if (lower.StartsWith("kling", StringComparison.Ordinal)) {
            return MajorLab.Kling;
        }

        return null;
    }

    internal static bool IsStealthSlug(string? slug) {
        if (string.IsNullOrWhiteSpace(slug)) {
            return false;
        }

        string lower = slug.Trim().ToLowerInvariant();
        if (lower is "auto" or "free" or "bodybuilder") {
            return false;
        }

        return lower.Contains("alpha", StringComparison.Ordinal)
            || lower.Contains("stealth", StringComparison.Ordinal)
            || lower.Contains("cloaked", StringComparison.Ordinal)
            || lower.Contains("horizon", StringComparison.Ordinal)
            || lower.Contains("cypher", StringComparison.Ordinal);
    }

    internal static string StripOpenRouterVariant(string modelId) {
        int colonIndex = modelId.IndexOf(':');
        if (colonIndex <= 0) {
            return modelId;
        }

        string suffix = modelId[(colonIndex + 1)..];
        return openRouterRoutingSuffixes.Contains(suffix)
            ? modelId[..colonIndex]
            : modelId;
    }

    internal static string StripQuantSuffixes(string slug) {
        string value = slug.Trim();
        bool changed;
        do {
            changed = false;
            foreach (string suffix in quantSuffixes) {
                if (value.Length > suffix.Length + 2
                    && value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
                    value = value[..^suffix.Length];
                    changed = true;
                }
            }
        } while (changed);

        return value;
    }

    internal static string StripFalActionSegments(string path) {
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int end = segments.Length;
        while (end > 1 && falActionSegments.Contains(segments[end - 1])) {
            end--;
        }

        return string.Join('/', segments[..end]);
    }

    internal static string BuildCanonicalKey(MajorLab lab, string rawSlug) {
        string slug = CleanDisplaySlug(rawSlug);
        slug = StripQuantSuffixes(slug);

        // Normalize dots to dashes in the canonical dedup key so "claude-sonnet-4.6" (OpenRouter)
        // and "claude-sonnet-4-6" (Anthropic SDK) map to the same canonical key while preserving
        // dated snapshots like "-2025-10-06" vs "-20251001".
        string dedupSlug = slug.ToLowerInvariant().Replace('.', '-');
        dedupSlug = nonSlugCharsRegex.Replace(dedupSlug, "-");
        dedupSlug = multiDashRegex.Replace(dedupSlug, "-").Trim('-');

        // Normalize YYYY-MM-DD and YYYYMMDD to the same dated suffix so e.g.
        // "gpt-5-pro-2025-10-06" and "gpt-5-pro-20251006" deduplicate cleanly while
        // still staying distinct from the undated "gpt-5-pro".
        Match dateMatch = dateSeparatorRegex.Match(dedupSlug);
        if (dateMatch.Success) {
            dedupSlug = $"{dateMatch.Groups["prefix"].Value}-{dateMatch.Groups["year"].Value}{dateMatch.Groups["month"].Value}{dateMatch.Groups["day"].Value}";
        }

        return $"{lab.ToString().ToLowerInvariant()}:{dedupSlug}";
    }

    internal static string CleanDisplaySlug(string rawSlug) {
        string value = rawSlug.Trim();
        if (value.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) {
            value = value["models/".Length..];
        }

        if (value.StartsWith("publishers/google/models/", StringComparison.OrdinalIgnoreCase)) {
            value = value["publishers/google/models/".Length..];
        }

        value = StripOpenRouterVariant(value);

        if (value.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) {
            value = value[..^3];
        }

        int atIndex = value.IndexOf('@');
        if (atIndex > 0) {
            value = value[..atIndex];
        }

        return value.Trim().Trim('/');
    }

    internal static DetectedModel? TryCreate(
        MajorLab lab,
        string rawId,
        string displaySlug,
        string sourceKey,
        string sourceName,
        string? displayName = null,
        string? url = null,
        IReadOnlyList<string>? tags = null) {
        string cleanedDisplay = CleanDisplaySlug(displaySlug);
        if (string.IsNullOrWhiteSpace(cleanedDisplay) || cleanedDisplay.Length < 2) {
            return null;
        }

        string canonicalKey = BuildCanonicalKey(lab, cleanedDisplay);
        if (canonicalKey.EndsWith(':')) {
            return null;
        }

        return new DetectedModel(
            lab,
            rawId,
            cleanedDisplay,
            canonicalKey,
            sourceKey,
            sourceName,
            displayName,
            url,
            tags);
    }
}
