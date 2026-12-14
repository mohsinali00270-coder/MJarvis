using System.Text.Json.Nodes;
using Jarvis.Core.Entities;

namespace Jarvis.Core.Tools;

/// <summary>
/// FR-T1: every capability is a tool with a name, description, JSON input/output schema and risk level.
/// The same tools serve the main assistant and, later, any agent it creates.
/// </summary>
public interface ITool
{
    /// <summary>snake_case, unique, usable as an OpenAI/MCP function name.</summary>
    string Name { get; }
    string Description { get; }
    /// <summary>JSON Schema (object) for the input.</summary>
    JsonObject InputSchema { get; }
    /// <summary>JSON Schema describing the output. Most tools return text for the next step.</summary>
    JsonObject OutputSchema => new() { ["type"] = "string" };
    RiskLevel Risk { get; }
    /// <summary>True when the tool never changes anything (allowed in read-only mode).</summary>
    bool IsReadOnly { get; }
    /// <summary>SEC-6: true when the output contains outside content (web pages, file text) that must be treated as data.</summary>
    bool ProducesUntrustedOutput { get; }
    /// <summary>True for model-backed tools: untrusted text passed to them is fenced as data.</summary>
    bool ConsumesTextAsPrompt => false;

    /// <summary>Risk can rise for a particular input, e.g. overwriting an existing file.</summary>
    RiskLevel AssessRisk(JsonObject input) => Risk;

    /// <summary>FR-T2: a clear, human-readable preview of what the call would do (command, file list, text).</summary>
    Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct);

    Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct);
}

public sealed record ToolResult(bool Success, string Output, bool Untrusted = false, string? Error = null)
{
    /// <summary>Model tokens the tool used (FR-O5 budgets).</summary>
    public int Tokens { get; init; }

    public static ToolResult Ok(string output, bool untrusted = false) => new(true, output, untrusted);
    public static ToolResult Fail(string error) => new(false, "", false, error);
}

public sealed record ToolContext
{
    public required string UserId { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? StepId { get; init; }
    public string Agent { get; init; } = "jarvis";
    public bool PrivateMode { get; init; }
    /// <summary>The input was built from untrusted content (SEC-6).</summary>
    public bool InputUntrusted { get; init; }
    /// <summary>Set when an agent (section 8) is running the tool.</summary>
    public Guid? AgentId { get; init; }
    /// <summary>The agent's role, instructions, output format and memory, for model-backed tools.</summary>
    public string? AgentInstructions { get; init; }
    /// <summary>The agent's preferred models ("provider:model"), or null for the default routes.</summary>
    public IReadOnlyList<string>? ModelRoute { get; init; }
    /// <summary>Knowledge collections the caller may search; null = all of the user's collections.</summary>
    public IReadOnlyCollection<Guid>? CollectionIds { get; init; }
    public int? MaxTokens { get; init; }
    /// <summary>The agent may write to its own memory.</summary>
    public bool CanWriteMemory { get; init; }
    /// <summary>Set when the call happens inside a team run.</summary>
    public Guid? TeamRunId { get; init; }
    /// <summary>The agent's risk ceiling (caps agents it calls, FR-O4).</summary>
    public RiskLevel? RiskCeiling { get; init; }
}

/// <summary>An expected failure with a message that is safe to show the user and the model.</summary>
public sealed class ToolException(string message) : Exception(message);

public static class ToolInput
{
    public static string? Str(this JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : o[name]?.ToString();

    public static string Required(this JsonObject o, string name) =>
        o.Str(name) is { Length: > 0 } s ? s : throw new ToolException($"'{name}' is required.");

    public static int Int(this JsonObject o, string name, int fallback, int min = int.MinValue, int max = int.MaxValue)
    {
        var node = o[name];
        int value = fallback;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) value = i;
            else if (v.TryGetValue<long>(out var l)) value = (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            else if (v.TryGetValue<double>(out var d)) value = (int)d;
            else if (long.TryParse(v.ToJsonString(), out var any)) value = (int)Math.Clamp(any, int.MinValue, int.MaxValue); // uint, short, …
            else if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) value = p;
        }
        return Math.Clamp(value, min, max);
    }

    public static bool Bool(this JsonObject o, string name, bool fallback = false)
    {
        if (o[name] is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out var b)) return b;
        return v.TryGetValue<string>(out var s) && bool.TryParse(s, out var p) ? p : fallback;
    }

    public static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + $"\n… [truncated, {s.Length - max:N0} more characters]";
}
