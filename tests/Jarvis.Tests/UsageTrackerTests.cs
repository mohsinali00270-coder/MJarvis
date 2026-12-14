using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Llm;
using Microsoft.Extensions.Time.Testing;

namespace Jarvis.Tests;

public class UsageTrackerTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 23, 58, 0, TimeSpan.Zero));

    [Fact]
    public void Skips_at_ninety_percent_of_requests_per_minute_and_recovers_after_a_minute()
    {
        var t = new UsageTracker(_time);
        var limits = new ProviderLimits { RequestsPerMinute = 10 };
        for (var i = 0; i < 8; i++) t.RecordRequest("groq");
        Assert.False(t.ShouldSkip("groq", limits, out _));

        t.RecordRequest("groq");
        Assert.True(t.ShouldSkip("groq", limits, out var reason));
        Assert.Contains("minute", reason);

        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.False(t.ShouldSkip("groq", limits, out _));
    }

    [Fact]
    public void Daily_counters_reset_at_utc_midnight()
    {
        var t = new UsageTracker(_time);
        var limits = new ProviderLimits { RequestsPerDay = 2 };
        t.RecordRequest("or");
        t.RecordRequest("or");
        Assert.True(t.ShouldSkip("or", limits, out _));

        _time.Advance(TimeSpan.FromMinutes(3)); // past midnight
        Assert.False(t.ShouldSkip("or", limits, out _));
        Assert.Equal(0, t.Snapshot("or").RequestsToday);
    }

    [Fact]
    public void Token_per_day_cap_is_enforced()
    {
        var t = new UsageTracker(_time);
        t.RecordTokens("cerebras", 950_000);
        Assert.True(t.ShouldSkip("cerebras", new ProviderLimits { TokensPerDay = 1_000_000 }, out var reason));
        Assert.Contains("token/day", reason);
    }

    [Fact]
    public void Cool_down_expires()
    {
        var t = new UsageTracker(_time);
        t.CoolDown("gemini", TimeSpan.FromSeconds(30));
        Assert.True(t.ShouldSkip("gemini", new ProviderLimits(), out _));
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.False(t.ShouldSkip("gemini", new ProviderLimits(), out _));
        Assert.Null(t.Snapshot("gemini").CoolingDownUntil);
    }

    [Fact]
    public void Zero_limits_mean_unlimited()
    {
        var t = new UsageTracker(_time);
        for (var i = 0; i < 1000; i++) t.RecordRequest("ollama");
        Assert.False(t.ShouldSkip("ollama", new ProviderLimits(), out _));
    }

    [Fact]
    public void Seed_restores_todays_totals_only()
    {
        var t = new UsageTracker(_time);
        t.Seed("groq", DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime), 40, 1234);
        t.Seed("old", new DateOnly(2026, 1, 1), 99, 99);
        Assert.Equal(40, t.Snapshot("groq").RequestsToday);
        Assert.Equal(0, t.Snapshot("old").RequestsToday);
    }
}
