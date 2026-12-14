namespace Jarvis.Infrastructure.Options;

/// <summary>Bound from "Jarvis:Tools".</summary>
public sealed class ToolsOptions
{
    /// <summary>
    /// SEC-5: folders the file and document tools may touch. The workspace folder is always included.
    /// The JARVIS data folder (database, keys, logs) is always denied, even if a parent folder is listed.
    /// </summary>
    public List<string> AllowedFolders { get; set; } = [];
    /// <summary>Default folder for relative paths. Defaults to &lt;data&gt;/workspace.</summary>
    public string? WorkspaceFolder { get; set; }
    /// <summary>Self-hosted SearXNG base URL, e.g. http://localhost:8888. Falls back to DuckDuckGo when empty or failing.</summary>
    public string? SearxngUrl { get; set; }
    /// <summary>Allow web_fetch to reach localhost / LAN addresses. Off by default (SSRF protection).</summary>
    public bool AllowPrivateNetworkFetch { get; set; }
    public int FetchMaxBytes { get; set; } = 3_000_000;
    public int FetchTimeoutSeconds { get; set; } = 20;
}

/// <summary>Bound from "Jarvis:Tasks".</summary>
public sealed class TaskOptions
{
    /// <summary>Section 12: 10 concurrent agent runs on the recommended machine.</summary>
    public int MaxConcurrentTasks { get; set; } = 10;
    /// <summary>FR-C4: retry a failed step up to this many times in total.</summary>
    public int MaxStepAttempts { get; set; } = 3;
    /// <summary>FR-C4: re-plan at most this many times per task.</summary>
    public int MaxReplans { get; set; } = 2;
    public int MaxSteps { get; set; } = 12;
    /// <summary>FR-C2: ask a fast model when the rules cannot decide the intent.</summary>
    public bool UseModelForIntent { get; set; } = true;
    public int IntentTimeoutSeconds { get; set; } = 6;
}
