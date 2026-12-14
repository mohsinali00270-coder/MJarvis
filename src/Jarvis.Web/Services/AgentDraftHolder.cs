using Jarvis.Infrastructure.Agents;

namespace Jarvis.Web.Services;

/// <summary>Carries a drafted (unsaved) agent from the Agents page to the editor within one browser session.</summary>
public sealed class AgentDraftHolder
{
    public AgentSpec? Spec { get; set; }
    public IReadOnlyList<string> Notes { get; set; } = [];
}
