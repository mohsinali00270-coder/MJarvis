using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core.Llm;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// One streaming client for every provider that speaks OpenAI Chat Completions
/// (Ollama /v1, Gemini /v1beta/openai, Groq, OpenRouter, Cerebras, Mistral, GitHub Models).
/// </summary>
public sealed class OpenAiCompatibleClient(IHttpClientFactory httpFactory) : ILlmClient
{
    public const string HttpClientName = "llm";

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        ProviderEndpoint endpoint, string model, LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var http = httpFactory.CreateClient(HttpClientName);
        using var msg = new HttpRequestMessage(HttpMethod.Post, endpoint.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(BuildBody(model, request, endpoint.StreamUsage), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
        msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // The timeout covers connect + response headers (time to first byte). Streaming afterwards is unbounded.
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(endpoint.Timeout);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, $"{endpoint.Name}: no response within {endpoint.Timeout.TotalSeconds:0}s");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Transient, $"{endpoint.Name}: {ex.Message}", inner: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await MapErrorAsync(endpoint.Name, response, ct);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            int? promptTokens = null, completionTokens = null;

            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line.AsSpan(5).Trim().ToString();
                if (data == "[DONE]") break;

                var (text, pt, ctok, error) = ParseChunk(data);
                if (error is not null)
                    throw new LlmException(LlmErrorKind.Transient, $"{endpoint.Name}: {error}");
                promptTokens = pt ?? promptTokens;
                completionTokens = ctok ?? completionTokens;
                if (!string.IsNullOrEmpty(text))
                    yield return new LlmChunk(text);
            }

            yield return new LlmChunk("", IsFinal: true, promptTokens, completionTokens);
        }
    }

    internal static string BuildBody(string model, LlmRequest request, bool streamUsage)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = new JsonArray(request.Messages.Select(MessageJson).ToArray()),
        };
        if (streamUsage) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (request.Temperature is { } t) body["temperature"] = t;
        if (request.MaxTokens is { } mt) body["max_tokens"] = mt;
        return body.ToJsonString();
    }

    internal static (string? Text, int? PromptTokens, int? CompletionTokens, string? Error) ParseChunk(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException) { return (null, null, null, null); } // ignore keep-alive noise

        if (node?["error"] is { } err)
            return (null, null, null, err["message"]?.GetValue<string>() ?? err.ToJsonString());

        string? text = null;
        if (node?["choices"] is JsonArray { Count: > 0 } choices)
            text = choices[0]?["delta"]?["content"]?.GetValue<string>();

        var usage = node?["usage"];
        int? pt = usage?["prompt_tokens"]?.GetValue<int>();
        int? ctok = usage?["completion_tokens"]?.GetValue<int>();
        return (text, pt, ctok, null);
    }

    /// <summary>Plain text content, or the multi-part form (text + image_url) when the message carries images.</summary>
    private static JsonNode MessageJson(LlmMessage m)
    {
        if (m.Images is not { Count: > 0 } images)
            return new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
        var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = m.Content } };
        foreach (var url in images)
            parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } });
        return new JsonObject { ["role"] = m.Role, ["content"] = parts };
    }

    public async Task<float[][]> EmbedAsync(ProviderEndpoint endpoint, string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        var http = httpFactory.CreateClient(HttpClientName);
        var body = new JsonObject { ["model"] = model, ["input"] = new JsonArray(inputs.Select(i => (JsonNode)i).ToArray()) };
        using var msg = new HttpRequestMessage(HttpMethod.Post, endpoint.BaseUrl.TrimEnd('/') + "/embeddings")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(endpoint.Timeout * 2);
        HttpResponseMessage response;
        try { response = await http.SendAsync(msg, cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrorKind.Timeout, $"{endpoint.Name}: embeddings timed out");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException(LlmErrorKind.Transient, $"{endpoint.Name}: {ex.Message}", inner: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode) throw await MapErrorAsync(endpoint.Name, response, ct);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            if (json?["data"] is not JsonArray data || data.Count != inputs.Count)
                throw new LlmException(LlmErrorKind.BadRequest, $"{endpoint.Name}: unexpected embeddings response");
            // "index" gives the input position; fall back to response order.
            var result = new float[inputs.Count][];
            for (var i = 0; i < data.Count; i++)
            {
                var item = data[i]!;
                var idx = item["index"]?.GetValue<int>() ?? i;
                result[idx] = item["embedding"]!.AsArray().Select(v => v!.GetValue<float>()).ToArray();
            }
            return result;
        }
    }

    private static async Task<LlmException> MapErrorAsync(string provider, HttpResponseMessage r, CancellationToken ct)
    {
        string body;
        try { body = await r.Content.ReadAsStringAsync(ct); }
        catch { body = ""; }
        if (body.Length > 500) body = body[..500];

        var looksLikeQuota = body.Contains("quota", StringComparison.OrdinalIgnoreCase)
                             || body.Contains("exhausted", StringComparison.OrdinalIgnoreCase)
                             || body.Contains("daily", StringComparison.OrdinalIgnoreCase);
        var retryAfter = r.Headers.RetryAfter switch
        {
            { Delta: { } d } => d,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => (TimeSpan?)null,
        };
        var text = $"{provider}: HTTP {(int)r.StatusCode} {body}";

        return r.StatusCode switch
        {
            HttpStatusCode.TooManyRequests when looksLikeQuota => new LlmException(LlmErrorKind.QuotaExceeded, text, retryAfter),
            HttpStatusCode.TooManyRequests => new LlmException(LlmErrorKind.RateLimited, text, retryAfter),
            HttpStatusCode.PaymentRequired => new LlmException(LlmErrorKind.QuotaExceeded, text, retryAfter),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new LlmException(LlmErrorKind.Unauthorized, text),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => new LlmException(LlmErrorKind.Timeout, text),
            >= HttpStatusCode.InternalServerError => new LlmException(LlmErrorKind.Transient, text, retryAfter),
            _ => new LlmException(LlmErrorKind.BadRequest, text),
        };
    }
}
