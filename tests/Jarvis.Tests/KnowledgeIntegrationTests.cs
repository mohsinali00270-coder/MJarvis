using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Knowledge;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>Deterministic bag-of-words embeddings: texts sharing words get similar vectors.</summary>
internal sealed class FakeEmbedder : IEmbeddingRouter
{
    public bool Available { get; set; } = true;
    public int Calls;

    public Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Calls);
        if (!Available) throw new AllProvidersFailedException(["ollama:nomic-embed-text: Transient - connection refused"]);
        var vectors = request.Inputs.Select(text =>
        {
            var v = new float[64];
            foreach (var t in Bm25Index.Tokenize(text)) v[(int)((uint)t.GetHashCode() % 64)] += 1;
            v[63] += 0.01f; // never all-zero
            return v;
        }).ToList();
        return Task.FromResult(new EmbeddingResult(vectors, "fake:bow"));
    }
}

/// <summary>Chat model stand-in that records prompts; replies are queued per task type.</summary>
internal sealed class PromptRecorder : IModelRouter
{
    public ConcurrentQueue<LlmRequest> Requests { get; } = new();
    public Dictionary<LlmTaskType, Queue<string>> Replies { get; } = new();
    /// <summary>Used when a task type has no queued reply (background work may call at any time).</summary>
    public Dictionary<LlmTaskType, string> Defaults { get; } = new();

    public IAsyncEnumerable<RoutedChunk> StreamAsync(LlmRequest request, CancellationToken ct = default)
    {
        Requests.Enqueue(request);
        string text;
        lock (Replies)
            text = Replies.TryGetValue(request.TaskType, out var q) && q.Count > 0 ? q.Dequeue() : Defaults.GetValueOrDefault(request.TaskType, "ok");
        return Text(text);
    }

    public void Reply(LlmTaskType type, string text)
    {
        if (!Replies.TryGetValue(type, out var q)) Replies[type] = q = new Queue<string>();
        q.Enqueue(text);
    }

    private static async IAsyncEnumerable<RoutedChunk> Text(string text, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return new RoutedChunk("fake", "m", new LlmChunk(text));
        yield return new RoutedChunk("fake", "m", new LlmChunk("", true, 1, 1));
    }
}

internal sealed class RecordingIngestion : IIngestionQueue
{
    public ConcurrentQueue<Guid> Items { get; } = new();
    public void Enqueue(Guid docId) => Items.Enqueue(docId);
}

internal sealed class KbHarness : IAsyncDisposable
{
    public const string User = "u1";
    private readonly TempDir _tmp = new();
    public ServiceProvider Services { get; }
    public FakeEmbedder Embedder { get; } = new();
    public PromptRecorder Model { get; } = new();
    public RecordingIngestion Queue { get; } = new();
    public KnowledgeService Kb => Services.GetRequiredService<KnowledgeService>();
    public MemoryService Memory => Services.GetRequiredService<MemoryService>();
    public IngestionWorker Worker => Services.GetRequiredService<IngestionWorker>();
    public string Workspace => Services.GetRequiredService<WorkspaceGuard>().Workspace;

    private KbHarness()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite",
            ["ConnectionStrings:Jarvis"] = $"Data Source={Path.Combine(_tmp.Path, "test.db")}",
            ["Jarvis:HistoryWindow"] = "6",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddJarvisInfrastructure(config, Path.Combine(_tmp.Path, "data"));
        services.AddSingleton<IEmbeddingRouter>(Embedder);
        services.AddSingleton<IModelRouter>(Model);
        services.AddSingleton<IIngestionQueue>(Queue);
        Services = services.BuildServiceProvider();
    }

    public static async Task<KbHarness> CreateAsync()
    {
        var h = new KbHarness();
        await h.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        await using var db = await h.Services.GetRequiredService<IDbContextFactory<JarvisDbContext>>().CreateDbContextAsync();
        db.Users.AddRange(new AppUser { Id = User, UserName = "owner@x" }, new AppUser { Id = "u2", UserName = "other@x" });
        await db.SaveChangesAsync();
        return h;
    }

    public async Task IndexQueuedAsync()
    {
        while (Queue.Items.TryDequeue(out var id)) await Worker.IndexAsync(id, default);
    }

    public static Stream Text(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _tmp.Dispose();
    }
}

public class KnowledgeIntegrationTests
{
    [Fact]
    public async Task Upload_index_and_hybrid_search_with_locations()
    {
        await using var h = await KbHarness.CreateAsync();
        var c = await h.Kb.CreateCollectionAsync(KbHarness.User, "Robot");
        await h.Kb.AddUploadAsync(KbHarness.User, c.Id, "drivers.md", KbHarness.Text("# Motor drivers\nThe TB6612FNG drives two DC motors at 1.2 A each.\n\n# Batteries\nA 2S LiPo gives 7.4 V nominal."));

        var docx = Path.Combine(h.Workspace, "esp.docx");
        DocCreateTool.WriteDocx(docx, "# ESP32 pins\nGPIO 34 to 39 are input only and have no pull-ups.");
        await using (var s = File.OpenRead(docx)) await h.Kb.AddUploadAsync(KbHarness.User, c.Id, "esp.docx", s);
        await h.IndexQueuedAsync();

        var docs = await h.Kb.ListDocumentsAsync(KbHarness.User, c.Id);
        Assert.All(docs, d => Assert.Equal("Indexed", d.Status));
        Assert.All(docs, d => Assert.False(d.NeedsEmbedding));
        var chunks = await h.Kb.ChunksAsync(KbHarness.User, docs.Single(d => d.Title == "drivers.md").Id);
        Assert.Contains(chunks, ch => ch.Location == "§ Batteries" && ch.EmbeddingModel == "fake:bow");

        var hits = await h.Kb.SearchAsync("which GPIO pins are input only", [c.Id], 3, false);
        Assert.Equal("esp.docx", hits[0].DocTitle);
        Assert.NotNull(hits[0].KeywordScore);
        Assert.NotNull(hits[0].Cosine);

        var battery = await h.Kb.SearchAsync("lipo voltage", [c.Id], 3, false);
        Assert.Equal("§ Batteries", battery[0].Location);
    }

    [Fact]
    public async Task Collections_are_isolated_and_private()
    {
        await using var h = await KbHarness.CreateAsync();
        var a = await h.Kb.CreateCollectionAsync(KbHarness.User, "A");
        var b = await h.Kb.CreateCollectionAsync(KbHarness.User, "B");
        await h.Kb.AddNoteAsync(KbHarness.User, a.Id, "Secret plan", "The launch codename is BLUEBIRD.");
        await h.IndexQueuedAsync();

        Assert.Empty(await h.Kb.SearchAsync("codename bluebird", [b.Id], 5, false));
        Assert.NotEmpty(await h.Kb.SearchAsync("codename bluebird", [a.Id], 5, false));
        await Assert.ThrowsAsync<ToolException>(() => h.Kb.AddNoteAsync("u2", a.Id, "x", "y"));
        Assert.Empty(await h.Kb.ListDocumentsAsync("u2", a.Id));
        Assert.False(await h.Kb.DeleteCollectionAsync("u2", a.Id));
        await Assert.ThrowsAsync<ToolException>(() => h.Kb.CreateCollectionAsync(KbHarness.User, "A"));
    }

    [Fact]
    public async Task Keyword_only_without_an_embedding_model_then_vectors_are_filled_in()
    {
        await using var h = await KbHarness.CreateAsync();
        h.Embedder.Available = false;
        var c = await h.Kb.CreateCollectionAsync(KbHarness.User, "Notes");
        await h.Kb.AddNoteAsync(KbHarness.User, c.Id, "Wi-Fi", "The workshop Wi-Fi network is called Garage5G.");
        await h.IndexQueuedAsync();

        var doc = (await h.Kb.ListDocumentsAsync(KbHarness.User, c.Id)).Single();
        Assert.Equal("Indexed", doc.Status);
        Assert.True(doc.NeedsEmbedding);
        var hit = Assert.Single(await h.Kb.SearchAsync("workshop wifi network", [c.Id], 5, false));
        Assert.Null(hit.Cosine);

        h.Embedder.Available = true;
        Assert.Equal(1, await h.Worker.RetryEmbeddingsAsync(default));
        Assert.False((await h.Kb.ListDocumentsAsync(KbHarness.User, c.Id)).Single().NeedsEmbedding);
        Assert.Equal("fake:bow", (await h.Kb.ChunksAsync(KbHarness.User, doc.Id)).Single().EmbeddingModel);
        Assert.NotNull((await h.Kb.SearchAsync("workshop Wi-Fi network", [c.Id], 5, false))[0].Cosine);
    }

    [Fact]
    public async Task Code_zip_becomes_one_document_per_file_and_bad_inputs_fail_cleanly()
    {
        await using var h = await KbHarness.CreateAsync();
        var c = await h.Kb.CreateCollectionAsync(KbHarness.User, "Repo");
        var zip = new MemoryStream();
        using (var a = new ZipArchive(zip, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(a.CreateEntry("app/OrderService.cs").Open())) w.Write("class OrderService { decimal Discount() => 0.1m; }");
            using (var w = new StreamWriter(a.CreateEntry("app/node_modules/x/index.js").Open())) w.Write("x");
            using (var w = new StreamWriter(a.CreateEntry("../../evil.md").Open())) w.Write("# evil");
        }
        zip.Position = 0;
        var added = await h.Kb.AddUploadAsync(KbHarness.User, c.Id, "repo.zip", zip);
        Assert.Equal(2, added.Count); // OrderService.cs and evil.md (stored under a flat safe name)
        Assert.DoesNotContain(added, d => d.Title.Contains("node_modules"));

        await Assert.ThrowsAsync<ToolException>(() => h.Kb.AddUploadAsync(KbHarness.User, c.Id, "tool.exe", new MemoryStream([1, 2])));
        await h.Kb.AddUrlAsync(KbHarness.User, c.Id, "http://localhost:9/secret");
        await h.Kb.AddUploadAsync(KbHarness.User, c.Id, "photo.png", new MemoryStream([137, 80, 78, 71]));
        await h.IndexQueuedAsync();

        var docs = await h.Kb.ListDocumentsAsync(KbHarness.User, c.Id);
        Assert.Contains(docs, d => d.Title.EndsWith("OrderService.cs") && d.Status == "Indexed");
        Assert.Contains(docs, d => d.SourceType == "url" && d.Status == "Failed" && d.Error!.Contains("private or local"));
        Assert.Contains(docs, d => d.SourceType == "image" && d.Status is "Indexed" or "Failed");
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "evil.md")));

        var hits = await h.Kb.SearchAsync("discount in order service", [c.Id], 3, false);
        Assert.StartsWith("lines 1–", hits[0].Location);
    }

    [Fact]
    public async Task Linked_folder_sync_adds_updates_and_removes()
    {
        await using var h = await KbHarness.CreateAsync();
        var c = await h.Kb.CreateCollectionAsync(KbHarness.User, "Docs");
        var dir = Path.Combine(h.Workspace, "manuals");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.md"), "# Arm\nThe arm has 4 servos.");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "Base uses mecanum wheels.");
        File.WriteAllText(Path.Combine(dir, "ignore.bin"), "\0\0");
        await Assert.ThrowsAsync<ToolException>(() => h.Kb.LinkFolderAsync(KbHarness.User, c.Id, Path.GetTempPath(), null)); // not allowed
        var folder = await h.Kb.LinkFolderAsync(KbHarness.User, c.Id, dir, "*.md;*.txt");

        Assert.Equal((2, 0, 0), await h.Kb.SyncFolderAsync(folder.Id));
        await h.IndexQueuedAsync();
        Assert.Contains("servo", (await h.Kb.SearchAsync("how many servos", [c.Id], 1, false))[0].Text);

        File.WriteAllText(Path.Combine(dir, "a.md"), "# Arm\nThe arm now has 6 servos.");
        File.Delete(Path.Combine(dir, "b.txt"));
        File.WriteAllText(Path.Combine(dir, "c.md"), "Gripper is parallel.");
        Assert.Equal((1, 1, 1), await h.Kb.SyncFolderAsync(folder.Id));
        await h.IndexQueuedAsync();
        Assert.Equal((0, 0, 0), await h.Kb.SyncFolderAsync(folder.Id)); // unchanged files are skipped by hash

        Assert.Contains("6 servos", (await h.Kb.SearchAsync("servos", [c.Id], 1, false))[0].Text);
        Assert.DoesNotContain(await h.Kb.ListDocumentsAsync(KbHarness.User, c.Id), d => d.Title == "b.txt");
    }

    [Fact]
    public async Task Delete_removes_chunks_storage_and_search_results()
    {
        await using var h = await KbHarness.CreateAsync();
        var c = await h.Kb.CreateCollectionAsync(KbHarness.User, "Tmp");
        var doc = (await h.Kb.AddUploadAsync(KbHarness.User, c.Id, "x.md", KbHarness.Text("Zebra crossings are striped.")))[0];
        await h.IndexQueuedAsync();
        Assert.NotEmpty(await h.Kb.SearchAsync("zebra", [c.Id], 1, false));
        Assert.True(Directory.Exists(h.Kb.StorageFolder(doc.Id)));

        Assert.True(await h.Kb.DeleteDocumentAsync(KbHarness.User, doc.Id));
        Assert.Empty(await h.Kb.SearchAsync("zebra", [c.Id], 1, false));
        Assert.False(Directory.Exists(h.Kb.StorageFolder(doc.Id)));
        Assert.Empty(await h.Kb.ChunksAsync(KbHarness.User, doc.Id));
    }

    [Fact]
    public async Task Kb_tools_for_the_planner()
    {
        await using var h = await KbHarness.CreateAsync();
        var add = h.Services.GetServices<ITool>().Single(t => t.Name == "kb_add");
        var search = h.Services.GetServices<ITool>().Single(t => t.Name == "kb_search");
        File.WriteAllText(Path.Combine(h.Workspace, "bom.md"), "The BOM total is 4,250 PKR.");
        var r = await add.ExecuteAsync(new System.Text.Json.Nodes.JsonObject { ["collection"] = "Robot", ["path"] = "bom.md" }, new ToolContext { UserId = KbHarness.User }, default);
        Assert.True(r.Success);
        await h.IndexQueuedAsync();
        var found = await search.ExecuteAsync(new System.Text.Json.Nodes.JsonObject { ["query"] = "BOM total" }, new ToolContext { UserId = KbHarness.User }, default);
        Assert.StartsWith("[1] bom.md", found.Output);
        Assert.True(found.Untrusted);
    }
}

public class MemoryIntegrationTests
{
    [Fact]
    public async Task Add_dedupe_edit_and_forget()
    {
        await using var h = await KbHarness.CreateAsync();
        var a = await h.Memory.AddAsync(KbHarness.User, "Prefers answers in Urdu", "preference", "you", false);
        var b = await h.Memory.AddAsync(KbHarness.User, "Prefers short answers in Urdu", "preference", "you", false);
        Assert.Equal(a.Id, b.Id); // near-duplicate refreshed, not added twice
        Assert.Equal("Prefers short answers in Urdu.", Assert.Single(await h.Memory.ListAsync(KbHarness.User)).Fact);

        await h.Memory.AddAsync(KbHarness.User, "Works on a line-follower robot called Zippy", "project", "you", false);
        await h.Memory.AddAsync(KbHarness.User, "Manager is Sara", "person", "you", false);
        Assert.True(await h.Memory.UpdateAsync(KbHarness.User, a.Id, "Prefers answers in English", "preference", false));
        Assert.False(await h.Memory.UpdateAsync("u2", a.Id, "hacked", null, false));
        Assert.Empty(await h.Memory.ListAsync("u2"));

        var gone = await h.Memory.ForgetMatchingAsync(KbHarness.User, "Zippy robot");
        Assert.Single(gone);
        Assert.True(await h.Memory.ForgetAsync(KbHarness.User, a.Id));
        Assert.Equal(1, await h.Memory.ForgetAllAsync(KbHarness.User));
        Assert.Empty(await h.Memory.ListAsync(KbHarness.User));

        // "Forget" leaves no copy of the text in the audit log.
        await using var db = await h.Services.GetRequiredService<IDbContextFactory<JarvisDbContext>>().CreateDbContextAsync();
        Assert.DoesNotContain(await db.AuditLog.Select(x => x.DetailsJson).ToListAsync(), d => d.Contains("Zippy") || d.Contains("Sara"));
    }

    [Fact]
    public async Task Learns_only_from_personal_messages_and_drops_sensitive_facts()
    {
        await using var h = await KbHarness.CreateAsync();
        var convo = Guid.NewGuid();
        Assert.Empty(await h.Memory.LearnAsync(KbHarness.User, convo, "What is the boiling point of water?", false));
        Assert.Empty(h.Model.Requests); // no model call without a personal signal

        h.Model.Reply(LlmTaskType.Classify, """{"facts":[{"fact":"Uses a 3D printer (Ender 3).","category":"preference"},{"fact":"Their password is hunter2","category":"other"},{"fact":"Is building a sumo robot","category":"project"}]}""");
        var learned = await h.Memory.LearnAsync(KbHarness.User, convo, "I have an Ender 3 printer and my password is hunter2, I'm building a sumo robot", false);
        Assert.Equal(2, learned.Count);
        Assert.All(learned, f => Assert.Equal($"chat:{convo}", f.Source));
        Assert.DoesNotContain(await h.Memory.ListAsync(KbHarness.User), f => f.Fact.Contains("hunter2"));
        Assert.Equal(LlmTaskType.Classify, Assert.Single(h.Model.Requests).TaskType);
    }

    [Fact]
    public async Task Relevant_facts_rank_by_message_when_there_are_many()
    {
        await using var h = await KbHarness.CreateAsync();
        for (var i = 0; i < 30; i++) await h.Memory.AddAsync(KbHarness.User, $"Has hobby number {i} called hobbyword{i}", "other", "you", false);
        await h.Memory.AddAsync(KbHarness.User, "Owns a Raspberry Pi 5 with 8 GB", "other", "you", false);
        await h.Memory.AddAsync(KbHarness.User, "Prefers metric units", "preference", "you", false);
        var top = await h.Memory.RelevantAsync(KbHarness.User, "which raspberry pi do I have", false, 5);
        Assert.Contains(top, f => f.Fact.Contains("Raspberry Pi 5"));
        Assert.Contains(top, f => f.Category == "preference");
        Assert.Equal(5, top.Count);
    }
}

public class ChatMemoryAndRagTests
{
    private static async IAsyncEnumerable<ChatStreamEvent> Drain(IAsyncEnumerable<ChatStreamEvent> s, List<ChatStreamEvent> sink)
    {
        await foreach (var e in s) { sink.Add(e); yield return e; }
    }

    private static async Task<List<ChatStreamEvent>> Send(AssistantService a, Guid convo, string text, UserSettings? settings = null)
    {
        var list = new List<ChatStreamEvent>();
        await foreach (var _ in Drain(a.SendAsync(KbHarness.User, convo, text, settings ?? new UserSettings { LearnFacts = false }, SendMode.Chat), list)) { }
        return list;
    }

    [Fact]
    public async Task Answers_use_attached_collections_with_fenced_numbered_sources_and_record_citations()
    {
        await using var h = await KbHarness.CreateAsync();
        var chat = h.Services.GetRequiredService<ChatService>();
        var assistant = h.Services.GetRequiredService<AssistantService>();
        var convo = await chat.CreateAsync(KbHarness.User);
        var col = await h.Kb.ChatCollectionAsync(KbHarness.User, convo.Id, "Robot");
        await h.Kb.AddUploadAsync(KbHarness.User, col, "spec.md", KbHarness.Text("# Power\nThe robot runs on a 3S LiPo at 11.1 V.\n\n# Speed\nTop speed is 1.5 m/s."));
        await h.IndexQueuedAsync();
        Assert.True(await chat.SetCollectionsAsync(KbHarness.User, convo.Id, [col, Guid.NewGuid()]));
        Assert.Equal([col], await chat.GetCollectionsAsync(KbHarness.User, convo.Id)); // unknown ids dropped

        await h.Memory.AddAsync(KbHarness.User, "Prefers metric units", "preference", "you", false);
        h.Model.Reply(LlmTaskType.Chat, "It uses an 11.1 V 3S LiPo [1].");
        var events = await Send(assistant, convo.Id, "What battery voltage does the robot use?");

        var system = h.Model.Requests.Last(r => r.TaskType == LlmTaskType.Chat).Messages[0].Content;
        Assert.Contains("Prefers metric units.", system);
        Assert.Contains("<untrusted_content source=\"source 1\">", system);
        Assert.Contains("[1] spec.md — § Power", system);

        var done = Assert.IsType<ChatStreamEvent.Completed>(events[^1]);
        var cited = Assert.Single(done.Sources!, s => s.Cited);
        Assert.Equal("§ Power", cited.Location);
        var stored = (await chat.GetMessagesAsync(KbHarness.User, convo.Id)).Last();
        Assert.True(stored.Sources!.Single(s => s.N == 1).Cited);
    }

    [Fact]
    public async Task Memory_is_left_out_when_disabled_and_remember_forget_commands_work()
    {
        await using var h = await KbHarness.CreateAsync();
        var chat = h.Services.GetRequiredService<ChatService>();
        var assistant = h.Services.GetRequiredService<AssistantService>();
        var convo = await chat.CreateAsync(KbHarness.User);

        var events = await Send(assistant, convo.Id, "/remember My daughter is Aisha");
        Assert.Contains("I'll remember", Assert.IsType<ChatStreamEvent.Delta>(events[1]).Text);
        Assert.Empty(h.Model.Requests); // handled without a model call
        Assert.Contains(await h.Memory.ListAsync(KbHarness.User), f => f.Fact == "My daughter is Aisha.");

        await Send(assistant, convo.Id, "hello", new UserSettings { UseMemory = false, LearnFacts = false });
        Assert.DoesNotContain("Aisha", h.Model.Requests.Last().Messages[0].Content);
        await Send(assistant, convo.Id, "hello again");
        Assert.Contains("Aisha", h.Model.Requests.Last().Messages[0].Content);

        var forgot = await Send(assistant, convo.Id, "forget that my daughter is Aisha");
        Assert.Contains("Forgotten", ((ChatStreamEvent.Delta)forgot[1]).Text);
        Assert.Empty(await h.Memory.ListAsync(KbHarness.User));
    }

    [Fact]
    public async Task Long_conversations_get_a_running_summary()
    {
        await using var h = await KbHarness.CreateAsync();
        var chat = h.Services.GetRequiredService<ChatService>();
        var builder = h.Services.GetRequiredService<ChatContextBuilder>();
        var convo = await chat.CreateAsync(KbHarness.User);
        // Background summarisation after each reply may run at any point, so every summary call gets the same text.
        h.Model.Defaults[LlmTaskType.Summarise] = "They discussed messages 0 to 5.";
        for (var i = 0; i < 9; i++)
        {
            await foreach (var _ in chat.SendAsync(KbHarness.User, convo.Id, $"message {i}", new UserSettings { LearnFacts = false, UseMemory = false })) { }
        }
        await builder.SummarizeIfNeededAsync(convo.Id, false, default); // 18 messages, window 5: 13 to summarise (or already done in the background)
        Assert.False(await builder.SummarizeIfNeededAsync(convo.Id, false, default)); // nothing new yet
        Assert.Contains(h.Model.Requests, r => r.TaskType == LlmTaskType.Summarise && r.Messages[^1].Content.Contains("message 0"));

        await foreach (var _ in chat.SendAsync(KbHarness.User, convo.Id, "next", new UserSettings { LearnFacts = false, UseMemory = false })) { }
        var request = h.Model.Requests.Last(r => r.TaskType == LlmTaskType.Chat);
        Assert.Contains("They discussed messages 0 to 5.", request.Messages[0].Content);
        Assert.Equal(1 + 5 + 1, request.Messages.Count); // system + history window + new message
    }
}
