using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Llm;

namespace Jarvis.Tests;

public class OpenAiCompatibleClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : this((r, _) => respond(r)) { }

        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return await respond(request, ct);
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static readonly ProviderEndpoint Endpoint = new("groq", "https://api.example/v1/", "secret-key", TimeSpan.FromSeconds(5));
    private static readonly LlmRequest Request = new() { Messages = [LlmMessage.System("sys"), LlmMessage.User("hi")], Temperature = 0.2 };

    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
    };

    [Fact]
    public async Task Streams_deltas_and_usage_from_sse()
    {
        var sse = """
            data: {"choices":[{"delta":{"role":"assistant"}}]}

            data: {"choices":[{"delta":{"content":"Hel"}}]}

            : keep-alive
            data: {"choices":[{"delta":{"content":"lo"}}]}

            data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":2}}

            data: [DONE]

            """;
        var handler = new StubHandler(_ => Task.FromResult(Sse(sse)));
        var client = new OpenAiCompatibleClient(new Factory(handler));

        var chunks = new List<LlmChunk>();
        await foreach (var c in client.StreamAsync(Endpoint, "llama", Request)) chunks.Add(c);

        Assert.Equal("Hello", string.Concat(chunks.Select(c => c.Text)));
        var last = chunks[^1];
        Assert.True(last.IsFinal);
        Assert.Equal(12, last.PromptTokens);
        Assert.Equal(2, last.CompletionTokens);

        Assert.Equal("https://api.example/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        var body = JsonNode.Parse(handler.LastBody!)!;
        Assert.Equal("llama", body["model"]!.GetValue<string>());
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.True(body["stream_options"]!["include_usage"]!.GetValue<bool>());
        Assert.Equal(2, body["messages"]!.AsArray().Count);
    }

    [Fact]
    public async Task Maps_429_to_rate_limited_with_retry_after()
    {
        var handler = new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":\"slow down\"}") };
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return Task.FromResult(r);
        });
        var client = new OpenAiCompatibleClient(new Factory(handler));

        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(Endpoint, "m", Request)) { }
        });
        Assert.Equal(LlmErrorKind.RateLimited, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(12), ex.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":{\"message\":\"Resource has been exhausted (e.g. check quota).\"}}", LlmErrorKind.QuotaExceeded)]
    [InlineData(HttpStatusCode.Unauthorized, "bad key", LlmErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound, "model not found", LlmErrorKind.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "overloaded", LlmErrorKind.Transient)]
    public async Task Maps_http_errors(HttpStatusCode status, string body, LlmErrorKind expected)
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }));
        var client = new OpenAiCompatibleClient(new Factory(handler));

        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(Endpoint, "m", Request)) { }
        });
        Assert.Equal(expected, ex.Kind);
        Assert.DoesNotContain("secret-key", ex.Message);
    }

    [Fact]
    public async Task Times_out_when_headers_do_not_arrive()
    {
        var handler = new StubHandler(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(10), ct); return Sse(""); });
        var client = new OpenAiCompatibleClient(new Factory(handler));
        var fast = Endpoint with { Timeout = TimeSpan.FromMilliseconds(100) };

        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(fast, "m", Request)) { }
        });
        Assert.Equal(LlmErrorKind.Timeout, ex.Kind);
    }

    [Fact]
    public async Task Error_object_inside_the_stream_becomes_an_exception()
    {
        var handler = new StubHandler(_ => Task.FromResult(Sse("data: {\"error\":{\"message\":\"upstream died\"}}\n\n")));
        var client = new OpenAiCompatibleClient(new Factory(handler));

        var ex = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(Endpoint, "m", Request)) { }
        });
        Assert.Contains("upstream died", ex.Message);
    }

    [Fact]
    public void Omits_stream_options_when_disabled()
    {
        var body = JsonNode.Parse(OpenAiCompatibleClient.BuildBody("m", Request, streamUsage: false))!;
        Assert.Null(body["stream_options"]);
        Assert.Equal(0.2, body["temperature"]!.GetValue<double>());
    }
}
