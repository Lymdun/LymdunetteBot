using System.Net;
using System.Text;
using LymdunetteBot.Services.ModelDetector;
using LymdunetteBot.Services.ModelDetector.Sources;
using Xunit;

namespace LymdunetteBot.Tests;

public sealed class ModelDetectorSourceParserTests {
    [Fact]
    public void OpenRouterSource_ParsesMajorLabsStealthAndDeduplicatesVariants() {
        const string json = """
        {
          "data": [
            {
              "id": "google/gemini-nano-banana-3",
              "context_length": 1000000,
              "architecture": { "output_modalities": ["image", "text"] }
            },
            {
              "id": "google/gemini-nano-banana-3:free",
              "context_length": 1000000
            },
            {
              "id": "openrouter/quasar-alpha",
              "context_length": 200000
            },
            {
              "id": "openrouter/auto"
            },
            {
              "id": "indie-maker/random-7b"
            }
          ]
        }
        """;

        var source = new OpenRouterSource();
        List<DetectedModel> models = source.ParseModels(json);

        Assert.Equal(2, models.Count);
        DetectedModel google = Assert.Single(models, m => m.Lab == MajorLab.Google);
        Assert.Equal("gemini-nano-banana-3", google.DisplayId);
        Assert.Contains("image", google.Tags!);
        Assert.Contains("1M ctx", google.Tags!);

        DetectedModel stealth = Assert.Single(models, m => m.Lab == MajorLab.Stealth);
        Assert.Equal("quasar-alpha", stealth.DisplayId);
        Assert.Contains("stealth", stealth.Tags!);
    }

    [Fact]
    public async Task HuggingFaceOrgSource_PaginatesUntilWatermarkAndMarksIncompleteWhenCapHit() {
        const string page1Url = "https://huggingface.co/api/models?author=zai-org&sort=createdAt&direction=-1&limit=50";
        const string page2Url = "https://huggingface.co/api/models?author=zai-org&sort=createdAt&direction=-1&limit=50&cursor=page2";
        const string page3Url = "https://huggingface.co/api/models?author=zai-org&sort=createdAt&direction=-1&limit=50&cursor=page3";

        const string page1Json = """
        [
          { "id": "zai-org/GLM-5.4-BF16", "private": false },
          { "id": "zai-org/GLM-5.4", "private": false },
          { "id": "zai-org/secret-internal", "private": true }
        ]
        """;
        const string page2Json = """
        [
          { "id": "zai-org/GLM-5.3", "private": false }
        ]
        """;

        var handler = new StubHttpMessageHandler(req => {
            string url = req.RequestUri!.ToString();
            if (url == page1Url) {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(page1Json, Encoding.UTF8, "application/json")
                };
                resp.Headers.TryAddWithoutValidation("ETag", "\"hf-p1\"");
                resp.Headers.TryAddWithoutValidation("Link", $"<{page2Url}>; rel=\"next\"");
                return resp;
            }

            if (url == page2Url) {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(page2Json, Encoding.UTF8, "application/json")
                };
                resp.Headers.TryAddWithoutValidation("Link", $"<{page3Url}>; rel=\"next\"");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var rawHttp = new HttpClient(handler);
        var http = new ConditionalHttpClient(rawHttp);

        // Case 1: watermark hit on page 2 -> CompleteSnapshot containing GLM-5.4 (deduped from BF16) + GLM-5.3, without private repo.
        var source = new HuggingFaceOrgSource("zai-org", MajorLab.Zai, maxIncrementalPages: 3);
        var known = new HashSet<string>(["zai-org/GLM-5.3"], StringComparer.Ordinal);
        SourceFetchResult complete = await source.FetchAsync(http, null, known, CancellationToken.None);

        Assert.Equal(SourceFetchStatus.CompleteSnapshot, complete.Status);
        Assert.Equal("\"hf-p1\"", complete.NewETag);
        Assert.Equal(2, complete.Models.Count);
        Assert.Contains(complete.Models, m => m.DisplayId == "GLM-5.4");
        Assert.DoesNotContain(complete.Models, m => m.DisplayId.Contains("secret", StringComparison.OrdinalIgnoreCase));

        // Case 2: watermark NOT found within 2-page cap while rel="next" still exists -> IncompleteSnapshot!
        var cappedSource = new HuggingFaceOrgSource("zai-org", MajorLab.Zai, maxIncrementalPages: 2);
        var missingWatermark = new HashSet<string>(["zai-org/GLM-4.0"], StringComparer.Ordinal);
        SourceFetchResult incomplete = await cappedSource.FetchAsync(http, null, missingWatermark, CancellationToken.None);

        Assert.Equal(SourceFetchStatus.IncompleteSnapshot, incomplete.Status);
        Assert.Null(incomplete.NewETag);
    }

    [Fact]
    public void GitHubSdkEnumSource_ParsesPythonLiteralsAndGeminiTs() {
        const string anthropicPy = """
        ModelParam: TypeAlias = Union[
            Literal[
                "claude-opus-5-5",
                "claude-haiku-4-5-20251001",
                "not-a-claude-model"
            ],
            str,
        ]
        """;

        const string openAiPy = """
        ResponsesModel: TypeAlias = Union[
            str,
            Literal[
                "gpt-6.2-astra",
                "o3-pro-2025-06-10",
                "unrelated-enum"
            ],
        ]
        """;

        const string geminiTs = """
        export const DEFAULT = 'gemini-3.1-pro-preview';
        export const PLACEHOLDER = 'gemini-2.x';
        export const FLASH = "gemini-3-flash";
        """;

        IReadOnlyList<IModelSource> sdkSources = GitHubSdkEnumSource.CreateDefaultSources();
        var anthropic = (GitHubSdkEnumSource)sdkSources.Single(s => s.Key == "anthropic-sdk");
        var openAi = (GitHubSdkEnumSource)sdkSources.Single(s => s.Key == "openai-sdk-responses");
        var gemini = (GitHubSdkEnumSource)sdkSources.Single(s => s.Key == "gemini-cli-sdk");

        Assert.Equal(["claude-opus-5-5", "claude-haiku-4-5-20251001"], anthropic.ParseSource(anthropicPy).Select(m => m.DisplayId));
        Assert.Equal(["gpt-6.2-astra", "o3-pro-2025-06-10"], openAi.ParseSource(openAiPy).Select(m => m.DisplayId));
        Assert.Equal(["gemini-3.1-pro-preview", "gemini-3-flash"], gemini.ParseSource(geminiTs).Select(m => m.DisplayId));
    }

    [Fact]
    public void OfficialDocsAndWebSources_ExtractCleanModelIdsAndRejectAssets() {
        IReadOnlyList<IModelSource> docSources = OfficialDocsAndWebSource.CreateDefaultSources();

        var aiStudio = (OfficialDocsAndWebSource)docSources.Single(s => s.Key == "google-aistudio-html");
        List<DetectedModel> aiStudioModels = aiStudio.ParseDocument(
            """<script>const m=["gemini-4-neon","gemini-nano-banana-3","gemini-api","gemini-logo-2"];</script>""");
        Assert.Equal(["gemini-4-neon", "gemini-nano-banana-3"], aiStudioModels.Select(m => m.DisplayId));

        var openAiDocs = (OfficialDocsAndWebSource)docSources.Single(s => s.Key == "openai-docs");
        List<DetectedModel> openAiModels = openAiDocs.ParseDocument(
            "[GPT-6.2](/api/docs/models/gpt-6.2-astra.md) [All](/api/docs/models/all.md)");
        Assert.Equal(["gpt-6.2-astra"], openAiModels.Select(m => m.DisplayId));

        var deepSeekDocs = (OfficialDocsAndWebSource)docSources.Single(s => s.Key == "deepseek-docs");
        List<DetectedModel> deepSeekModels = deepSeekDocs.ParseDocument(
            """<img src="deepseek-social-card.jpeg"> <code>deepseek-v4-pro</code> <code>DeepSeek-V4.1-Flash-1017</code> deepseek-ai deepseek-harness.github.io""");
        Assert.Equal(["deepseek-v4-pro", "DeepSeek-V4.1-Flash-1017"], deepSeekModels.Select(m => m.DisplayId));

        var zaiDocs = (OfficialDocsAndWebSource)docSources.Single(s => s.Key == "zai-docs");
        List<DetectedModel> zaiModels = zaiDocs.ParseDocument("Use GLM-5.4, GLM-5.3-Flash, and glm-new.md");
        Assert.Equal(["GLM-5.4", "GLM-5.3-Flash"], zaiModels.Select(m => m.DisplayId));

        var xaiDocs = (OfficialDocsAndWebSource)docSources.Single(s => s.Key == "xai-docs");
        List<DetectedModel> xaiModels = xaiDocs.ParseDocument("`grok-4.7` and grok-4.6");
        Assert.Equal(["grok-4.7", "grok-4.6"], xaiModels.Select(m => m.DisplayId));
    }

    [Fact]
    public void ModelsDevSource_ParsesMajorLabsAndSkipsNonMajor() {
        const string json = """
        {
          "bytedance-seed/seedance-2.5": {
            "modalities": { "output": ["video"] }
          },
          "unknown-org/tiny-1b": {
            "modalities": { "output": ["text"] }
          }
        }
        """;

        var source = new ModelsDevSource();
        List<DetectedModel> models = source.ParseModels(json);

        DetectedModel model = Assert.Single(models);
        Assert.Equal(MajorLab.ByteDance, model.Lab);
        Assert.Equal("seedance-2.5", model.DisplayId);
        Assert.Contains("video", model.Tags!);
    }

    [Fact]
    public void LiteLlmCatalogSource_AllowsOnlyFirstPartyProvidersAndExcludesResellersAndEmbeddings() {
        const string json = """
        {
          "sample_spec": { "litellm_provider": "openai" },
          "bedrock/anthropic.claude-opus-5": { "litellm_provider": "bedrock", "mode": "chat" },
          "azure/gpt-6": { "litellm_provider": "azure", "mode": "chat" },
          "openai/text-embedding-3-large": { "litellm_provider": "openai", "mode": "embedding" },
          "us.anthropic/claude-opus-5": { "litellm_provider": "anthropic", "mode": "chat" },
          "anthropic/claude-opus-5-5": { "litellm_provider": "anthropic", "mode": "chat" },
          "vertex_ai/claude-sonnet-4-6": { "litellm_provider": "vertex_ai-language-models", "mode": "chat" },
          "gemini/gemini-nano-banana-3": { "litellm_provider": "gemini", "mode": "image_generation" }
        }
        """;

        var source = new LiteLlmCatalogSource();
        List<DetectedModel> models = source.ParseCatalog(json);

        Assert.Equal(3, models.Count);
        Assert.Contains(models, m => m.Lab == MajorLab.Anthropic && m.DisplayId == "claude-opus-5-5");
        Assert.Contains(models, m => m.Lab == MajorLab.Anthropic && m.DisplayId == "claude-sonnet-4-6");
        Assert.Contains(models, m => m.Lab == MajorLab.Google && m.DisplayId == "gemini-nano-banana-3" && m.Tags!.Contains("image-generation"));
    }

    sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            return Task.FromResult(responder(request));
        }
    }
}
