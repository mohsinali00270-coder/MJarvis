using System.Collections.Concurrent;
using Jarvis.Core.Llm;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// FR-R3: tracks requests and tokens per provider per minute (sliding window) and per day (UTC),
/// plus cool-downs after rate-limit errors. Daily totals are persisted by <see cref="UsagePersistenceService"/>.
/// </summary>
public sealed class UsageTracker(TimeProvider time, double skipThreshold = 0.9) : IUsageTracker
{
    private sealed class State
    {
        public readonly object Gate = new();
        public readonly Queue<(DateTimeOffset At, long Tokens, bool IsRequest)> Window = new();
        public DateOnly Day;
        public int RequestsToday;
        public long TokensToday;
        public DateTimeOffset? CoolingDownUntil;
    }

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);

    public double SkipThreshold { get; set; } = skipThreshold;

    private State Get(string provider) => _states.GetOrAdd(provider, _ => new State { Day = Today() });
    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    private void Roll(State s)
    {
        var now = time.GetUtcNow();
        while (s.Window.Count > 0 && now - s.Window.Peek().At >= TimeSpan.FromMinutes(1)) s.Window.Dequeue();
        var today = Today();
        if (s.Day != today) { s.Day = today; s.RequestsToday = 0; s.TokensToday = 0; }
        if (s.CoolingDownUntil is { } until && until <= now) s.CoolingDownUntil = null;
    }

    public bool ShouldSkip(string provider, ProviderLimits limits, out string reason)
    {
        var s = Get(provider);
        lock (s.Gate)
        {
            Roll(s);
            if (s.CoolingDownUntil is { } until)
            {
                reason = $"cooling down until {until:HH:mm:ss} UTC";
                return true;
            }
            int rpm = s.Window.Count(e => e.IsRequest);
            long tpm = s.Window.Sum(e => e.Tokens);
            if (Near(rpm, limits.RequestsPerMinute)) { reason = $"near request/minute cap ({rpm}/{limits.RequestsPerMinute})"; return true; }
            if (Near(tpm, limits.TokensPerMinute)) { reason = $"near token/minute cap ({tpm}/{limits.TokensPerMinute})"; return true; }
            if (Near(s.RequestsToday, limits.RequestsPerDay)) { reason = $"near request/day cap ({s.RequestsToday}/{limits.RequestsPerDay})"; return true; }
            if (Near(s.TokensToday, limits.TokensPerDay)) { reason = $"near token/day cap ({s.TokensToday}/{limits.TokensPerDay})"; return true; }
        }
        reason = "";
        return false;
    }

    // Skip once usage reaches SkipThreshold of the cap, so a provider is left before it starts returning 429s.
    private bool Near(long used, long cap) => cap > 0 && used >= Math.Max(1, (long)Math.Floor(cap * SkipThreshold));

    public void RecordRequest(string provider)
    {
        var s = Get(provider);
        lock (s.Gate)
        {
            Roll(s);
            s.Window.Enqueue((time.GetUtcNow(), 0, true));
            s.RequestsToday++;
        }
    }

    public void RecordTokens(string provider, long tokens)
    {
        if (tokens <= 0) return;
        var s = Get(provider);
        lock (s.Gate)
        {
            Roll(s);
            s.Window.Enqueue((time.GetUtcNow(), tokens, false));
            s.TokensToday += tokens;
        }
    }

    public void CoolDown(string provider, TimeSpan duration)
    {
        var s = Get(provider);
        lock (s.Gate)
        {
            var until = time.GetUtcNow() + duration;
            if (s.CoolingDownUntil is null || until > s.CoolingDownUntil) s.CoolingDownUntil = until;
        }
    }

    public UsageSnapshot Snapshot(string provider)
    {
        var s = Get(provider);
        lock (s.Gate)
        {
            Roll(s);
            return new UsageSnapshot(provider,
                s.Window.Count(e => e.IsRequest), s.Window.Sum(e => e.Tokens),
                s.RequestsToday, s.TokensToday, s.CoolingDownUntil?.UtcDateTime);
        }
    }

    /// <summary>Restores today's totals after a restart.</summary>
    public void Seed(string provider, DateOnly day, int requests, long tokens)
    {
        var s = Get(provider);
        lock (s.Gate)
        {
            if (day != Today()) return;
            s.Day = day;
            s.RequestsToday = Math.Max(s.RequestsToday, requests);
            s.TokensToday = Math.Max(s.TokensToday, tokens);
        }
    }

    public IReadOnlyCollection<string> KnownProviders => _states.Keys.ToArray();
}
