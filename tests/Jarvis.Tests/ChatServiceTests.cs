using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jarvis.Tests;

public sealed class ChatServiceTests : IAsyncLifetime
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private DbFactory _dbf = null!;
    private readonly NoopAudit _audit = new();

    public async Task InitializeAsync()
    {
        await _conn.OpenAsync();
        _dbf = new DbFactory(new DbContextOptionsBuilder<JarvisDbContext>().UseSqlite(_conn).Options);
        await using var db = _dbf.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.Users.AddRange(new AppUser { Id = "u1", UserName = "a@x" }, new AppUser { Id = "u2", UserName = "b@x" });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => _conn.DisposeAsync().AsTask();

    private ChatService Service(IModelRouter router) =>
        new(_dbf, router, _audit, new Monitor(new JarvisOptions { SystemPrompt = "SYS", HistoryWindow = 4 }), NullLogger<ChatService>.Instance);

    private static async Task<List<ChatStreamEvent>> Run(IAsyncEnumerable<ChatStreamEvent> s, CancellationToken ct = default)
    {
        var list = new List<ChatStreamEvent>();
        await foreach (var e in s.WithCancellation(ct)) list.Add(e);
        return list;
    }

    [Fact]
    public async Task Send_streams_reply_and_saves_both_messages_and_title()
    {
        var router = new FakeRouter(_ => FakeRouter.Text("Hello there"));
        var chat = Service(router);
        var c = await chat.CreateAsync("u1");

        var events = await Run(chat.SendAsync("u1", c.Id, "Write a haiku about rain\nplease", new UserSettings()));

        Assert.IsType<ChatStreamEvent.Started>(events[0]);
        Assert.Equal("Write a haiku about rain", ((ChatStreamEvent.Started)events[0]).Title);
        var done = Assert.IsType<ChatStreamEvent.Completed>(events[^1]);
        Assert.Equal("fake:m1", done.ModelUsed);
        Assert.Equal(7, done.Tokens);

        var msgs = await chat.GetMessagesAsync("u1", c.Id);
        Assert.Equal(["user", "assistant"], msgs.Select(m => m.Role));
        Assert.Equal("Hello there ", msgs[1].Content);
        Assert.Single(_audit.Actions, "model.chat");
    }

    [Fact]
    public async Task Context_has_system_prompt_persona_and_limited_history()
    {
        var router = new FakeRouter(_ => FakeRouter.Text("ok"));
        var chat = Service(router);
        var c = await chat.CreateAsync("u1");
        for (var i = 0; i < 4; i++) await Run(chat.SendAsync("u1", c.Id, $"q{i}", new UserSettings()));

        await Run(chat.SendAsync("u1", c.Id, "last", new UserSettings { Persona = "Reply in Urdu", PrivateMode = true }));

        var req = router.Requests[^1];
        Assert.True(req.PrivateMode);
        Assert.Equal("system", req.Messages[0].Role);
        Assert.Contains("SYS", req.Messages[0].Content);
        Assert.Contains("Reply in Urdu", req.Messages[0].Content);
        Assert.Equal("last", req.Messages[^1].Content);
        Assert.Equal(1 + 3 + 1, req.Messages.Count); // system + (window-1) history + new message
    }

    [Fact]
    public async Task Other_users_cannot_read_or_post_to_a_conversation()
    {
        var chat = Service(new FakeRouter(_ => FakeRouter.Text("secret")));
        var c = await chat.CreateAsync("u1");
        await Run(chat.SendAsync("u1", c.Id, "private stuff", new UserSettings()));

        Assert.Empty(await chat.GetMessagesAsync("u2", c.Id));
        Assert.Empty(await chat.ListAsync("u2"));
        Assert.False(await chat.RenameAsync("u2", c.Id, "hacked"));
        Assert.False(await chat.DeleteAsync("u2", c.Id));
        var events = await Run(chat.SendAsync("u2", c.Id, "hi", new UserSettings()));
        Assert.IsType<ChatStreamEvent.Failed>(Assert.Single(events));
    }

    [Fact]
    public async Task List_supports_search_pin_and_rename()
    {
        var chat = Service(new FakeRouter(_ => FakeRouter.Text("ok")));
        var a = await chat.CreateAsync("u1");
        var b = await chat.CreateAsync("u1");
        await Run(chat.SendAsync("u1", a.Id, "stored procedure tuning", new UserSettings()));
        await Run(chat.SendAsync("u1", b.Id, "ESP32 motor driver", new UserSettings()));

        Assert.True(await chat.RenameAsync("u1", a.Id, "SQL work"));
        Assert.True(await chat.SetPinnedAsync("u1", a.Id, true));

        var all = await chat.ListAsync("u1");
        Assert.Equal(a.Id, all[0].Id); // pinned first
        Assert.Equal("SQL work", all[0].Title);

        var hits = await chat.ListAsync("u1", "esp32");
        Assert.Equal(b.Id, Assert.Single(hits).Id);
        var byContent = await chat.ListAsync("u1", "procedure"); // matches message text, not the new title
        Assert.Equal(a.Id, Assert.Single(byContent).Id);
    }

    [Fact]
    public async Task Router_failure_is_reported_and_user_message_kept()
    {
        var chat = Service(new FakeRouter(_ => Throwing()));
        var c = await chat.CreateAsync("u1");

        var events = await Run(chat.SendAsync("u1", c.Id, "hello", new UserSettings()));

        var failed = Assert.IsType<ChatStreamEvent.Failed>(events[^1]);
        Assert.Contains("no API key", failed.Error);
        Assert.Single(await chat.GetMessagesAsync("u1", c.Id));

        static async IAsyncEnumerable<RoutedChunk> Throwing()
        {
            await Task.Yield();
            throw new AllProvidersFailedException(["groq:x: no API key configured"]);
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    [Fact]
    public async Task Stopped_reply_keeps_the_partial_text()
    {
        using var cts = new CancellationTokenSource();
        var chat = Service(new FakeRouter(_ => Slow(cts)));
        var c = await chat.CreateAsync("u1");

        var events = await Run(chat.SendAsync("u1", c.Id, "long answer please", new UserSettings(), cts.Token));

        var failed = Assert.IsType<ChatStreamEvent.Failed>(events[^1]);
        Assert.Equal("Stopped.", failed.Error);
        Assert.NotNull(failed.AssistantMessageId);
        var msgs = await chat.GetMessagesAsync("u1", c.Id);
        Assert.Equal("first part", msgs[^1].Content);

        static async IAsyncEnumerable<RoutedChunk> Slow(CancellationTokenSource cts)
        {
            yield return new RoutedChunk("p", "m", new LlmChunk("first part"));
            await cts.CancelAsync();
            cts.Token.ThrowIfCancellationRequested();
        }
    }

    private sealed class DbFactory(DbContextOptions<JarvisDbContext> o) : IDbContextFactory<JarvisDbContext>
    {
        public JarvisDbContext CreateDbContext() => new(o);
    }

    private sealed class NoopAudit : IAuditLogger
    {
        public List<string> Actions { get; } = [];
        public Task LogAsync(string actor, string action, object? details = null, CancellationToken ct = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class Monitor(JarvisOptions v) : IOptionsMonitor<JarvisOptions>
    {
        public JarvisOptions CurrentValue => v;
        public JarvisOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<JarvisOptions, string?> listener) => null;
    }
}
