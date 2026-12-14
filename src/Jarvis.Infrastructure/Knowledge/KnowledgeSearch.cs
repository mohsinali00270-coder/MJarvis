using System.Collections.Concurrent;
using Jarvis.Core.Llm;
using Jarvis.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jarvis.Infrastructure.Knowledge;

/// <summary>Bound from "Jarvis:Knowledge".</summary>
public sealed class KnowledgeOptions
{
    public long MaxUploadBytes { get; set; } = 50_000_000;
    public int MaxDocumentChars { get; set; } = 2_000_000;
    public int ChunkChars { get; set; } = 1200;
    public int ChunkOverlap { get; set; } = 150;
    /// <summary>Sources added to a chat answer.</summary>
    public int TopK { get; set; } = 6;
    /// <summary>Vector-only hits below this cosine similarity are dropped as unrelated.</summary>
    public double MinCosine { get; set; } = 0.35;
    /// <summary>How often linked folders are rescanned in addition to the file watcher.</summary>
    public int RescanMinutes { get; set; } = 10;
}

public sealed record SearchHit(
    Guid ChunkId, Guid DocId, Guid CollectionId, string DocTitle, string? Location, string Text,
    double Score, double? KeywordScore, double? Cosine);

/// <summary>
/// FR-M2 hybrid search: BM25 keyword ranking and cosine-similarity ranking fused with reciprocal rank fusion.
/// Each collection is cached in memory (rebuilt when it changes); vectors are only compared with vectors from the same model.
/// </summary>
public sealed class KnowledgeSearch(IDbContextFactory<JarvisDbContext> dbFactory, IEmbeddingRouter embedder, ILogger<KnowledgeSearch> logger)
{
    private sealed record Entry(Guid ChunkId, Guid DocId, Guid CollectionId, string Title, string? Location, string Text, string? Model, float[]? Vector);

    private sealed class CollectionCache
    {
        public required List<Entry> Entries { get; init; }
        public required Bm25Index Keywords { get; init; }
    }

    private readonly ConcurrentDictionary<Guid, CollectionCache> _cache = new();

    public void Invalidate(Guid collectionId) => _cache.TryRemove(collectionId, out _);

    private async Task<CollectionCache> LoadAsync(Guid collectionId, CancellationToken ct)
    {
        if (_cache.TryGetValue(collectionId, out var c)) return c;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.KbChunks.AsNoTracking()
            .Join(db.KbDocuments.Where(d => d.CollectionId == collectionId && d.Status == Core.Entities.KbDocStatus.Indexed),
                ch => ch.DocId, d => d.DocId, (ch, d) => new { ch.ChunkId, ch.DocId, d.Title, ch.Location, ch.Text, ch.EmbeddingModel, ch.Embedding, ch.Ordinal })
            .OrderBy(x => x.DocId).ThenBy(x => x.Ordinal)
            .ToListAsync(ct);
        var keywords = new Bm25Index();
        var entries = new List<Entry>(rows.Count);
        foreach (var r in rows)
        {
            keywords.Add(r.Title + "\n" + r.Text);
            entries.Add(new Entry(r.ChunkId, r.DocId, collectionId, r.Title, r.Location, r.Text, r.EmbeddingModel, r.Embedding is { } e ? Vectors.FromBytes(e) : null));
        }
        var cache = new CollectionCache { Entries = entries, Keywords = keywords };
        _cache[collectionId] = cache;
        return cache;
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, IReadOnlyCollection<Guid> collectionIds, int take, bool privateMode,
        double minCosine = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || collectionIds.Count == 0) return [];
        var caches = new List<CollectionCache>();
        foreach (var id in collectionIds.Distinct()) caches.Add(await LoadAsync(id, ct));
        var all = caches.SelectMany(c => c.Entries).ToList();
        if (all.Count == 0) return [];

        const int pool = 50;
        // Keyword ranking per collection, merged by score.
        var keyword = new List<(Entry Entry, double Score)>();
        foreach (var c in caches)
            keyword.AddRange(c.Keywords.Search(query, pool).Select(h => (c.Entries[h.Index], h.Score)));
        keyword = keyword.OrderByDescending(k => k.Score).Take(pool).ToList();

        // Vector ranking: embed the query once per model present in the collections.
        var vector = new List<(Entry Entry, double Cosine)>();
        foreach (var group in all.Where(e => e.Vector is not null && e.Model is not null).GroupBy(e => e.Model!))
        {
            float[] q;
            try
            {
                var r = await embedder.EmbedAsync(new EmbeddingRequest { Inputs = [query], PrivateMode = privateMode, RouteOverride = [group.Key] }, ct);
                q = Vectors.Normalize(r.Vectors[0]);
            }
            catch (Exception ex) when (ex is AllProvidersFailedException or LlmException)
            {
                logger.LogInformation("Query embedding with {Model} unavailable; keyword search only for those documents", group.Key);
                continue;
            }
            vector.AddRange(group.Select(e => (e, (double)Vectors.Dot(q, e.Vector!))));
        }
        vector = vector.Where(v => v.Cosine >= minCosine).OrderByDescending(v => v.Cosine).Take(pool).ToList();

        // Reciprocal rank fusion (k = 60).
        var fused = new Dictionary<Guid, (Entry Entry, double Score, double? Kw, double? Cos)>();
        for (var i = 0; i < keyword.Count; i++)
        {
            var (e, s) = keyword[i];
            fused[e.ChunkId] = (e, 1.0 / (60 + i + 1), s, null);
        }
        for (var i = 0; i < vector.Count; i++)
        {
            var (e, cos) = vector[i];
            var add = 1.0 / (60 + i + 1);
            fused[e.ChunkId] = fused.TryGetValue(e.ChunkId, out var f) ? (e, f.Score + add, f.Kw, cos) : (e, add, null, cos);
        }

        return fused.Values.OrderByDescending(f => f.Score).Take(take)
            .Select(f => new SearchHit(f.Entry.ChunkId, f.Entry.DocId, f.Entry.CollectionId, f.Entry.Title, f.Entry.Location, f.Entry.Text,
                Math.Round(f.Score * 1000, 2), f.Kw is { } k ? Math.Round(k, 3) : null, f.Cos is { } c ? Math.Round(c, 3) : null))
            .ToList();
    }
}
