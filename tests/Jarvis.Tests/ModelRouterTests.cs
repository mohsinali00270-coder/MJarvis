using System.Diagnostics;
using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Jarvis.Tests;

public class ModelRouterTests
{
    private readonly FakeLlmClient _client = new();
    private readonly FakeCatalog _catalog = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly UsageTracker _usage;
    private readonly JarvisOptions _options = new();

    public ModelRouterTests() => _usage = new UsageTracker(_time);

    private ModelRouter Router() => new(_catalog, _client, _usage, new StaticMonitor(_options), NullLogger<ModelRouter>.Instance);

    private void Route(params string[] entries) => _options.Routing.Routes["Chat"] = entries.ToList();

    private static LlmRequest Req(bool privateMode = false) => new() { Messages = [LlmMessage.User("hi")], PrivateMode = privateMode };

    private static async Task<(string Text, List<RoutedChunk> Chunks)> Collect(IAsyncEnumerable<RoutedChunk> stream)
    {
        var list = new List<RoutedChunk>();
        await foreach (var c in stream) list.Add(c);
        return (string.Concat(list.Select(c => c.Chunk.Text)), list);
    }

    [Fact]
    public async Task Fails_over_on_429_to_the_next_provider_and_cools_down_the_first()
    {
        _catalog.Add("a").Add("b");
        Route("a:m1", "b:m2");
        _client.Behaviours["a"] = _ => FakeLlmClient.Fail(new LlmException(LlmErrorKind.RateLimited, "429", TimeSpan.FromSeconds(42)));
        _client.Behaviours["b"] = _ => FakeLlmClient.Reply("Hello", " world");

        var (text, chunks) = await Collect(Router().StreamAsync(Req()));

        Assert.Equal("Hello world", text);
        Assert.All(chunks, c => Assert.Equal("b", c.Provider));
        Assert.Equal("m2", chunks[0].Model);
        Assert.NotNull(_usage.Snapshot("a").CoolingDownUntil);
        Assert.True(_usage.ShouldSkip("a", new ProviderLimits(), out _));
    }

    [Fact]
    public async Task Failover_happens_within_two_seconds()
    {
        _catalog.Add("a").Add("b").Add("c");
        Route("a:x", "b:x", "c:x");
        _client.Behaviours["a"] = _ => FakeLlmClient.Fail(new LlmException(LlmErrorKind.Timeout, "timeout"));
        _client.Behaviours["b"] = _ => FakeLlmClient.Fail(new LlmException(LlmErrorKind.QuotaExceeded, "quota"));
        _client.Behaviours["c"] = _ => FakeLlmClient.Reply("ok");

        // Warm up JIT on an unrelated route so the timing below measures failover only.
        _catalog.Add("warm");
        _client.Behaviours["warm"] = _ => FakeLlmClient.Reply("w");
        await Collect(Router().StreamAsync(Req() with { RouteOverride = ["warm:x"] }));

        var sw = Stopwatch.StartNew();
        var (text, _) = await Collect(Router().StreamAsync(Req()));

        Assert.Equal("ok", text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Private_mode_uses_only_local_providers()
    {
        _catalog.Add("cloud").Add("ollama", isLocal: true, hasKey: false);
        Route("cloud:big", "ollama:small");
        _client.Behaviours["cloud"] = _ => FakeLlmClient.Reply("from cloud");
        _client.Behaviours["ollama"] = _ => FakeLlmClient.Reply("from local");

        var (text, _) = await Collect(Router().StreamAsync(Req(privateMode: true)));

        Assert.Equal("from local", text);
        Assert.DoesNotContain(_client.Calls, c => c.StartsWith("cloud"));
    }

    [Fact]
    public async Task Skips_cloud_provider_without_key_and_disabled_providers()
    {
        _catalog.Add("nokey", hasKey: false).Add("off", enabled: false).Add("good");
        Route("nokey:m", "off:m", "good:m");
        _client.Behaviours["good"] = _ => FakeLlmClient.Reply("ok");

        var (text, _) = await Collect(Router().StreamAsync(Req()));

        Assert.Equal("ok", text);
        Assert.Equal(["good:m"], _client.Calls);
    }

    [Fact]
    public async Task Skips_provider_before_it_hits_its_daily_cap()
    {
        _catalog.Add("capped", limits: new ProviderLimits { RequestsPerDay = 10 }).Add("spare");
        Route("capped:m", "spare:m");
        _client.Behaviours["capped"] = _ => FakeLlmClient.Reply("capped");
        _client.Behaviours["spare"] = _ => FakeLlmClient.Reply("spare");
        for (var i = 0; i < 9; i++) _usage.RecordRequest("capped"); // 90% of the cap

        var (text, _) = await Collect(Router().StreamAsync(Req()));

        Assert.Equal("spare", text);
    }

    [Fact]
    public async Task Throws_with_every_attempt_listed_when_all_fail()
    {
        _catalog.Add("a").Add("b", hasKey: false);
        Route("a:m", "b:m", "ghost:m", "broken-entry");
        _client.Behaviours["a"] = _ => FakeLlmClient.Fail(new LlmException(LlmErrorKind.Unauthorized, "401"));

        var ex = await Assert.ThrowsAsync<AllProvidersFailedException>(() => Collect(Router().StreamAsync(Req())));

        Assert.Equal(4, ex.Attempts.Count);
        Assert.Contains(ex.Attempts, a => a.Contains("Unauthorized"));
        Assert.Contains(ex.Attempts, a => a.Contains("no API key"));
        Assert.Contains(ex.Attempts, a => a.Contains("unknown provider"));
        Assert.Contains(ex.Attempts, a => a.Contains("invalid route entry"));
    }

    [Fact]
    public async Task Does_not_switch_provider_after_text_was_streamed()
    {
        _catalog.Add("a").Add("b");
        Route("a:m", "b:m");
        _client.Behaviours["a"] = _ => FakeLlmClient.FailAfter("partial", new LlmException(LlmErrorKind.Transient, "dropped"));
        _client.Behaviours["b"] = _ => FakeLlmClient.Reply("other");

        var received = new List<string>();
        await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var c in Router().StreamAsync(Req())) received.Add(c.Chunk.Text);
        });

        Assert.Equal(["partial"], received);
        Assert.DoesNotContain("b:m", _client.Calls);
    }

    [Fact]
    public async Task Records_requests_and_tokens()
    {
        _catalog.Add("a");
        Route("a:m");
        _client.Behaviours["a"] = _ => FakeLlmClient.Reply("x");

        await Collect(Router().StreamAsync(Req()));

        var snap = _usage.Snapshot("a");
        Assert.Equal(1, snap.RequestsToday);
        Assert.Equal(15, snap.TokensToday); // 10 prompt + 5 completion from the fake
    }

    [Fact]
    public async Task Route_override_beats_configured_route()
    {
        _catalog.Add("a").Add("b");
        Route("a:m");
        _client.Behaviours["b"] = _ => FakeLlmClient.Reply("agent route");

        var (text, _) = await Collect(Router().StreamAsync(Req() with { RouteOverride = ["b:special"] }));

        Assert.Equal("agent route", text);
        Assert.Equal(["b:special"], _client.Calls);
    }

    [Theory]
    [InlineData("ollama:gpt-oss:20b", "ollama", "gpt-oss:20b")]
    [InlineData("openrouter:meta-llama/llama-3.3-70b-instruct:free", "openrouter", "meta-llama/llama-3.3-70b-instruct:free")]
    [InlineData("groq:llama-3.3-70b-versatile", "groq", "llama-3.3-70b-versatile")]
    public void Parses_route_entries_at_the_first_colon(string entry, string provider, string model)
    {
        Assert.True(ModelRouter.TryParseEntry(entry, out var p, out var m));
        Assert.Equal(provider, p);
        Assert.Equal(model, m);
    }

    [Theory]
    [InlineData("nocolon")]
    [InlineData(":model")]
    [InlineData("provider:")]
    public void Rejects_bad_route_entries(string entry) => Assert.False(ModelRouter.TryParseEntry(entry, out _, out _));

    private sealed class StaticMonitor(JarvisOptions value) : IOptionsMonitor<JarvisOptions>
    {
        public JarvisOptions CurrentValue => value;
        public JarvisOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<JarvisOptions, string?> listener) => null;
    }
}
