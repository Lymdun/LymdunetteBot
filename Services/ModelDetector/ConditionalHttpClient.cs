using System.Net;
using System.Net.Http.Headers;

namespace LymdunetteBot.Services.ModelDetector;

internal sealed record ConditionalHttpResponse(
    bool NotModified,
    string? Content,
    string? ETag,
    string? LinkHeader = null);

internal sealed class ConditionalHttpClient(HttpClient httpClient) {
    internal async Task<ConditionalHttpResponse> GetStringAsync(
        string url,
        string? etag,
        CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json, text/plain, text/markdown, text/html;q=0.9, */*;q=0.8");

        if (!string.IsNullOrWhiteSpace(etag)) {
            if (EntityTagHeaderValue.TryParse(etag, out EntityTagHeaderValue? parsedTag)) {
                request.Headers.IfNoneMatch.Add(parsedTag);
            } else {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }
        } else {
            request.Headers.CacheControl = new CacheControlHeaderValue {
                NoCache = true
            };
        }

        using HttpResponseMessage response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotModified) {
            string? returnedTag = response.Headers.ETag?.ToString() ?? etag;
            return new ConditionalHttpResponse(true, null, returnedTag);
        }

        if (!response.IsSuccessStatusCode) {
            throw new HttpRequestException(
                $"GET {url} returned {(int)response.StatusCode} ({response.ReasonPhrase})",
                null,
                response.StatusCode);
        }

        string content = await response.Content.ReadAsStringAsync(cancellationToken);
        string? newTag = response.Headers.ETag?.ToString();
        string? linkHeader = response.Headers.TryGetValues("Link", out IEnumerable<string>? links)
            ? string.Join(", ", links)
            : null;
        return new ConditionalHttpResponse(false, content, newTag, linkHeader);
    }
}
