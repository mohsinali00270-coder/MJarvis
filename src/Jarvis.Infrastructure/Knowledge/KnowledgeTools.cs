using System.Text;
using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Tools;

namespace Jarvis.Infrastructure.Knowledge;

/// <summary>Knowledge-base search for the planner (FR-M2). Results carry citations and are untrusted content.</summary>
public sealed class KbSearchTool(KnowledgeService knowledge) : ITool
{
    public string Name => "kb_search";
    public string Description => "Search the user's knowledge base (uploaded documents, notes, saved web pages, linked folders). Returns passages with [n] citations (title and page/section).";
    public JsonObject InputSchema => S.Obj(["query"],
        ("query", S.Str("What to look for.")),
        ("collection", S.Str("Collection name to search. Default: all collections.")),
        ("k", S.Int("Number of passages (default 6, max 20).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Search the knowledge base for \"{input.Required("query")}\"");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        // Agents search only their own collections (FR-M3); the main assistant may search all of the user's.
        IReadOnlyCollection<Guid> ids;
        if (ctx.CollectionIds is { } allowed)
        {
            if (allowed.Count == 0) return ToolResult.Fail("This agent has no knowledge collections.");
            ids = input.Str("collection") is { Length: > 0 } name
                ? (await knowledge.FindCollectionAsync(ctx.UserId, name, ct) is { } one && allowed.Contains(one) ? [one] : throw new ToolException($"The agent may not search '{name}'."))
                : allowed;
        }
        else ids = await ResolveCollectionsAsync(knowledge, ctx.UserId, input.Str("collection"), ct);
        var hits = await knowledge.SearchAsync(input.Required("query"), ids, input.Int("k", 6, 1, 20), ctx.PrivateMode, ct);
        if (hits.Count == 0) return ToolResult.Ok("No matching passages in the knowledge base.", untrusted: true);
        var sb = new StringBuilder();
        for (var i = 0; i < hits.Count; i++)
            sb.AppendLine($"[{i + 1}] {hits[i].DocTitle}{(hits[i].Location is { } l ? $" — {l}" : "")}\n{hits[i].Text}\n");
        return ToolResult.Ok(sb.ToString().TrimEnd(), untrusted: true);
    }

    internal static async Task<IReadOnlyCollection<Guid>> ResolveCollectionsAsync(KnowledgeService knowledge, string userId, string? name, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(name))
            return [await knowledge.FindCollectionAsync(userId, name.Trim(), ct) ?? throw new ToolException($"No collection named '{name}'.")];
        return (await knowledge.ListCollectionsAsync(userId, includeChat: false, ct)).Select(c => c.Id).ToList();
    }
}

/// <summary>Adds a web page or an allowed file to a collection (creating it if needed). Changes only the knowledge base.</summary>
public sealed class KbAddTool(KnowledgeService knowledge) : ITool
{
    public string Name => "kb_add";
    public string Description => "Save a web page (url) or a file (path) into a knowledge-base collection so it can be searched later.";
    public JsonObject InputSchema => S.Obj(["collection"],
        ("collection", S.Str("Collection name; created if it does not exist.")),
        ("url", S.Str("Web page or PDF URL to save.")),
        ("path", S.Str("File inside an allowed folder to index.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Add {input.Str("url") ?? input.Str("path")} to the knowledge collection \"{input.Required("collection")}\"");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var name = input.Required("collection");
        var id = await knowledge.FindCollectionAsync(ctx.UserId, name, ct) ?? (await knowledge.CreateCollectionAsync(ctx.UserId, name, ct: ct)).Id;
        DocumentInfo doc = input.Str("url") is { Length: > 0 } url ? await knowledge.AddUrlAsync(ctx.UserId, id, url, ct)
            : input.Str("path") is { Length: > 0 } path ? await knowledge.AddFileAsync(ctx.UserId, id, path, ct: ct)
            : throw new ToolException("Give a url or a path.");
        return ToolResult.Ok($"Queued \"{doc.Title}\" for indexing in collection \"{name}\".");
    }
}
