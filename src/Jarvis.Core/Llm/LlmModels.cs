namespace Jarvis.Core.Llm;

/// <summary>Task types the router maps to ordered model lists (FR-R1).</summary>
/// <summary>Voice falls back to the Chat route when no Voice route is configured.</summary>
public enum LlmTaskType { Chat, Code, Plan, Summarise, Embed, Vision, Classify, Voice }

public sealed record LlmMessage(string Role, string Content)
{
    /// <summary>Images as data URIs (data:image/png;base64,...) for vision models.</summary>
    public IReadOnlyList<string>? Images { get; init; }

    public static LlmMessage System(string c) => new("system", c);
    public static LlmMessage User(string c) => new("user", c);
    public static LlmMessage Assistant(string c) => new("assistant", c);
}

public sealed record LlmRequest
{
    public required IReadOnlyList<LlmMessage> Messages { get; init; }
    public LlmTaskType TaskType { get; init; } = LlmTaskType.Chat;
    /// <summary>FR-R4: when true, only local providers are used.</summary>
    public bool PrivateMode { get; init; }
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    /// <summary>Optional explicit route ("provider:model" list) that overrides the configured one, e.g. an agent's model preferences.</summary>
    public IReadOnlyList<string>? RouteOverride { get; init; }
}

/// <summary>A piece of streamed output. The final chunk has <see cref="IsFinal"/> set and may carry usage.</summary>
public sealed record LlmChunk(string Text, bool IsFinal = false, int? PromptTokens = null, int? CompletionTokens = null);

/// <summary>A chunk emitted by the router, tagged with the provider/model that produced it.</summary>
public sealed record RoutedChunk(string Provider, string Model, LlmChunk Chunk);

public enum LlmErrorKind
{
    RateLimited,   // HTTP 429
    QuotaExceeded, // daily/monthly cap reached
    Timeout,
    Transient,     // 5xx, network failure
    Unauthorized,  // bad or missing key
    BadRequest,    // model id removed, invalid request
}

public sealed class LlmException(LlmErrorKind kind, string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public LlmErrorKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Thrown when every candidate on a route failed or was skipped.</summary>
public sealed class AllProvidersFailedException(IReadOnlyList<string> attempts)
    : Exception("No model provider could serve the request:\n" + string.Join("\n", attempts))
{
    public IReadOnlyList<string> Attempts { get; } = attempts;
}
