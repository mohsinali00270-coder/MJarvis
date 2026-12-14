using System.Runtime.CompilerServices;
using System.Text;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tasks;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Chat;

public sealed record ConversationSummary(Guid Id, string Title, bool IsPinned, DateTime UpdatedAt);
public sealed record ChatMessageDto(Guid Id, string Role, string Content, string? ModelUsed, int Tokens, DateTime CreatedAt,
    string? Intent = null, Guid? TaskId = null, IReadOnlyList<ChatSource>? Sources = null);

/// <summary>Events streamed to the UI or a SignalR client while a reply is generated.</summary>
public abstract record ChatStreamEvent
{
    public sealed record Started(Guid UserMessageId, string? Title) : ChatStreamEvent;
    public sealed record Delta(string Text, string Provider, string Model) : ChatStreamEvent;
    public sealed record Completed(Guid AssistantMessageId, string ModelUsed, int Tokens, IReadOnlyList<ChatSource>? Sources = null) : ChatStreamEvent;
    public sealed record Failed(string Error, Guid? AssistantMessageId) : ChatStreamEvent;
    /// <summary>FR-C2: what the request was classified as, and whether rules or a model decided.</summary>
    public sealed record IntentDetected(string Intent, string Source) : ChatStreamEvent;
    public sealed record Planning : ChatStreamEvent;
    /// <summary>A task card was added to the conversation; its plan waits for approval.</summary>
    public sealed record TaskPlanned(Guid TaskId, Guid MessageId, string Title) : ChatStreamEvent;
}

/// <summary>FR-C1 streaming chat and FR-C6 conversation history (search, pin, rename).</summary>
public sealed class ChatService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    IModelRouter router,
    IAuditLogger audit,
    IOptionsMonitor<JarvisOptions> options,
    ILogger<ChatService> logger,
    ChatContextBuilder? contextBuilder = null)
{
    public async Task<IReadOnlyList<ConversationSummary>> ListAsync(string userId, string? search = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.Conversations.AsNoTracking().Where(c => c.UserId == userId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(c => c.Title.ToLower().Contains(s) || c.Messages.Any(m => m.Content.ToLower().Contains(s)));
        }
        return await q.OrderByDescending(c => c.IsPinned).ThenByDescending(c => c.UpdatedAt)
            .Take(200)
            .Select(c => new ConversationSummary(c.Id, c.Title, c.IsPinned, c.UpdatedAt))
            .ToListAsync(ct);
    }

    public async Task<ConversationSummary> CreateAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = new Conversation { UserId = userId };
        db.Conversations.Add(c);
        await db.SaveChangesAsync(ct);
        return new ConversationSummary(c.Id, c.Title, c.IsPinned, c.UpdatedAt);
    }

    public async Task<IReadOnlyList<ChatMessageDto>> GetMessagesAsync(string userId, Guid conversationId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.Conversation!.UserId == userId)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(m => new ChatMessageDto(m.Id, m.Role.ToString().ToLower(), m.Content, m.ModelUsed, m.Tokens, m.CreatedAt, m.Intent, m.TaskId,
            m.SourcesJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<List<ChatSource>>(m.SourcesJson))).ToList();
    }

    public Task<bool> RenameAsync(string userId, Guid id, string title, CancellationToken ct = default) =>
        UpdateAsync(userId, id, c => c.Title = Clip(title.Trim(), 200), ct);

    public Task<bool> SetPinnedAsync(string userId, Guid id, bool pinned, CancellationToken ct = default) =>
        UpdateAsync(userId, id, c => c.IsPinned = pinned, ct);

    public async Task<bool> DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.Conversations.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (c is null) return false;
        db.Conversations.Remove(c);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "conversation.delete", new { id }, ct);
        return true;
    }

    private async Task<bool> UpdateAsync(string userId, Guid id, Action<Conversation> change, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.Conversations.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (c is null) return false;
        change(c);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Section 12 (voice): added to the system prompt when the reply will be spoken aloud.</summary>
    public const string VoiceHint = "\n\nThe user is talking to you by voice and will hear your reply read aloud. " +
        "Answer in one to three short spoken sentences. No Markdown, lists, tables, links or code unless they ask for it; offer to show details on screen instead.";

    /// <summary>
    /// Saves the user message, streams the model reply through the router and saves the reply
    /// (also when the user cancels part-way, so nothing already shown is lost).
    /// </summary>
    public async IAsyncEnumerable<ChatStreamEvent> SendAsync(
        string userId, Guid conversationId, string text, UserSettings settings,
        [EnumeratorCancellation] CancellationToken ct = default, Intent intent = Intent.Chat, bool voice = false)
    {
        text = text.Trim();
        if (text.Length == 0) yield break;
        var opts = options.CurrentValue;

        List<LlmMessage> context;
        List<ChatSource> sources = [];
        Guid userMessageId;
        string? newTitle = null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var convo = await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId && c.UserId == userId, ct);
            if (convo is null)
            {
                yield return new ChatStreamEvent.Failed("Conversation not found.", null);
                yield break;
            }

            var history = await db.Messages.AsNoTracking()
                .Where(m => m.ConversationId == conversationId && (m.Role == MessageRole.User || m.Role == MessageRole.Assistant))
                .OrderByDescending(m => m.CreatedAt).Take(Math.Max(0, opts.HistoryWindow - 1))
                .ToListAsync(ct);
            history.Reverse();

            var userMsg = new Message { ConversationId = conversationId, Role = MessageRole.User, Content = text, Tokens = (text.Length + 3) / 4, Intent = intent.ToWire() };
            db.Messages.Add(userMsg);
            if (convo.Title == "New chat")
                convo.Title = newTitle = MakeTitle(text);
            convo.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            userMessageId = userMsg.Id;

            var system = opts.SystemPrompt;
            if (!string.IsNullOrWhiteSpace(settings.Persona)) system += "\n\nUser preferences for tone and language: " + settings.Persona.Trim();
            system += intent switch
            {
                Intent.AgentBuild => "\n\nThe user wants a reusable AI agent. The Agent Factory is not available yet in this version: describe the agent definition you would create (role, instructions, model preferences, tools, memory, trigger, limits) so they can save it later.",
                Intent.Schedule => "\n\nThe user wants something scheduled or recurring. Scheduled tasks are not available yet in this version: say so plainly, and describe the schedule and the task you would set up.",
                _ => "",
            };
            if (contextBuilder is not null)
            {
                var (addition, found) = await contextBuilder.BuildAsync(userId, convo, text, settings, ct);
                system += addition;
                sources = found;
            }
            if (voice) system += VoiceHint;
            context = [LlmMessage.System(system)];
            context.AddRange(history.Select(m => new LlmMessage(m.Role == MessageRole.User ? "user" : "assistant", m.Content)));
            context.Add(LlmMessage.User(text));
        }

        yield return new ChatStreamEvent.Started(userMessageId, newTitle);

        var reply = new StringBuilder();
        string? provider = null, model = null;
        int tokens = 0;
        string? error = null;

        var request = new LlmRequest { Messages = context, TaskType = voice ? LlmTaskType.Voice : LlmTaskType.Chat, PrivateMode = settings.PrivateMode };
        var enumerator = router.StreamAsync(request, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                RoutedChunk chunk;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    chunk = enumerator.Current;
                }
                catch (OperationCanceledException) { error = "Stopped."; break; }
                catch (AllProvidersFailedException ex) { error = ex.Message; break; }
                catch (LlmException ex) { error = $"The model stopped mid-reply ({ex.Kind}). {ex.Message}"; break; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Chat stream failed");
                    error = "Unexpected error while generating the reply.";
                    break;
                }

                provider = chunk.Provider;
                model = chunk.Model;
                if (chunk.Chunk.IsFinal)
                {
                    tokens = chunk.Chunk.CompletionTokens ?? 0;
                    continue;
                }
                reply.Append(chunk.Chunk.Text);
                yield return new ChatStreamEvent.Delta(chunk.Chunk.Text, chunk.Provider, chunk.Model);
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        Guid? assistantId = null;
        var modelUsed = provider is null ? null : $"{provider}:{model}";
        if (reply.Length > 0)
        {
            // Save with CancellationToken.None so a stopped reply is still stored.
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            if (sources.Count > 0) sources = ChatContextBuilder.MarkCited(sources, reply.ToString());
            var msg = new Message
            {
                ConversationId = conversationId, Role = MessageRole.Assistant, Content = reply.ToString(),
                ModelUsed = modelUsed, Tokens = tokens > 0 ? tokens : (reply.Length + 3) / 4,
                SourcesJson = sources.Count > 0 ? System.Text.Json.JsonSerializer.Serialize(sources) : null,
            };
            db.Messages.Add(msg);
            await db.Conversations.Where(c => c.Id == conversationId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, DateTime.UtcNow), CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            assistantId = msg.Id;
            tokens = msg.Tokens;
        }

        // Audit the model call without prompt or reply content.
        await audit.LogAsync(userId, "model.chat", new
        {
            conversationId, model = modelUsed, tokens, privateMode = settings.PrivateMode,
            outcome = error is null ? "ok" : "error",
        }, CancellationToken.None);

        if (error is null && assistantId is { } id)
        {
            contextBuilder?.AfterReply(userId, conversationId, text, settings);
            yield return new ChatStreamEvent.Completed(id, modelUsed!, tokens, sources.Count > 0 ? sources : null);
        }
        else
            yield return new ChatStreamEvent.Failed(error ?? "The model returned an empty reply.", assistantId);
    }

    /// <summary>
    /// Saves a user message without asking the model for a reply (planned tasks) and returns recent context for the planner.
    /// </summary>
    public async Task<(Guid MessageId, string? NewTitle, IReadOnlyList<LlmMessage> Recent)?> AddUserMessageAsync(
        string userId, Guid conversationId, string text, Intent intent, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var convo = await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId && c.UserId == userId, ct);
        if (convo is null) return null;
        var recent = await db.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && (m.Role == MessageRole.User || m.Role == MessageRole.Assistant))
            .OrderByDescending(m => m.CreatedAt).Take(6).ToListAsync(ct);
        recent.Reverse();

        var msg = new Message { ConversationId = conversationId, Role = MessageRole.User, Content = text.Trim(), Tokens = (text.Length + 3) / 4, Intent = intent.ToWire() };
        db.Messages.Add(msg);
        string? title = null;
        if (convo.Title == "New chat") convo.Title = title = MakeTitle(text);
        convo.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return (msg.Id, title, recent.Select(m => new LlmMessage(m.Role == MessageRole.User ? "user" : "assistant", m.Content)).ToList());
    }

    /// <summary>A reply that did not come from a model (memory commands).</summary>
    public async Task<Guid> AddAssistantMessageAsync(Guid conversationId, string text, string modelUsed, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var msg = new Message { ConversationId = conversationId, Role = MessageRole.Assistant, Content = text, ModelUsed = modelUsed, Tokens = (text.Length + 3) / 4 };
        db.Messages.Add(msg);
        await db.SaveChangesAsync(ct);
        return msg.Id;
    }

    /// <summary>FR-M3: the knowledge collections this conversation may search.</summary>
    public async Task<IReadOnlyList<Guid>> GetCollectionsAsync(string userId, Guid conversationId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var json = await db.Conversations.Where(c => c.Id == conversationId && c.UserId == userId).Select(c => c.CollectionsJson).FirstOrDefaultAsync(ct);
        return ChatContextBuilder.ParseIds(json);
    }

    public async Task<bool> SetCollectionsAsync(string userId, Guid conversationId, IEnumerable<Guid> collectionIds, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = collectionIds.Distinct().ToList();
        // Only the user's own collections can be attached.
        var owned = await db.KbCollections.Where(c => c.UserId == userId && ids.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
        var n = await db.Conversations.Where(c => c.Id == conversationId && c.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.CollectionsJson, System.Text.Json.JsonSerializer.Serialize(owned)), ct);
        return n > 0;
    }

    /// <summary>Adds the assistant message that shows a task card. Its text is updated with the result when the task ends.</summary>
    public async Task<Guid> AddTaskMessageAsync(Guid conversationId, Guid taskId, string text, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var msg = new Message { ConversationId = conversationId, Role = MessageRole.Assistant, Content = text, TaskId = taskId, ModelUsed = "task" };
        db.Messages.Add(msg);
        await db.SaveChangesAsync(ct);
        return msg.Id;
    }

    internal static string MakeTitle(string text)
    {
        var firstLine = text.Split('\n', 2)[0].Trim();
        return Clip(firstLine.Length == 0 ? "New chat" : firstLine, 60);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}
