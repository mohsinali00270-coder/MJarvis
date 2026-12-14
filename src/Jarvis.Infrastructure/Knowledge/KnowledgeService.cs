using System.IO.Compression;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Knowledge;

public sealed record CollectionInfo(Guid Id, string Name, string? Description, bool IsChat, int Documents, int Chunks, int Pending, DateTime CreatedAt);
public sealed record DocumentInfo(Guid Id, Guid CollectionId, string Title, string SourceType, string Path, string Status, string? Error,
    int Chunks, long SizeBytes, bool NeedsEmbedding, DateTime CreatedAt, DateTime? IndexedAt);
public sealed record ChunkInfo(int Ordinal, string? Location, string Text, string? EmbeddingModel);
public sealed record LinkedFolderInfo(Guid Id, Guid CollectionId, string Path, string Pattern, bool Enabled, DateTime? LastScanAt, string? LastError);

public interface IIngestionQueue
{
    void Enqueue(Guid docId);
}

/// <summary>Section 10 knowledge base: collections, documents and their indexing state.</summary>
public sealed class KnowledgeService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    WorkspaceGuard guard,
    JarvisPaths paths,
    IIngestionQueue queue,
    KnowledgeSearch search,
    TaskEvents events,
    IAuditLogger audit,
    IOptionsMonitor<KnowledgeOptions> options)
{
    public string StorageFolder(Guid docId) => Path.Combine(paths.DataDirectory, "kb", docId.ToString("N"));

    // ---- Collections (FR-M3) ----

    public async Task<IReadOnlyList<CollectionInfo>> ListCollectionsAsync(string userId, bool includeChat = true, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KbCollections.AsNoTracking().Where(c => c.UserId == userId && (includeChat || c.ConversationId == null))
            .OrderBy(c => c.ConversationId != null).ThenBy(c => c.Name)
            .Select(c => new CollectionInfo(c.Id, c.Name, c.Description, c.ConversationId != null, c.Documents.Count,
                c.Documents.Sum(d => d.ChunkCount), c.Documents.Count(d => d.Status == KbDocStatus.Pending || d.Status == KbDocStatus.Indexing), c.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task<CollectionInfo> CreateCollectionAsync(string userId, string name, string? description = null, Guid? conversationId = null, CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length is 0 or > 120) throw new ToolException("Give the collection a name (up to 120 characters).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.KbCollections.AnyAsync(c => c.UserId == userId && c.Name == name, ct)) throw new ToolException($"A collection named '{name}' already exists.");
        var c = new KbCollection { UserId = userId, Name = name, Description = description?.Trim(), ConversationId = conversationId };
        db.KbCollections.Add(c);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "kb.collection.create", new { c.Id }, ct);
        return new CollectionInfo(c.Id, c.Name, c.Description, conversationId is not null, 0, 0, 0, c.CreatedAt);
    }

    /// <summary>FR-C7: files attached in a chat go into that chat's own collection.</summary>
    public async Task<Guid> ChatCollectionAsync(string userId, Guid conversationId, string title, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.KbCollections.Where(c => c.UserId == userId && c.ConversationId == conversationId).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
        if (existing is { } id) return id;
        var name = $"Chat: {Clip(title, 80)} ({conversationId.ToString("N")[..6]})";
        return (await CreateCollectionAsync(userId, name, "Files attached in a chat.", conversationId, ct)).Id;
    }

    public async Task<bool> DeleteCollectionAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.KbCollections.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        if (c is null) return false;
        var docIds = await db.KbDocuments.Where(d => d.CollectionId == id).Select(d => d.DocId).ToListAsync(ct);
        db.KbLinkedFolders.RemoveRange(db.KbLinkedFolders.Where(f => f.CollectionId == id));
        db.KbCollections.Remove(c);
        await db.SaveChangesAsync(ct);
        foreach (var d in docIds) DeleteStorage(d);
        search.Invalidate(id);
        await audit.LogAsync(userId, "kb.collection.delete", new { id, documents = docIds.Count }, ct);
        events.Publish(id, userId);
        return true;
    }

    public async Task<bool> OwnsCollectionAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KbCollections.AnyAsync(c => c.Id == id && c.UserId == userId, ct);
    }

    public async Task<Guid?> FindCollectionAsync(string userId, string name, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KbCollections.Where(c => c.UserId == userId && c.Name == name).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
    }

    // ---- Documents (FR-M1) ----

    public async Task<IReadOnlyList<DocumentInfo>> ListDocumentsAsync(string userId, Guid collectionId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KbDocuments.AsNoTracking().Where(d => d.CollectionId == collectionId && d.UserId == userId)
            .OrderByDescending(d => d.CreatedAt)
            .Select(d => new DocumentInfo(d.DocId, d.CollectionId, d.Title, d.SourceType, d.Path, d.Status.ToString(), d.Error, d.ChunkCount, d.SizeBytes, d.NeedsEmbedding, d.CreatedAt, d.IndexedAt))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ChunkInfo>> ChunksAsync(string userId, Guid docId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.KbDocuments.AnyAsync(d => d.DocId == docId && d.UserId == userId, ct)) return [];
        return await db.KbChunks.AsNoTracking().Where(c => c.DocId == docId).OrderBy(c => c.Ordinal)
            .Select(c => new ChunkInfo(c.Ordinal, c.Location, c.Text, c.EmbeddingModel)).ToListAsync(ct);
    }

    /// <summary>Stores an uploaded file (kept for re-indexing) and queues it. Code zips become one document per file.</summary>
    public async Task<IReadOnlyList<DocumentInfo>> AddUploadAsync(string userId, Guid collectionId, string fileName, Stream content, CancellationToken ct = default)
    {
        await RequireCollectionAsync(userId, collectionId, ct);
        var safeName = SafeFileName(fileName);
        if (Path.GetExtension(safeName).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return await AddZipAsync(userId, collectionId, safeName, content, ct);
        if (!TextExtraction.IsSupported(safeName)) throw new ToolException($"'{safeName}' is not a supported type (PDF, DOCX, XLSX, PPTX, images, text, Markdown, code, or a .zip of code).");

        var doc = NewDoc(userId, collectionId, safeName, safeName, TextExtraction.ImageExtensions.Contains(Path.GetExtension(safeName)) ? "image" : "upload");
        var dir = StorageFolder(doc.DocId);
        Directory.CreateDirectory(dir);
        var stored = Path.Combine(dir, safeName);
        await using (var file = File.Create(stored)) await CopyLimitedAsync(content, file, options.CurrentValue.MaxUploadBytes, ct);
        doc.StoredFile = stored;
        doc.SizeBytes = new FileInfo(stored).Length;
        return [await SaveAndQueueAsync(doc, ct)];
    }

    private async Task<IReadOnlyList<DocumentInfo>> AddZipAsync(string userId, Guid collectionId, string zipName, Stream content, CancellationToken ct)
    {
        await using var buffer = new MemoryStream();
        await CopyLimitedAsync(content, buffer, options.CurrentValue.MaxUploadBytes, ct);
        buffer.Position = 0;
        using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        var result = new List<DocumentInfo>();
        long total = 0;
        foreach (var entry in zip.Entries.Where(e => e.Length > 0 && !e.FullName.EndsWith('/')).Take(5000))
        {
            var rel = entry.FullName.Replace('\\', '/');
            if (ProjectFiles.IsIgnored(rel) || !TextExtraction.IsSupported(rel) || entry.Length > 5_000_000) continue;
            total += entry.Length;
            if (total > options.CurrentValue.MaxUploadBytes * 4) throw new ToolException("The zip is too large when extracted.");
            var doc = NewDoc(userId, collectionId, $"{zipName}/{rel}", rel, "upload");
            var dir = StorageFolder(doc.DocId);
            Directory.CreateDirectory(dir);
            var stored = Path.Combine(dir, SafeFileName(Path.GetFileName(rel))); // flat name: no zip-slip
            entry.ExtractToFile(stored, overwrite: true);
            doc.StoredFile = stored;
            doc.SizeBytes = entry.Length;
            result.Add(await SaveAndQueueAsync(doc, ct));
        }
        if (result.Count == 0) throw new ToolException("The zip has no supported files.");
        return result;
    }

    /// <summary>Indexes a file in an allowed folder in place (re-read on re-index).</summary>
    public async Task<DocumentInfo> AddFileAsync(string userId, Guid collectionId, string path, Guid? linkedFolderId = null, CancellationToken ct = default)
    {
        await RequireCollectionAsync(userId, collectionId, ct);
        var full = guard.Resolve(path);
        if (!File.Exists(full)) throw new ToolException($"File not found: {guard.Display(full)}");
        if (!TextExtraction.IsSupported(full)) throw new ToolException($"'{Path.GetFileName(full)}' is not a supported type.");
        var doc = NewDoc(userId, collectionId, full, Path.GetFileName(full), linkedFolderId is null ? "file" : "folder");
        doc.LinkedFolderId = linkedFolderId;
        doc.SizeBytes = new FileInfo(full).Length;
        return await SaveAndQueueAsync(doc, ct);
    }

    public async Task<DocumentInfo> AddUrlAsync(string userId, Guid collectionId, string url, CancellationToken ct = default)
    {
        await RequireCollectionAsync(userId, collectionId, ct);
        var uri = SafeWeb.ParseUrl(url);
        return await SaveAndQueueAsync(NewDoc(userId, collectionId, uri.ToString(), uri.Host + uri.AbsolutePath, "url"), ct);
    }

    public async Task<DocumentInfo> AddNoteAsync(string userId, Guid collectionId, string title, string text, CancellationToken ct = default)
    {
        await RequireCollectionAsync(userId, collectionId, ct);
        if (string.IsNullOrWhiteSpace(text)) throw new ToolException("The note is empty.");
        var doc = NewDoc(userId, collectionId, "note", string.IsNullOrWhiteSpace(title) ? Clip(text.Split('\n')[0], 80) : title.Trim(), "note");
        var dir = StorageFolder(doc.DocId);
        Directory.CreateDirectory(dir);
        doc.StoredFile = Path.Combine(dir, "note.md");
        await File.WriteAllTextAsync(doc.StoredFile, $"# {doc.Title}\n\n{text.Trim()}\n", ct);
        doc.SizeBytes = new FileInfo(doc.StoredFile).Length;
        return await SaveAndQueueAsync(doc, ct);
    }

    public async Task<bool> ReindexAsync(string userId, Guid docId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.KbDocuments.FirstOrDefaultAsync(x => x.DocId == docId && x.UserId == userId, ct);
        if (d is null) return false;
        d.Status = KbDocStatus.Pending;
        d.ContentHash = null; // force re-extraction
        d.Error = null;
        await db.SaveChangesAsync(ct);
        queue.Enqueue(docId);
        events.Publish(d.CollectionId, userId);
        return true;
    }

    /// <summary>Re-embeds everything in a collection, e.g. after changing the embedding model.</summary>
    public async Task<int> ReindexCollectionAsync(string userId, Guid collectionId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.KbDocuments.Where(d => d.CollectionId == collectionId && d.UserId == userId).Select(d => d.DocId).ToListAsync(ct);
        foreach (var id in ids) await ReindexAsync(userId, id, ct);
        return ids.Count;
    }

    public async Task<bool> DeleteDocumentAsync(string userId, Guid docId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var d = await db.KbDocuments.FirstOrDefaultAsync(x => x.DocId == docId && x.UserId == userId, ct);
        if (d is null) return false;
        db.KbDocuments.Remove(d);
        await db.SaveChangesAsync(ct);
        DeleteStorage(docId);
        search.Invalidate(d.CollectionId);
        await audit.LogAsync(userId, "kb.document.delete", new { docId }, ct);
        events.Publish(d.CollectionId, userId);
        return true;
    }

    // ---- Linked folders (FR-M5) ----

    public async Task<IReadOnlyList<LinkedFolderInfo>> ListFoldersAsync(string userId, Guid collectionId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.KbLinkedFolders.AsNoTracking().Where(f => f.CollectionId == collectionId && f.UserId == userId)
            .Select(f => new LinkedFolderInfo(f.Id, f.CollectionId, f.Path, f.Pattern, f.Enabled, f.LastScanAt, f.LastError)).ToListAsync(ct);
    }

    public async Task<LinkedFolderInfo> LinkFolderAsync(string userId, Guid collectionId, string path, string? pattern, CancellationToken ct = default)
    {
        await RequireCollectionAsync(userId, collectionId, ct);
        var full = guard.Resolve(path);
        if (!Directory.Exists(full)) throw new ToolException($"Folder not found: {guard.Display(full)}");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.KbLinkedFolders.AnyAsync(f => f.CollectionId == collectionId && f.Path == full, ct)) throw new ToolException("That folder is already linked.");
        var f = new KbLinkedFolder { UserId = userId, CollectionId = collectionId, Path = full, Pattern = pattern?.Trim() ?? "" };
        db.KbLinkedFolders.Add(f);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "kb.folder.link", new { f.Id, path = guard.Display(full) }, ct);
        FolderLinked?.Invoke(f.Id);
        return new LinkedFolderInfo(f.Id, f.CollectionId, f.Path, f.Pattern, f.Enabled, null, null);
    }

    public async Task<bool> UnlinkFolderAsync(string userId, Guid folderId, bool removeDocuments, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var f = await db.KbLinkedFolders.FirstOrDefaultAsync(x => x.Id == folderId && x.UserId == userId, ct);
        if (f is null) return false;
        db.KbLinkedFolders.Remove(f);
        var docs = await db.KbDocuments.Where(d => d.LinkedFolderId == folderId).ToListAsync(ct);
        if (removeDocuments) db.KbDocuments.RemoveRange(docs);
        else foreach (var d in docs) d.LinkedFolderId = null;
        await db.SaveChangesAsync(ct);
        search.Invalidate(f.CollectionId);
        FolderLinked?.Invoke(folderId);
        return true;
    }

    /// <summary>Raised when folders are linked or unlinked, so the watcher refreshes.</summary>
    public event Action<Guid>? FolderLinked;

    /// <summary>
    /// Brings a linked folder in sync: new files are added, changed ones re-indexed (by hash), deleted ones removed.
    /// Called by the watcher and the periodic rescan.
    /// </summary>
    public async Task<(int Added, int Changed, int Removed)> SyncFolderAsync(Guid folderId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var folder = await db.KbLinkedFolders.FirstOrDefaultAsync(f => f.Id == folderId, ct);
        if (folder is null || !folder.Enabled) return (0, 0, 0);
        int added = 0, changed = 0, removed = 0;
        try
        {
            var root = guard.Resolve(folder.Path);
            var patterns = folder.Pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var files = ProjectFiles.Enumerate(root, 20_000)
                .Where(rel => TextExtraction.IsSupported(rel) && (patterns.Length == 0 || patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, Path.GetFileName(rel)))))
                .Select(rel => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var docs = await db.KbDocuments.Where(d => d.LinkedFolderId == folderId).ToListAsync(ct);
            var byPath = docs.ToDictionary(d => d.Path, StringComparer.OrdinalIgnoreCase);

            foreach (var d in docs.Where(d => !files.Contains(d.Path)))
            {
                db.KbDocuments.Remove(d);
                removed++;
            }
            foreach (var path in files)
            {
                if (byPath.TryGetValue(path, out var d))
                {
                    if (d.Status == KbDocStatus.Indexing || d.Status == KbDocStatus.Pending) continue;
                    if (d.ContentHash == HashFile(path)) continue;
                    d.Status = KbDocStatus.Pending;
                    changed++;
                }
                else
                {
                    var doc = NewDoc(folder.UserId, folder.CollectionId, path, Path.GetRelativePath(root, path).Replace('\\', '/'), "folder");
                    doc.LinkedFolderId = folderId;
                    doc.SizeBytes = new FileInfo(path).Length;
                    db.KbDocuments.Add(doc);
                    added++;
                }
            }
            folder.LastScanAt = DateTime.UtcNow;
            folder.LastError = null;
            await db.SaveChangesAsync(ct);
            foreach (var d in db.ChangeTracker.Entries<KbDocument>().Where(e => e.Entity.LinkedFolderId == folderId && e.Entity.Status == KbDocStatus.Pending).Select(e => e.Entity.DocId))
                queue.Enqueue(d);
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException)
        {
            folder.LastError = ex.Message;
            folder.LastScanAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        if (removed > 0) search.Invalidate(folder.CollectionId);
        if (added + changed + removed > 0) events.Publish(folder.CollectionId, folder.UserId);
        return (added, changed, removed);
    }

    public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, IReadOnlyCollection<Guid> collectionIds, int take, bool privateMode, CancellationToken ct = default) =>
        search.SearchAsync(query, collectionIds, take, privateMode, options.CurrentValue.MinCosine, ct);

    // ---- helpers ----

    private async Task RequireCollectionAsync(string userId, Guid collectionId, CancellationToken ct)
    {
        if (!await OwnsCollectionAsync(userId, collectionId, ct)) throw new ToolException("Collection not found.");
    }

    private static KbDocument NewDoc(string userId, Guid collectionId, string path, string title, string sourceType) => new()
    {
        UserId = userId, CollectionId = collectionId, Path = path, Title = Clip(title, 300), SourceType = sourceType,
    };

    private async Task<DocumentInfo> SaveAndQueueAsync(KbDocument doc, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.KbDocuments.Add(doc);
        await db.SaveChangesAsync(ct);
        queue.Enqueue(doc.DocId);
        await audit.LogAsync(doc.UserId, "kb.document.add", new { doc.DocId, doc.SourceType }, ct);
        events.Publish(doc.CollectionId, doc.UserId);
        return new DocumentInfo(doc.DocId, doc.CollectionId, doc.Title, doc.SourceType, doc.Path, doc.Status.ToString(), null, 0, doc.SizeBytes, false, doc.CreatedAt, null);
    }

    private void DeleteStorage(Guid docId)
    {
        var dir = StorageFolder(docId);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* file in use; harmless leftover */ }
    }

    internal static string HashFile(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    internal static string SafeFileName(string name)
    {
        var n = Path.GetFileName(name.Replace('\\', '/'));
        foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        n = n.Trim().TrimStart('.');
        return n.Length == 0 ? "file" : n.Length > 150 ? n[..150] : n;
    }

    private static async Task CopyLimitedAsync(Stream from, Stream to, long max, CancellationToken ct)
    {
        var buf = new byte[81920];
        long total = 0;
        int n;
        while ((n = await from.ReadAsync(buf, ct)) > 0)
        {
            total += n;
            if (total > max) throw new ToolException($"The file is larger than {max / 1_000_000} MB.");
            await to.WriteAsync(buf.AsMemory(0, n), ct);
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>
/// Background indexing: extract → chunk → embed → store. If no embedding model is reachable the document is still
/// keyword-searchable and its vectors are filled in later by the periodic retry.
/// </summary>
public sealed class IngestionWorker(
    IDbContextFactory<JarvisDbContext> dbFactory,
    TextExtraction extraction,
    IEmbeddingRouter embedder,
    KnowledgeSearch search,
    UserSettingsService userSettings,
    WorkspaceGuard guard,
    JarvisPaths paths,
    TaskEvents events,
    IOptionsMonitor<KnowledgeOptions> options,
    ILogger<IngestionWorker> logger) : BackgroundService, IIngestionQueue
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();

    public void Enqueue(Guid docId) => _queue.Writer.TryWrite(docId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(stoppingToken))
        {
            // Documents cut off by a restart are picked up again.
            foreach (var id in await db.KbDocuments.Where(d => d.Status == KbDocStatus.Pending || d.Status == KbDocStatus.Indexing).Select(d => d.DocId).ToListAsync(stoppingToken))
                Enqueue(id);
        }
        _ = RetryEmbeddingsLoopAsync(stoppingToken);
        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try { await IndexAsync(id, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { logger.LogError(ex, "Indexing document {DocId} failed", id); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task IndexAsync(Guid docId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.KbDocuments.FirstOrDefaultAsync(d => d.DocId == docId, ct);
        if (doc is null) return;
        var settings = await userSettings.GetAsync(doc.UserId, ct);
        doc.Status = KbDocStatus.Indexing;
        doc.Error = null;
        await db.SaveChangesAsync(ct);
        events.Publish(doc.CollectionId, doc.UserId);

        try
        {
            string text;
            string? fileForChunking = doc.Title;
            switch (doc.SourceType)
            {
                case "url":
                    var dir = Path.Combine(paths.DataDirectory, "kb", doc.DocId.ToString("N"));
                    var (title, body) = await extraction.FromUrlAsync(doc.Path, dir, ct);
                    doc.Title = Clip(title, 300);
                    text = $"# {title}\nSource: {doc.Path}\n\n{body}";
                    Directory.CreateDirectory(dir);
                    doc.StoredFile = Path.Combine(dir, "page.md");
                    await File.WriteAllTextAsync(doc.StoredFile, text, ct);
                    fileForChunking = null;
                    break;
                case "file" or "folder":
                    var full = guard.Resolve(doc.Path); // still allowed?
                    var hash = KnowledgeService.HashFile(full);
                    if (hash == doc.ContentHash && doc.ChunkCount > 0)
                    {
                        doc.Status = KbDocStatus.Indexed;
                        await db.SaveChangesAsync(ct);
                        return;
                    }
                    doc.ContentHash = hash;
                    doc.SizeBytes = new FileInfo(full).Length;
                    text = await extraction.FromFileAsync(full, settings.PrivateMode, ct);
                    break;
                default:
                    if (doc.StoredFile is null) throw new ToolException("The stored copy of this document is missing.");
                    doc.ContentHash = KnowledgeService.HashFile(doc.StoredFile);
                    text = await extraction.FromFileAsync(doc.StoredFile, settings.PrivateMode, ct);
                    break;
            }

            var o = options.CurrentValue;
            if (text.Length > o.MaxDocumentChars) text = text[..o.MaxDocumentChars];
            var drafts = TextChunker.Chunk(text, fileForChunking, o.ChunkChars, o.ChunkOverlap);
            if (drafts.Count == 0) throw new ToolException("No text found in this document.");

            await db.KbChunks.Where(c => c.DocId == doc.DocId).ExecuteDeleteAsync(ct);
            var chunks = drafts.Select(d => new KbChunk { DocId = doc.DocId, Ordinal = d.Ordinal, Text = d.Text, Location = d.Location }).ToList();
            doc.NeedsEmbedding = !await TryEmbedAsync(chunks, doc.Title, settings.PrivateMode, ct);
            db.KbChunks.AddRange(chunks);
            doc.ChunkCount = chunks.Count;
            doc.Status = KbDocStatus.Indexed;
            doc.IndexedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Indexed {Title}: {Chunks} chunks{Note}", doc.Title, chunks.Count, doc.NeedsEmbedding ? " (keyword only, no embedding model)" : "");
        }
        catch (Exception ex) when (ex is ToolException or IOException or InvalidDataException or UnauthorizedAccessException || ex.GetType().Namespace?.StartsWith("UglyToad") == true || ex is DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
        {
            doc.Status = KbDocStatus.Failed;
            doc.Error = ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        search.Invalidate(doc.CollectionId);
        events.Publish(doc.CollectionId, doc.UserId);
    }

    /// <summary>Embeds "title + chunk" so short chunks keep their document's context. Returns false when no model was available.</summary>
    private async Task<bool> TryEmbedAsync(List<KbChunk> chunks, string title, bool privateMode, CancellationToken ct)
    {
        try
        {
            var r = await embedder.EmbedAsync(new EmbeddingRequest { Inputs = chunks.Select(c => $"{title}\n{c.Text}").ToList(), PrivateMode = privateMode }, ct);
            for (var i = 0; i < chunks.Count; i++)
            {
                chunks[i].Embedding = Vectors.ToBytes(Vectors.Normalize(r.Vectors[i]));
                chunks[i].EmbeddingModel = r.Model;
            }
            return true;
        }
        catch (Exception ex) when (ex is AllProvidersFailedException or LlmException)
        {
            logger.LogInformation("No embedding model available ({Message}); document stays keyword-searchable", ex.Message.Split('\n')[0]);
            return false;
        }
    }

    private async Task RetryEmbeddingsLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await RetryEmbeddingsAsync(ct);
        }
        catch (OperationCanceledException) { }
    }

    internal async Task<int> RetryEmbeddingsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var docs = await db.KbDocuments.Where(d => d.NeedsEmbedding && d.Status == KbDocStatus.Indexed).Take(50).ToListAsync(ct);
        var fixedCount = 0;
        foreach (var doc in docs)
        {
            var chunks = await db.KbChunks.Where(c => c.DocId == doc.DocId).OrderBy(c => c.Ordinal).ToListAsync(ct);
            var settings = await userSettings.GetAsync(doc.UserId, ct);
            if (!await TryEmbedAsync(chunks, doc.Title, settings.PrivateMode, ct)) break; // still no model: try again later
            doc.NeedsEmbedding = false;
            await db.SaveChangesAsync(ct);
            search.Invalidate(doc.CollectionId);
            fixedCount++;
        }
        return fixedCount;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>FR-M5: watches linked folders and re-indexes changed files (debounced), plus a periodic full rescan.</summary>
public sealed class FolderWatcher(
    IDbContextFactory<JarvisDbContext> dbFactory,
    KnowledgeService knowledge,
    IOptionsMonitor<KnowledgeOptions> options,
    ILogger<FolderWatcher> logger) : BackgroundService
{
    private readonly Dictionary<Guid, FileSystemWatcher> _watchers = [];
    private readonly Channel<Guid> _dirty = Channel.CreateUnbounded<Guid>();
    private readonly object _gate = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        knowledge.FolderLinked += id => _dirty.Writer.TryWrite(id);
        await RefreshWatchersAsync(stoppingToken, syncAll: true);
        _ = RescanLoopAsync(stoppingToken);

        var pending = new HashSet<Guid>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var id = await _dirty.Reader.ReadAsync(stoppingToken);
                pending.Add(id);
                // Debounce: collect events for 2 seconds (editors save in bursts).
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                while (_dirty.Reader.TryRead(out var more)) pending.Add(more);
                await RefreshWatchersAsync(stoppingToken, syncAll: false);
                foreach (var folderId in pending)
                {
                    var (a, c, r) = await knowledge.SyncFolderAsync(folderId, stoppingToken);
                    if (a + c + r > 0) logger.LogInformation("Linked folder {Id}: +{Added} ~{Changed} -{Removed}", folderId, a, c, r);
                }
                pending.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RescanLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, options.CurrentValue.RescanMinutes)), ct);
                await RefreshWatchersAsync(ct, syncAll: true);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshWatchersAsync(CancellationToken ct, bool syncAll)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var folders = await db.KbLinkedFolders.AsNoTracking().Where(f => f.Enabled).ToListAsync(ct);
        lock (_gate)
        {
            foreach (var gone in _watchers.Keys.Except(folders.Select(f => f.Id)).ToList())
            {
                _watchers[gone].Dispose();
                _watchers.Remove(gone);
            }
            foreach (var f in folders.Where(f => !_watchers.ContainsKey(f.Id) && Directory.Exists(f.Path)))
            {
                try
                {
                    var w = new FileSystemWatcher(f.Path) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName };
                    var id = f.Id;
                    FileSystemEventHandler h = (_, e) => { if (!Code.ProjectFiles.IsIgnored(Path.GetRelativePath(f.Path, e.FullPath))) _dirty.Writer.TryWrite(id); };
                    w.Created += h;
                    w.Changed += h;
                    w.Deleted += h;
                    w.Renamed += (_, e) => _dirty.Writer.TryWrite(id);
                    w.Error += (_, e) => _dirty.Writer.TryWrite(id); // buffer overflow: rescan
                    w.EnableRaisingEvents = true;
                    _watchers[f.Id] = w;
                    _dirty.Writer.TryWrite(f.Id); // initial sync
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException)
                {
                    logger.LogWarning("Cannot watch {Path}: {Message}", f.Path, ex.Message);
                }
            }
        }
        if (syncAll) foreach (var f in folders) _dirty.Writer.TryWrite(f.Id);
    }

    public override void Dispose()
    {
        lock (_gate) foreach (var w in _watchers.Values) w.Dispose();
        base.Dispose();
    }
}
