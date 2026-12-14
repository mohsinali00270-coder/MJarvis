using System.Runtime.CompilerServices;
using Jarvis.Core.Tasks;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tasks;

namespace Jarvis.Infrastructure.Chat;

/// <summary>How the user wants a message handled: decided automatically, or forced from the composer.</summary>
public enum SendMode { Auto, Chat, Task }

/// <summary>
/// Section 5: every request is classified (FR-C2). Chat-like intents stream a reply;
/// task and research intents become a plan the user approves before anything runs (FR-C3).
/// </summary>
public sealed class AssistantService(ChatService chat, IntentClassifier classifier, TaskService tasks, Memory.MemoryService? memory = null,
    Agents.AgentService? agents = null, Teams.TeamService? teams = null)
{
    public async IAsyncEnumerable<ChatStreamEvent> SendAsync(
        string userId, Guid conversationId, string text, UserSettings settings, SendMode mode,
        [EnumeratorCancellation] CancellationToken ct = default, bool voice = false)
    {
        text = text.Trim();
        if (text.Length == 0) yield break;

        // FR-M4: "/remember …" and "/forget …" are handled directly, without a model call.
        if (memory is not null && Memory.MemoryService.ParseCommand(text) is { } command)
        {
            var memorySaved = await chat.AddUserMessageAsync(userId, conversationId, text, Intent.Chat, ct);
            if (memorySaved is not { } s0)
            {
                yield return new ChatStreamEvent.Failed("Conversation not found.", null);
                yield break;
            }
            yield return new ChatStreamEvent.Started(s0.MessageId, s0.NewTitle);
            string answer;
            if (command.Command == "remember")
            {
                try
                {
                    var f = await memory.AddAsync(userId, command.Text, "other", "you", settings.PrivateMode, ct);
                    answer = $"Noted. I'll remember: *{f.Fact}*\n\nYou can edit or delete it under **Memory**.";
                }
                catch (Jarvis.Core.Tools.ToolException ex) { answer = ex.Message; }
            }
            else
            {
                var gone = await memory.ForgetMatchingAsync(userId, command.Text, ct);
                answer = gone.Count == 0 ? "I had nothing stored that matches that." : $"Forgotten (deleted) {gone.Count} fact(s):\n" + string.Join("\n", gone.Select(g => $"- ~~{g}~~"));
            }
            var id = await chat.AddAssistantMessageAsync(conversationId, answer, "memory", CancellationToken.None);
            yield return new ChatStreamEvent.Delta(answer, "jarvis", "memory");
            yield return new ChatStreamEvent.Completed(id, "jarvis:memory", 0);
            yield break;
        }

        // Section 8: "/agent <name> <input>" runs a saved agent; its task card appears in the chat.
        // "/team <name> <goal>" starts a team run; the result is posted here when it finishes.
        if (teams is not null && text.StartsWith("/team ", StringComparison.OrdinalIgnoreCase))
        {
            var teamSaved = await chat.AddUserMessageAsync(userId, conversationId, text, Intent.Task, ct);
            if (teamSaved is not { } st) { yield return new ChatStreamEvent.Failed("Conversation not found.", null); yield break; }
            yield return new ChatStreamEvent.Started(st.MessageId, st.NewTitle);
            var rest = text[6..].Trim();
            var all = await teams.ListAsync(userId, ct);
            var team = all.Where(t => rest.StartsWith(t.Name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(t => t.Name.Length).FirstOrDefault();
            string reply;
            if (team is null) reply = all.Count == 0 ? "You have no teams yet; create one under Teams." : "Which team? Your teams: " + string.Join(", ", all.Select(t => t.Name));
            else
            {
                try
                {
                    var run = await teams.StartAsync(userId, team.Id, rest[team.Name.Length..].Trim(), conversationId, ct);
                    reply = $"Team **{team.Name}** started ({team.Pattern}). Watch the board: [/teams/runs/{run.Id}](/teams/runs/{run.Id}). The result will be posted here.";
                }
                catch (Jarvis.Core.Tools.ToolException ex) { reply = ex.Message; }
            }
            var mid = await chat.AddAssistantMessageAsync(conversationId, reply, "team", CancellationToken.None);
            yield return new ChatStreamEvent.Delta(reply, "jarvis", "teams");
            yield return new ChatStreamEvent.Completed(mid, "jarvis:teams", 0);
            yield break;
        }

        if (agents is not null && text.StartsWith("/agent", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var e in RunAgentAsync(userId, conversationId, text, ct)) yield return e;
            yield break;
        }

        var goal = StripCommand(text);
        IntentResult intent = mode switch
        {
            SendMode.Chat => new IntentResult(IntentClassifier.ByRules(text) is Intent.Code ? Intent.Code : Intent.Chat, "user"),
            SendMode.Task => new IntentResult(IntentClassifier.ByRules(text) is Intent.Research ? Intent.Research : Intent.Task, "user"),
            _ => await classifier.ClassifyAsync(text, settings.PrivateMode, ct),
        };
        yield return new ChatStreamEvent.IntentDetected(intent.Intent.ToWire(), intent.Source);

        if (!intent.Intent.IsPlanned())
        {
            await foreach (var e in chat.SendAsync(userId, conversationId, goal, settings, ct, intent.Intent, voice))
                yield return e;
            yield break;
        }

        var saved = await chat.AddUserMessageAsync(userId, conversationId, text, intent.Intent, ct);
        if (saved is not { } s)
        {
            yield return new ChatStreamEvent.Failed("Conversation not found.", null);
            yield break;
        }
        yield return new ChatStreamEvent.Started(s.MessageId, s.NewTitle);
        yield return new ChatStreamEvent.Planning();

        TaskDto? task = null;
        string? error = null;
        try
        {
            task = await tasks.CreateFromGoalAsync(userId, conversationId, goal, intent.Intent, settings, s.Recent, ct);
        }
        catch (PlanningException ex) { error = ex.Message; }
        catch (OperationCanceledException) { error = "Stopped."; }

        if (task is null)
        {
            yield return new ChatStreamEvent.Failed($"I could not plan this task. {error}\n\nSend it again in Chat mode if you only need an answer.", null);
            yield break;
        }
        var messageId = await chat.AddTaskMessageAsync(conversationId, task.Id, $"Planned task: {task.Title} (waiting for approval)", CancellationToken.None);
        yield return new ChatStreamEvent.TaskPlanned(task.Id, messageId, task.Title);
    }

    private async IAsyncEnumerable<ChatStreamEvent> RunAgentAsync(string userId, Guid conversationId, string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var saved = await chat.AddUserMessageAsync(userId, conversationId, text, Intent.Task, ct);
        if (saved is not { } s)
        {
            yield return new ChatStreamEvent.Failed("Conversation not found.", null);
            yield break;
        }
        yield return new ChatStreamEvent.Started(s.MessageId, s.NewTitle);

        var rest = text[6..].Trim();
        var all = await agents!.ListAsync(userId, ct);
        // The longest agent name that the text starts with (names may contain spaces), or a "quoted name".
        var match = rest.StartsWith('"') && rest.IndexOf('"', 1) is var end and > 0
            ? all.FirstOrDefault(a => a.Name.Equals(rest[1..end], StringComparison.OrdinalIgnoreCase))
            : all.Where(a => rest.StartsWith(a.Name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(a => a.Name.Length).FirstOrDefault();
        if (match is null)
        {
            var list = all.Count == 0 ? "You have no agents yet; create one under Agents." : "Your agents: " + string.Join(", ", all.Select(a => a.Name));
            var id = await chat.AddAssistantMessageAsync(conversationId, $"Which agent? Use `/agent <name> <input>`. {list}", "jarvis", CancellationToken.None);
            yield return new ChatStreamEvent.Delta($"Which agent? Use `/agent <name> <input>`. {list}", "jarvis", "agents");
            yield return new ChatStreamEvent.Completed(id, "jarvis:agents", 0);
            yield break;
        }
        var input = rest.StartsWith('"') ? rest[(rest.IndexOf('"', 1) + 1)..].Trim() : rest[match.Name.Length..].Trim();
        yield return new ChatStreamEvent.Planning();

        TaskDto? task = null;
        string? error = null;
        try { task = await agents.RunAsync(userId, match.Id, input, "chat", conversationId: conversationId, ct: ct); }
        catch (Jarvis.Core.Tools.ToolException ex) { error = ex.Message; }
        catch (PlanningException ex) { error = ex.Message; }
        if (task is null)
        {
            yield return new ChatStreamEvent.Failed($"The agent could not start. {error}", null);
            yield break;
        }
        var messageId = await chat.AddTaskMessageAsync(conversationId, task.Id, $"Agent run: {task.Title}", CancellationToken.None);
        yield return new ChatStreamEvent.TaskPlanned(task.Id, messageId, task.Title);
    }

    /// <summary>"/task do x" → "do x".</summary>
    internal static string StripCommand(string text)
    {
        if (!text.StartsWith('/')) return text;
        var parts = text.Split(' ', 2, StringSplitOptions.TrimEntries);
        return parts[0].ToLowerInvariant() is "/task" or "/do" or "/research" or "/search" or "/chat" or "/ask" or "/code" && parts.Length == 2 && parts[1].Length > 0
            ? parts[1]
            : text;
    }
}
