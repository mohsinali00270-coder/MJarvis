namespace Jarvis.Core.Tasks;

/// <summary>FR-C2: what a request is asking for.</summary>
public enum Intent { Chat, Code, Task, Research, AgentBuild, Schedule }

public static class IntentNames
{
    public static string ToWire(this Intent i) => i switch
    {
        Intent.AgentBuild => "agent-build",
        _ => i.ToString().ToLowerInvariant(),
    };

    public static Intent? Parse(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "chat" => Intent.Chat,
        "code" => Intent.Code,
        "task" => Intent.Task,
        "research" => Intent.Research,
        "agent-build" or "agent_build" or "agentbuild" => Intent.AgentBuild,
        "schedule" => Intent.Schedule,
        _ => null,
    };

    /// <summary>Intents that become a planned, approved, tool-using task.</summary>
    public static bool IsPlanned(this Intent i) => i is Intent.Task or Intent.Research;
}
