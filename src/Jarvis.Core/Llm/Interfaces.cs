namespace Jarvis.Core.Llm;

/// <summary>Resolved connection details for one provider at call time. The API key is decrypted only here.</summary>
public sealed record ProviderEndpoint(string Name, string BaseUrl, string? ApiKey, TimeSpan Timeout, bool StreamUsage = true);

/// <summary>An OpenAI Chat Completions-compatible client (Ollama, Gemini, Groq, OpenRouter, Cerebras, Mistral...).</summary>
public interface ILlmClient
{
    IAsyncEnumerable<LlmChunk> StreamAsync(ProviderEndpoint endpoint, string model, LlmRequest request, CancellationToken ct = default);

    /// <summary>OpenAI-compatible /embeddings.</summary>
    Task<float[][]> EmbedAsync(ProviderEndpoint endpoint, string model, IReadOnlyList<string> inputs, CancellationToken ct = default);
}

public interface IModelRouter
{
    IAsyncEnumerable<RoutedChunk> StreamAsync(LlmRequest request, CancellationToken ct = default);
}

public sealed record EmbeddingRequest
{
    public required IReadOnlyList<string> Inputs { get; init; }
    public bool PrivateMode { get; init; }
    /// <summary>Pin a model ("provider:model"), e.g. to embed a query with the model its documents used.</summary>
    public IReadOnlyList<string>? RouteOverride { get; init; }
}

/// <summary>Vectors in input order, and the "provider:model" that made them.</summary>
public sealed record EmbeddingResult(IReadOnlyList<float[]> Vectors, string Model);

/// <summary>FR-M1: embeddings through the Embed route (local nomic-embed-text by default), with the same failover rules.</summary>
public interface IEmbeddingRouter
{
    Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default);
}

/// <summary>Per-provider usage limits (FR-R3). Zero means unlimited.</summary>
public sealed record ProviderLimits
{
    public int RequestsPerMinute { get; init; }
    public int RequestsPerDay { get; init; }
    public long TokensPerMinute { get; init; }
    public long TokensPerDay { get; init; }
}

public sealed record UsageSnapshot(
    string Provider, int RequestsLastMinute, long TokensLastMinute,
    int RequestsToday, long TokensToday, DateTime? CoolingDownUntil);

public interface IUsageTracker
{
    /// <summary>True if the provider is close enough to a cap, or cooling down, that it should be skipped.</summary>
    bool ShouldSkip(string provider, ProviderLimits limits, out string reason);
    void RecordRequest(string provider);
    void RecordTokens(string provider, long tokens);
    void CoolDown(string provider, TimeSpan duration);
    UsageSnapshot Snapshot(string provider);
}
