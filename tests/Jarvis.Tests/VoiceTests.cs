using System.Net;
using System.Text;
using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Voice;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jarvis.Tests;

internal sealed class FakeSidecar : HttpMessageHandler
{
    public bool Stt = true, Tts = true, Wake = false;
    public List<(string Path, string? Token, string Body, string? ContentType)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Calls.Add((request.RequestUri!.AbsolutePath, request.Headers.TryGetValues("X-Voice-Token", out var t) ? t.Single() : null, body,
            request.Content?.Headers.ContentType?.MediaType));
        return request.RequestUri.AbsolutePath switch
        {
            "/health" => Json($$"""{"stt":{{(Stt ? "true" : "false")}},"tts":{{(Tts ? "true" : "false")}},"wake":{{(Wake ? "true" : "false")}},"detail":null}"""),
            "/stt" => Json("""{"text":"  what's on my calendar today  ","language":"en"}"""),
            "/tts" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x52, 0x49, 0x46, 0x46]) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
}

public class VoiceTests
{
    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private sealed class Monitor(VoiceOptions v) : IOptionsMonitor<VoiceOptions>
    {
        public VoiceOptions CurrentValue => v;
        public VoiceOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<VoiceOptions, string?> listener) => null;
    }

    private static (VoiceService, FakeSidecar) Create(bool enabled = true)
    {
        var sidecar = new FakeSidecar();
        var svc = new VoiceService(new Factory(sidecar), new Monitor(new VoiceOptions { Enabled = enabled, Token = "tok" }), TimeProvider.System, NullLogger<VoiceService>.Instance);
        return (svc, sidecar);
    }

    [Fact]
    public async Task Disabled_by_default_and_never_calls_the_sidecar()
    {
        var (svc, sidecar) = Create(enabled: false);
        var s = await svc.StatusAsync();
        Assert.False(s.Stt || s.Tts || s.Wake);
        Assert.Empty(sidecar.Calls);
        await Assert.ThrowsAsync<ToolException>(() => svc.SpeakAsync("hi", default));
    }

    [Fact]
    public async Task Transcribes_and_speaks_through_the_sidecar_with_the_token()
    {
        var (svc, sidecar) = Create();
        var text = await svc.TranscribeAsync(new MemoryStream([1, 2, 3]), "audio/webm;codecs=opus", "en", default);
        Assert.Equal("what's on my calendar today", text);
        var wav = await svc.SpeakAsync("**Hello** there. See [the docs](https://x.example).", default);
        Assert.Equal(4, wav.Length);

        Assert.Equal(1, sidecar.Calls.Count(c => c.Path == "/health")); // cached
        Assert.All(sidecar.Calls, c => Assert.Equal("tok", c.Token));
        var stt = sidecar.Calls.Single(c => c.Path == "/stt");
        Assert.Equal("multipart/form-data", stt.ContentType);
        Assert.Contains("filename=speech.webm", stt.Body);
        Assert.Contains("\"text\":\"Hello there. See the docs.\"", sidecar.Calls.Single(c => c.Path == "/tts").Body);
        Assert.Equal(new Uri("ws://127.0.0.1:8765/wake"), svc.WakeUri());
    }

    [Fact]
    public async Task Missing_engines_are_reported()
    {
        var (svc, sidecar) = Create();
        sidecar.Tts = false;
        Assert.False((await svc.StatusAsync()).Tts);
        await Assert.ThrowsAsync<ToolException>(() => svc.SpeakAsync("hi", default));
    }

    [Fact]
    public void Speech_text_drops_code_tables_links_and_markdown_and_is_shortened()
    {
        var md = "# Result\nHere is the fix:\n```csharp\nvar x = 1;\n```\n| a | b |\n|---|---|\n| 1 | 2 |\n- **Done** at https://example.com/x\n1. Next step";
        Assert.Equal("Result Here is the fix: (code shown on screen) Done at a link Next step", VoiceService.ForSpeech(md, 500));
        var longText = string.Join(" ", Enumerable.Repeat("This is a sentence.", 50));
        var spoken = VoiceService.ForSpeech(longText, 100);
        Assert.EndsWith("sentence. The rest is on screen.", spoken);
        Assert.True(spoken.Length < 140);
    }

    [Fact]
    public async Task Voice_turns_use_the_voice_route_and_a_short_reply_hint()
    {
        await using var h = await TaskHarness.CreateAsync();
        var chat = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ChatService>(h.Services);
        var convo = await chat.CreateAsync(TaskHarness.User);
        await foreach (var _ in chat.SendAsync(TaskHarness.User, convo.Id, "what time is it in Tokyo", new(), default, Jarvis.Core.Tasks.Intent.Chat, voice: true)) { }
        var req = h.Router.Requests.Last();
        Assert.Equal(LlmTaskType.Voice, req.TaskType);
        Assert.Contains("read aloud", req.Messages[0].Content);
    }
}
