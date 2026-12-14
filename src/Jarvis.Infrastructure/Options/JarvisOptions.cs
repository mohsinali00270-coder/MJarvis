using Jarvis.Core.Llm;

namespace Jarvis.Infrastructure.Options;

/// <summary>Bound from "Jarvis:Providers". Model IDs and limits live in config, not code (FR-R5).</summary>
public sealed class ProviderConfig
{
    public string BaseUrl { get; set; } = "";
    /// <summary>Environment variable that holds the API key, e.g. GROQ_API_KEY. A key saved in Settings takes precedence.</summary>
    public string? ApiKeyEnv { get; set; }
    public bool IsLocal { get; set; }
    /// <summary>SEC-9 / FR-R4: the free tier may use prompts for training. Private mode blocks these.</summary>
    public bool TrainsOnData { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Time allowed until the response headers arrive. After that the stream is read without a deadline.</summary>
    public int TimeoutSeconds { get; set; } = 30;
    /// <summary>Send stream_options.include_usage. Turn off for providers that reject unknown fields.</summary>
    public bool StreamUsage { get; set; } = true;
    public ProviderLimits Limits { get; set; } = new();
    public string? Notes { get; set; }
}

/// <summary>Bound from "Jarvis:Routing".</summary>
public sealed class RoutingOptions
{
    /// <summary>Task type (chat, code, plan, summarise, embed, vision) -> ordered list of "provider:model" (FR-R1).</summary>
    public Dictionary<string, List<string>> Routes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Skip a provider once usage reaches this fraction of a cap (FR-R3).</summary>
    public double SkipThreshold { get; set; } = 0.9;
    /// <summary>Default cool-down after a 429 when the provider sends no Retry-After header.</summary>
    public int RateLimitCooldownSeconds { get; set; } = 30;
}

public sealed class JarvisOptions
{
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public RoutingOptions Routing { get; set; } = new();
    public string SystemPrompt { get; set; } = "You are JARVIS, a helpful personal AI assistant.";
    /// <summary>How many recent messages are sent to the model as context.</summary>
    public int HistoryWindow { get; set; } = 30;
}
