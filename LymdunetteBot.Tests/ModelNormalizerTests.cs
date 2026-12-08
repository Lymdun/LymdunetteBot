using LymdunetteBot.Services.ModelDetector;
using Xunit;

namespace LymdunetteBot.Tests;

public sealed class ModelNormalizerTests {
    [Theory]
    [InlineData("google/gemini-nano-banana-3:free", "google/gemini-nano-banana-3")]
    [InlineData("z-ai/glm-5.3-flash:tee", "z-ai/glm-5.3-flash")]
    [InlineData("z-ai/glm-5.3:batch", "z-ai/glm-5.3")]
    [InlineData("anthropic/claude-opus-5:extended", "anthropic/claude-opus-5")]
    [InlineData("openai/gpt-6:unknown-suffix", "openai/gpt-6:unknown-suffix")]
    public void StripOpenRouterVariant_RemovesOnlyKnownRoutingSuffixes(string input, string expected) {
        Assert.Equal(expected, ModelNormalizer.StripOpenRouterVariant(input));
    }

    [Theory]
    [InlineData("GLM-5.3-Flash-BF16", "GLM-5.3-Flash")]
    [InlineData("Qwen4-35B-A3B-FP8", "Qwen4-35B-A3B")]
    [InlineData("DeepSeek-V4-FP8-Dynamic", "DeepSeek-V4")]
    [InlineData("Llama-4-8B-GGUF", "Llama-4-8B")]
    public void StripQuantSuffixes_StripsPrecisionAndQuantVariants(string input, string expected) {
        Assert.Equal(expected, ModelNormalizer.StripQuantSuffixes(input));
    }

    [Fact]
    public void BuildCanonicalKey_MatchesDotAndDashVersionSeparators() {
        string dotKey = ModelNormalizer.BuildCanonicalKey(MajorLab.Anthropic, "claude-sonnet-4.6");
        string dashKey = ModelNormalizer.BuildCanonicalKey(MajorLab.Anthropic, "claude-sonnet-4-6");

        Assert.Equal(dotKey, dashKey);
    }

    [Fact]
    public void BuildCanonicalKey_MatchesHyphenatedAndCompactDateSnapshots() {
        string hyphenated = ModelNormalizer.BuildCanonicalKey(MajorLab.OpenAI, "gpt-5-pro-2025-10-06");
        string compact = ModelNormalizer.BuildCanonicalKey(MajorLab.OpenAI, "gpt-5-pro-20251006");

        Assert.Equal(hyphenated, compact);
    }

    [Fact]
    public void BuildCanonicalKey_KeepsDatedSnapshotDistinctFromUndatedAlias() {
        string dated = ModelNormalizer.BuildCanonicalKey(MajorLab.Anthropic, "claude-haiku-4-5-20251001");
        string undated = ModelNormalizer.BuildCanonicalKey(MajorLab.Anthropic, "claude-haiku-4-5");

        Assert.NotEqual(dated, undated);
    }

    [Fact]
    public void BuildCanonicalKey_KeepsDifferentLabsDistinct() {
        string googleKey = ModelNormalizer.BuildCanonicalKey(MajorLab.Google, "model-1");
        string openAiKey = ModelNormalizer.BuildCanonicalKey(MajorLab.OpenAI, "model-1");

        Assert.NotEqual(googleKey, openAiKey);
    }

    [Theory]
    [InlineData("google", "gemini-4-neon", "Google")]
    [InlineData("vertex_ai-language-models", "gemini-4-neon", "Google")]
    [InlineData("z-ai", "glm-5.4", "Zai")]
    [InlineData("zai-org", "GLM-5.3-Flash", "Zai")]
    [InlineData("openrouter", "optimus-alpha", "Stealth")]
    [InlineData("openrouter", "auto", null)]
    [InlineData("openrouter", "free", null)]
    [InlineData("indie-lab", "cool-model-7b", null)]
    public void TryMapProvider_EnforcesMajorLabAndStealthRules(string provider, string slug, string? expectedLabName) {
        MajorLab? expected = expectedLabName != null ? Enum.Parse<MajorLab>(expectedLabName) : null;
        Assert.Equal(expected, ModelNormalizer.TryMapProvider(provider, slug));
    }
}
