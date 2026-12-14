using System.Runtime.CompilerServices;
using System.Security.Claims;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Jarvis.Web.Hubs;

/// <summary>Flat event shape for SignalR clients (phone web UI, future MAUI client, scripts).</summary>
public sealed record ChatEventDto(string Type, string? Text = null, string? Provider = null, string? Model = null,
    Guid? MessageId = null, int? Tokens = null, string? Title = null, string? Error = null,
    string? Intent = null, Guid? TaskId = null, IReadOnlyList<ChatSource>? Sources = null);

/// <summary>
/// FR-C1: streaming chat over SignalR. <c>connection.stream("Send", conversationId, text)</c> decides the intent automatically;
/// <c>connection.stream("SendWithMode", conversationId, text, "auto" | "chat" | "task")</c> forces it.
/// </summary>
[Authorize]
public sealed class ChatHub(AssistantService assistant, ChatService chat, UserSettingsService settings) : Hub
{
    private string UserId => Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
                             ?? throw new HubException("Not signed in.");

    public async Task<Guid> CreateConversation() => (await chat.CreateAsync(UserId)).Id;

    public IAsyncEnumerable<ChatEventDto> Send(Guid conversationId, string text, CancellationToken ct) =>
        SendWithMode(conversationId, text, "auto", ct);

    public async IAsyncEnumerable<ChatEventDto> SendWithMode(Guid conversationId, string text, string mode, [EnumeratorCancellation] CancellationToken ct)
    {
        if (text.Length > 100_000) throw new HubException("Message too long.");
        if (!Enum.TryParse<SendMode>(mode, ignoreCase: true, out var sendMode)) throw new HubException("mode must be auto, chat or task.");
        var userId = UserId;
        var userSettings = await settings.GetAsync(userId, ct);

        await foreach (var e in assistant.SendAsync(userId, conversationId, text, userSettings, sendMode, ct))
        {
            yield return e switch
            {
                ChatStreamEvent.IntentDetected i => new ChatEventDto("intent", Intent: i.Intent, Text: i.Source),
                ChatStreamEvent.Started s => new ChatEventDto("started", MessageId: s.UserMessageId, Title: s.Title),
                ChatStreamEvent.Planning => new ChatEventDto("planning"),
                ChatStreamEvent.TaskPlanned t => new ChatEventDto("taskPlanned", MessageId: t.MessageId, TaskId: t.TaskId, Title: t.Title),
                ChatStreamEvent.Delta d => new ChatEventDto("delta", d.Text, d.Provider, d.Model),
                ChatStreamEvent.Completed c => new ChatEventDto("completed", Model: c.ModelUsed, MessageId: c.AssistantMessageId, Tokens: c.Tokens, Sources: c.Sources),
                ChatStreamEvent.Failed f => new ChatEventDto("failed", Error: f.Error, MessageId: f.AssistantMessageId),
                _ => new ChatEventDto("unknown"),
            };
        }
    }
}

/// <summary>Pushes "taskChanged"(taskId) to the owner's connections. Read details over the REST API.</summary>
[Authorize]
public sealed class TaskHub : Hub;

/// <summary>Bridges in-process task events to SignalR clients.</summary>
public sealed class TaskHubBridge(TaskEvents events, IHubContext<TaskHub> hub) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        events.Changed += OnChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        events.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(TaskChanged e) => _ = hub.Clients.User(e.UserId).SendAsync("taskChanged", e.TaskId);
}
