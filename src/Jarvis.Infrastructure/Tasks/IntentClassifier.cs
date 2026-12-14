using System.Text.RegularExpressions;
using Jarvis.Core.Llm;
using Jarvis.Core.Tasks;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Tasks;

public sealed record IntentResult(Intent Intent, string Source);

/// <summary>
/// FR-C2: classify a request as chat, code, task, research, agent-build or schedule.
/// Explicit commands and clear patterns are decided by rules (no model call); ambiguous requests
/// go to a fast model (the Classify route) with a short timeout; anything else falls back to chat.
/// </summary>
public sealed partial class IntentClassifier(IModelRouter router, IOptionsMonitor<TaskOptions> options, ILogger<IntentClassifier> logger)
{
    public async Task<IntentResult> ClassifyAsync(string text, bool privateMode, CancellationToken ct = default)
    {
        if (ByRules(text) is { } rule) return new IntentResult(rule, "rule");
        if (!options.CurrentValue.UseModelForIntent) return new IntentResult(Intent.Chat, "default");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.IntentTimeoutSeconds)));
        try
        {
            var reply = await router.CompleteAsync(new LlmRequest
            {
                TaskType = LlmTaskType.Classify,
                PrivateMode = privateMode,
                Temperature = 0,
                MaxTokens = 200,
                Messages =
                [
                    LlmMessage.System(
                        "Classify the user's request for a personal assistant that has tools for files, folders, web search, web pages and documents. " +
                        "Reply with JSON only: {\"intent\": \"chat|code|task|research|agent-build|schedule\"}.\n" +
                        "chat = conversation, questions, explanations, advice answerable from knowledge.\n" +
                        "code = write, fix, explain or review code, SQL or scripts in the reply.\n" +
                        "task = do something with tools: read/list/search/move/delete/create files or documents, fetch a URL.\n" +
                        "research = search the web and read several sources to answer with citations, current facts, prices, news.\n" +
                        "agent-build = create or configure a reusable AI agent.\n" +
                        "schedule = do something at a time or on a recurring basis, reminders."),
                    LlmMessage.User(text.Length > 2000 ? text[..2000] : text),
                ],
            }, cts.Token);

            var json = LlmExtensions.ExtractJsonObject(reply.Text);
            if (IntentNames.Parse(json?["intent"]?.ToString()) is { } fromModel) return new IntentResult(fromModel, "model");
            logger.LogInformation("Intent model gave an unusable answer; using chat");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Intent classification timed out; using chat");
        }
        catch (AllProvidersFailedException ex)
        {
            logger.LogInformation("No model available for intent classification ({Count} attempts); using chat", ex.Attempts.Count);
        }
        catch (LlmException ex)
        {
            logger.LogInformation("Intent classification failed ({Kind}); using chat", ex.Kind);
        }
        return new IntentResult(Intent.Chat, "default");
    }

    /// <summary>Returns null when the rules cannot decide.</summary>
    internal static Intent? ByRules(string text)
    {
        var t = text.Trim();
        if (t.StartsWith('/'))
        {
            var cmd = t.Split(' ', 2)[0].ToLowerInvariant();
            switch (cmd)
            {
                case "/task" or "/do": return Intent.Task;
                case "/research" or "/search": return Intent.Research;
                case "/chat" or "/ask": return Intent.Chat;
                case "/code": return Intent.Code;
            }
        }
        var lower = t.ToLowerInvariant();
        if (AgentBuild().IsMatch(lower)) return Intent.AgentBuild;
        if (Schedule().IsMatch(lower)) return Intent.Schedule;
        if (FileTask().IsMatch(lower) || DocTask().IsMatch(lower) || UrlTask().IsMatch(lower)) return Intent.Task;
        if (Research().IsMatch(lower)) return Intent.Research;
        if (lower.Contains("```") || CodeAsk().IsMatch(lower)) return Intent.Code;
        if (PlainQuestion().IsMatch(lower) && !lower.Contains("http")) return Intent.Chat;
        if (t.Length < 25 && !lower.Contains("file") && !lower.Contains("http")) return Intent.Chat; // greetings, short replies
        return null;
    }

    [GeneratedRegex(@"\b(create|build|make|set up|design)\b.{0,30}\bagents?\b")]
    private static partial Regex AgentBuild();

    [GeneratedRegex(@"\b(remind me|every (day|morning|evening|night|week|month|monday|tuesday|wednesday|thursday|friday|saturday|sunday|\d+ (minutes|hours|days))|each (day|week|month)|schedule (a|an|the|it)|tomorrow at|at \d{1,2}(:\d\d)?\s?(am|pm))\b")]
    private static partial Regex Schedule();

    [GeneratedRegex(@"\b(list|read|open|show|move|rename|copy|delete|remove|organi[sz]e|clean up|find|search|scan|count)\b.{0,50}\b(files?|folders?|director(y|ies)|workspace|documents?|pdfs?|docx|xlsx|csv)\b")]
    private static partial Regex FileTask();

    [GeneratedRegex(@"\b(create|make|write|generate|save|export|draft|produce)\b.{0,40}\b(file|document|docx|word doc|spreadsheet|excel|xlsx|csv|report)\b")]
    private static partial Regex DocTask();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex UrlTask();

    [GeneratedRegex(@"\b(research|look up|search (the )?(web|internet|online)|find (sources|articles|reviews)|latest|current (price|prices|news)|news about|compare .{0,40}(prices|reviews|options))\b")]
    private static partial Regex Research();

    [GeneratedRegex(@"\b(write|fix|refactor|debug|optimi[sz]e|review|generate)\b.{0,40}\b(code|function|class|method|script|query|sql|stored procedure|regex|api|endpoint|component|unit tests?)\b")]
    private static partial Regex CodeAsk();

    [GeneratedRegex(@"^(what|why|how|who|when|where|which|explain|define|tell me|can you explain|is it|are there|should i|hi|hello|hey|thanks|thank you)\b")]
    private static partial Regex PlainQuestion();
}
