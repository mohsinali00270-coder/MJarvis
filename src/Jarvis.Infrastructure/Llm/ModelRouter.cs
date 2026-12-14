using System.Runtime.CompilerServices;
using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Llm;

/// <summary>
/// Routes each request through an ordered list of "provider:model" candidates (FR-R1).
/// A candidate is skipped when it is disabled, has no key, is blocked by private mode (FR-R4)
/// or is near its quota (FR-R3). On 429 / quota / timeout / 5xx before the first token,
/// the next candidate is tried immediately, with no back-off delay (FR-R2).
/// </summary>
public sealed class ModelRouter(
    IProviderCatalog catalog,
    ILlmClient client,
    IUsageTracker usage,
    IOptionsMonitor<JarvisOptions> options,
    ILogger<ModelRouter> logger) : IModelRouter, IEmbeddingRouter
{
    public async IAsyncEnumerable<RoutedChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var providers = await catalog.GetAsync(ct);
        var routing = options.CurrentValue.Routing;
        var route = ResolveRoute(request, routing);
        var attempts = new List<string>();

        foreach (var entry in route)
        {
            if (!TryParseEntry(entry, out var providerName, out var model))
            {
                attempts.Add($"{entry}: invalid route entry (expected provider:model)");
                continue;
            }
            if (!providers.TryGetValue(providerName, out var p)) { attempts.Add($"{entry}: unknown provider"); continue; }
            if (!p.Enabled) { attempts.Add($"{entry}: provider disabled"); continue; }
            if (request.PrivateMode && !p.IsLocal) { attempts.Add($"{entry}: blocked by private mode"); continue; }
            if (!p.IsLocal && !p.HasKey) { attempts.Add($"{entry}: no API key configured"); continue; }
            if (usage.ShouldSkip(p.Name, p.Limits, out var reason)) { attempts.Add($"{entry}: skipped, {reason}"); continue; }

            usage.RecordRequest(p.Name);
            await using var stream = client.StreamAsync(p.Endpoint, model, request, ct).GetAsyncEnumerator(ct);

            // Fail over only before the first chunk; once text reaches the user we cannot splice providers.
            bool hasFirst;
            try
            {
                hasFirst = await stream.MoveNextAsync();
            }
            catch (LlmException ex)
            {
                HandleFailure(p.Name, ex, routing);
                attempts.Add($"{entry}: {ex.Kind} - {Trim(ex.Message)}");
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Provider {Provider} failed unexpectedly", p.Name);
                usage.CoolDown(p.Name, TimeSpan.FromSeconds(10));
                attempts.Add($"{entry}: {ex.GetType().Name} - {Trim(ex.Message)}");
                continue;
            }

            if (attempts.Count > 0)
                logger.LogInformation("Router fell back to {Entry} after: {Attempts}", entry, string.Join(" | ", attempts));

            long completionChars = 0;
            var chunk = hasFirst ? stream.Current : new LlmChunk("", IsFinal: true);
            while (true)
            {
                completionChars += chunk.Text.Length;
                if (chunk.IsFinal)
                {
                    int promptTokens = chunk.PromptTokens ?? EstimateTokens(request.Messages.Sum(m => (long)m.Content.Length));
                    int completionTokens = chunk.CompletionTokens ?? EstimateTokens(completionChars);
                    usage.RecordTokens(p.Name, promptTokens + completionTokens);
                    yield return new RoutedChunk(p.Name, model, chunk with { PromptTokens = promptTokens, CompletionTokens = completionTokens });
                    yield break;
                }
                yield return new RoutedChunk(p.Name, model, chunk);
                if (!await stream.MoveNextAsync())
                {
                    chunk = new LlmChunk("", IsFinal: true);
                    continue;
                }
                chunk = stream.Current;
            }
        }

        logger.LogWarning("All providers failed for {TaskType}: {Attempts}", request.TaskType, string.Join(" | ", attempts));
        throw new AllProvidersFailedException(attempts);
    }

    /// <summary>Embeddings with the same candidate rules and failover as chat (FR-R1–R4). Inputs are sent in batches of 32.</summary>
    public async Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default)
    {
        var providers = await catalog.GetAsync(ct);
        var routing = options.CurrentValue.Routing;
        IReadOnlyList<string> route = request.RouteOverride is { Count: > 0 } o ? o
            : routing.Routes.TryGetValue("Embed", out var r) ? r : [];
        var attempts = new List<string>();

        foreach (var entry in route)
        {
            if (!TryParseEntry(entry, out var providerName, out var model)) { attempts.Add($"{entry}: invalid route entry"); continue; }
            if (!providers.TryGetValue(providerName, out var p)) { attempts.Add($"{entry}: unknown provider"); continue; }
            if (!p.Enabled) { attempts.Add($"{entry}: provider disabled"); continue; }
            if (request.PrivateMode && !p.IsLocal) { attempts.Add($"{entry}: blocked by private mode"); continue; }
            if (!p.IsLocal && !p.HasKey) { attempts.Add($"{entry}: no API key configured"); continue; }
            if (usage.ShouldSkip(p.Name, p.Limits, out var reason)) { attempts.Add($"{entry}: skipped, {reason}"); continue; }

            try
            {
                var vectors = new List<float[]>(request.Inputs.Count);
                foreach (var batch in request.Inputs.Chunk(32))
                {
                    usage.RecordRequest(p.Name);
                    vectors.AddRange(await client.EmbedAsync(p.Endpoint, model, batch, ct));
                    usage.RecordTokens(p.Name, EstimateTokens(batch.Sum(b => (long)b.Length)));
                }
                return new EmbeddingResult(vectors, $"{p.Name}:{model}");
            }
            catch (LlmException ex)
            {
                HandleFailure(p.Name, ex, routing);
                attempts.Add($"{entry}: {ex.Kind} - {Trim(ex.Message)}");
            }
        }
        throw new AllProvidersFailedException(attempts);
    }

    internal static IReadOnlyList<string> ResolveRoute(LlmRequest request, RoutingOptions routing)
    {
        if (request.RouteOverride is { Count: > 0 } o) return o;
        var key = request.TaskType.ToString();
        if (routing.Routes.TryGetValue(key, out var list) && list.Count > 0) return list;
        return routing.Routes.TryGetValue("Chat", out var chat) ? chat : [];
    }

    /// <summary>Splits at the first ':' only, because model IDs such as "gpt-oss:20b" contain colons.</summary>
    internal static bool TryParseEntry(string entry, out string provider, out string model)
    {
        var i = entry.IndexOf(':');
        if (i <= 0 || i == entry.Length - 1) { provider = model = ""; return false; }
        provider = entry[..i].Trim();
        model = entry[(i + 1)..].Trim();
        return provider.Length > 0 && model.Length > 0;
    }

    private void HandleFailure(string provider, LlmException ex, RoutingOptions routing)
    {
        var cooldown = ex.Kind switch
        {
            LlmErrorKind.RateLimited => ex.RetryAfter ?? TimeSpan.FromSeconds(routing.RateLimitCooldownSeconds),
            LlmErrorKind.QuotaExceeded => ex.RetryAfter ?? TimeSpan.FromHours(1),
            LlmErrorKind.Unauthorized => TimeSpan.FromMinutes(10),
            LlmErrorKind.Timeout or LlmErrorKind.Transient => TimeSpan.FromSeconds(10),
            _ => TimeSpan.Zero, // BadRequest is usually model-specific; other models on this provider may work.
        };
        if (cooldown > TimeSpan.FromHours(6)) cooldown = TimeSpan.FromHours(6);
        if (cooldown > TimeSpan.Zero) usage.CoolDown(provider, cooldown);
        logger.LogWarning("Provider {Provider} failed ({Kind}); cooling down {Cooldown}", provider, ex.Kind, cooldown);
    }

    private static int EstimateTokens(long chars) => (int)Math.Min(int.MaxValue, (chars + 3) / 4);
    private static string Trim(string s) => s.Length > 200 ? s[..200] + "..." : s;
}
