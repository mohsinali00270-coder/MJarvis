using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Knowledge;
using Jarvis.Infrastructure.Llm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jarvis.Infrastructure.Memory;

public sealed record FactDto(Guid Id, string Fact, string Category, string? Source, DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>
/// Section 10 long-term memory: facts about the user (preferences, people, projects, decisions), stored locally.
/// Every fact can be edited or deleted, and "forget" deletes it completely (FR-M4).
/// </summary>
public sealed partial class MemoryService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    IModelRouter router,
    IEmbeddingRouter embedder,
    IAuditLogger audit,
    ILogger<MemoryService> logger)
{
    public static readonly string[] Categories = ["preference", "person", "project", "decision", "other"];
    private const int MaxFacts = 2000;

    public async Task<IReadOnlyList<FactDto>> ListAsync(string userId, string? search = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.MemoryFacts.AsNoTracking().Where(f => f.UserId == userId && f.AgentId == null && f.TeamId == null);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(f => f.Fact.ToLower().Contains(s) || f.Category.ToLower().Contains(s));
        }
        return await q.OrderBy(f => f.Category).ThenByDescending(f => f.UpdatedAt)
            .Select(f => new FactDto(f.Id, f.Fact, f.Category, f.Source, f.CreatedAt, f.UpdatedAt)).ToListAsync(ct);
    }

    /// <summary>Adds a fact, or refreshes a near-duplicate instead of storing it twice.</summary>
    public async Task<FactDto> AddAsync(string userId, string fact, string? category, string source, bool privateMode, CancellationToken ct = default, Guid? agentId = null)
    {
        fact = Clean(fact);
        if (fact.Length is < 3 or > 500) throw new ToolException("A fact must be between 3 and 500 characters.");
        category = NormalizeCategory(category);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.MemoryFacts.Where(f => f.UserId == userId && f.AgentId == agentId).ToListAsync(ct);
        var dupe = existing.FirstOrDefault(f => Similarity(f.Fact, fact) >= 0.6);
        if (dupe is null && existing.Count >= MaxFacts) throw new ToolException($"Memory is full ({MaxFacts} facts). Delete some first.");

        var row = dupe ?? db.MemoryFacts.Add(new MemoryFact { UserId = userId, Source = source, AgentId = agentId }).Entity;
        row.Fact = fact;
        row.Category = category;
        row.UpdatedAt = DateTime.UtcNow;
        await EmbedAsync(row, privateMode, ct);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, dupe is null ? "memory.add" : "memory.update", new { row.Id, row.Category, source }, ct);
        return ToDto(row);
    }

    /// <summary>An agent's private memory (section 8, memory scope "private").</summary>
    public async Task<IReadOnlyList<FactDto>> ListAgentAsync(string userId, Guid agentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.MemoryFacts.AsNoTracking().Where(f => f.UserId == userId && f.AgentId == agentId).OrderByDescending(f => f.UpdatedAt)
            .Select(f => new FactDto(f.Id, f.Fact, f.Category, f.Source, f.CreatedAt, f.UpdatedAt)).ToListAsync(ct);
    }

    public async Task<int> ForgetAgentAsync(string userId, Guid agentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.MemoryFacts.Where(f => f.UserId == userId && f.AgentId == agentId).ExecuteDeleteAsync(ct);
        await audit.LogAsync(userId, "memory.forget.agent", new { agentId, count = n }, ct);
        return n;
    }

    public async Task<bool> UpdateAsync(string userId, Guid id, string fact, string? category, bool privateMode, CancellationToken ct = default)
    {
        fact = Clean(fact);
        if (fact.Length is < 3 or > 500) throw new ToolException("A fact must be between 3 and 500 characters.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.MemoryFacts.FirstOrDefaultAsync(f => f.Id == id && f.UserId == userId, ct);
        if (row is null) return false;
        row.Fact = fact;
        row.Category = NormalizeCategory(category ?? row.Category);
        row.UpdatedAt = DateTime.UtcNow;
        await EmbedAsync(row, privateMode, ct);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "memory.update", new { id }, ct);
        return true;
    }

    /// <summary>FR-M4 "forget": deletes the row; the audit entry records only that a fact was deleted, never its text.</summary>
    public async Task<bool> ForgetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.MemoryFacts.Where(f => f.Id == id && f.UserId == userId).ExecuteDeleteAsync(ct);
        if (n > 0) await audit.LogAsync(userId, "memory.forget", new { id }, ct);
        return n > 0;
    }

    public async Task<int> ForgetAllAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var n = await db.MemoryFacts.Where(f => f.UserId == userId && f.AgentId == null).ExecuteDeleteAsync(ct);
        await audit.LogAsync(userId, "memory.forget.all", new { count = n }, ct);
        return n;
    }

    /// <summary>"/forget my old address" — deletes facts that match the description.</summary>
    public async Task<IReadOnlyList<string>> ForgetMatchingAsync(string userId, string description, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var facts = await db.MemoryFacts.Where(f => f.UserId == userId && f.AgentId == null).ToListAsync(ct);
        var terms = Terms(description);
        var matches = facts.Where(f => Similarity(f.Fact, description) >= 0.5 || (terms.Count > 0 && terms.All(t => Terms(f.Fact).Contains(t)))).ToList();
        db.MemoryFacts.RemoveRange(matches);
        await db.SaveChangesAsync(ct);
        if (matches.Count > 0) await audit.LogAsync(userId, "memory.forget", new { count = matches.Count }, ct);
        return matches.Select(m => m.Fact).ToList();
    }

    /// <summary>The facts worth putting in a prompt: all of them when few, otherwise the most relevant to the message.</summary>
    public async Task<IReadOnlyList<FactDto>> RelevantAsync(string userId, string message, bool privateMode, int take = 15, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var facts = await db.MemoryFacts.AsNoTracking().Where(f => f.UserId == userId && f.AgentId == null && f.TeamId == null).ToListAsync(ct);
        if (facts.Count <= 25) return facts.OrderBy(f => f.Category).Select(ToDto).ToList();

        var keywords = new Bm25Index();
        foreach (var f in facts) keywords.Add(f.Fact);
        var scores = keywords.Search(message, facts.Count).ToDictionary(s => s.Index, s => s.Score);
        var max = scores.Count > 0 ? scores.Values.Max() : 1;

        Dictionary<Guid, double> cos = [];
        var models = facts.Where(f => f.Embedding is not null).Select(f => f.EmbeddingModel!).Distinct().ToList();
        foreach (var model in models)
        {
            try
            {
                var q = Vectors.Normalize((await embedder.EmbedAsync(new EmbeddingRequest { Inputs = [message], PrivateMode = privateMode, RouteOverride = [model] }, ct)).Vectors[0]);
                foreach (var f in facts.Where(f => f.EmbeddingModel == model)) cos[f.Id] = Vectors.Dot(q, Vectors.FromBytes(f.Embedding!));
            }
            catch (Exception ex) when (ex is AllProvidersFailedException or LlmException) { }
        }

        // Preferences always apply (tone, language, naming); the rest by relevance.
        return facts.Select((f, i) => (f, score: (scores.GetValueOrDefault(i) / max) + cos.GetValueOrDefault(f.Id) + (f.Category == "preference" ? 0.5 : 0)))
            .OrderByDescending(x => x.score).Take(take).Select(x => ToDto(x.f)).ToList();
    }

    [GeneratedRegex(@"\b(i|i'm|im|my|me|mine|we|our|us|call me|prefer|always|never|remember|working on|my name|i live|i work|i use|wife|husband|son|daughter|boss|team|project|deadline|decided|from now on)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PersonalSignal();

    /// <summary>
    /// Learns durable facts from one exchange. Runs only when the user's message talks about themselves,
    /// uses the fast Classify route, and stores at most three facts, each visible and deletable.
    /// </summary>
    public async Task<IReadOnlyList<FactDto>> LearnAsync(string userId, Guid conversationId, string userMessage, bool privateMode, CancellationToken ct = default)
    {
        if (userMessage.Length < 12 || !PersonalSignal().IsMatch(userMessage)) return [];
        LlmCompletion reply;
        try
        {
            reply = await router.CompleteAsync(new LlmRequest
            {
                TaskType = LlmTaskType.Classify,
                PrivateMode = privateMode,
                Temperature = 0,
                MaxTokens = 300,
                Messages =
                [
                    LlmMessage.System(
                        "Extract durable facts about the USER from their message: stable preferences (tone, language, tools, formats), " +
                        "people in their life or work, their projects, and decisions they made. Ignore one-off requests, questions, " +
                        "anything temporary, and anything about other topics. Never extract passwords, keys, card or ID numbers, or health data. " +
                        "Write each fact in third person, short and self-contained, e.g. \"Prefers answers in Urdu.\" " +
                        "Reply with JSON only: {\"facts\": [{\"fact\": \"…\", \"category\": \"preference|person|project|decision|other\"}]} " +
                        "and an empty list when there is nothing durable. At most 3 facts."),
                    LlmMessage.User(userMessage.Length > 2000 ? userMessage[..2000] : userMessage),
                ],
            }, ct);
        }
        catch (Exception ex) when (ex is AllProvidersFailedException or LlmException)
        {
            logger.LogInformation("Fact learning skipped: no model available");
            return [];
        }

        var json = LlmExtensions.ExtractJsonObject(reply.Text);
        var learned = new List<FactDto>();
        foreach (var item in (json?["facts"] as JsonArray ?? []).OfType<JsonObject>().Take(3))
        {
            var fact = item["fact"]?.ToString();
            if (string.IsNullOrWhiteSpace(fact) || LooksSensitive(fact)) continue;
            try { learned.Add(await AddAsync(userId, fact, item["category"]?.ToString(), $"chat:{conversationId}", privateMode, ct)); }
            catch (ToolException) { }
        }
        return learned;
    }

    [GeneratedRegex(@"\b(password|passcode|pin|api[ _-]?key|secret|token|cvv|iban|ssn|cnic)\b|\b\d{12,19}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Sensitive();

    internal static bool LooksSensitive(string fact) => Sensitive().IsMatch(fact);

    /// <summary>Recognises "/remember …", "remember that …", "/forget …", "forget that …".</summary>
    public static (string Command, string Text)? ParseCommand(string message)
    {
        var m = CommandRx().Match(message.Trim());
        if (!m.Success) return null;
        var verb = m.Groups["verb"].Value.ToLowerInvariant().TrimStart('/');
        var text = m.Groups["text"].Value.Trim().TrimEnd('.');
        return text.Length == 0 ? null : (verb.StartsWith("forget") ? "forget" : "remember", text);
    }

    [GeneratedRegex(@"^(?<verb>/remember|/forget|remember that|remember:|please remember that|forget that|forget about|/forget)\s*(?<text>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CommandRx();

    private async Task EmbedAsync(MemoryFact row, bool privateMode, CancellationToken ct)
    {
        try
        {
            var r = await embedder.EmbedAsync(new EmbeddingRequest { Inputs = [row.Fact], PrivateMode = privateMode }, ct);
            row.Embedding = Vectors.ToBytes(Vectors.Normalize(r.Vectors[0]));
            row.EmbeddingModel = r.Model;
        }
        catch (Exception ex) when (ex is AllProvidersFailedException or LlmException)
        {
            row.Embedding = null; // keyword matching still works
            row.EmbeddingModel = null;
        }
    }

    internal static double Similarity(string a, string b)
    {
        var ta = Terms(a);
        var tb = Terms(b);
        if (ta.Count == 0 || tb.Count == 0) return 0;
        return (double)ta.Intersect(tb).Count() / ta.Union(tb).Count();
    }

    private static HashSet<string> Terms(string s) => Bm25Index.Tokenize(s).Where(t => t is not ("user" or "prefer" or "like")).ToHashSet();

    private static string Clean(string s)
    {
        s = Regex.Replace(s.Trim(), @"\s+", " ");
        return s.Length > 0 && !".!?".Contains(s[^1]) ? s + "." : s;
    }

    private static string NormalizeCategory(string? c) => Categories.Contains(c?.Trim().ToLowerInvariant()) ? c!.Trim().ToLowerInvariant() : "other";

    private static FactDto ToDto(MemoryFact f) => new(f.Id, f.Fact, f.Category, f.Source, f.CreatedAt, f.UpdatedAt);
}
