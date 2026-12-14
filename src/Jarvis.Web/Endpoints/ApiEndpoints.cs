using System.Security.Claims;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Jarvis.Core.Tasks;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Agents;
using Jarvis.Infrastructure.Teams;
using Jarvis.Infrastructure.Knowledge;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Notifications;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Web.Endpoints;

public static class ApiEndpoints
{
    public sealed record RenameRequest(string Title);
    public sealed record PinRequest(bool Pinned);

    public static void MapJarvisApi(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok", time = DateTime.UtcNow })).AllowAnonymous();

        app.MapPost("/account/logout", async (SignInManager<AppUser> signIn, [FromForm] string? returnUrl) =>
        {
            await signIn.SignOutAsync();
            return Results.LocalRedirect("/account/login");
        }).RequireAuthorization();

        var api = app.MapGroup("/api").RequireAuthorization();

        // FR-C6: conversation history
        api.MapGet("/conversations", (ClaimsPrincipal u, ChatService chat, string? search, CancellationToken ct) =>
            chat.ListAsync(Id(u), search, ct));
        api.MapPost("/conversations", (ClaimsPrincipal u, ChatService chat, CancellationToken ct) =>
            chat.CreateAsync(Id(u), ct));
        api.MapGet("/conversations/{id:guid}/messages", (ClaimsPrincipal u, ChatService chat, Guid id, CancellationToken ct) =>
            chat.GetMessagesAsync(Id(u), id, ct));
        api.MapPut("/conversations/{id:guid}/title", async (ClaimsPrincipal u, ChatService chat, Guid id, RenameRequest body, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(body.Title) ? Results.BadRequest("Title required")
            : await chat.RenameAsync(Id(u), id, body.Title, ct) ? Results.NoContent() : Results.NotFound());
        api.MapPut("/conversations/{id:guid}/pin", async (ClaimsPrincipal u, ChatService chat, Guid id, PinRequest body, CancellationToken ct) =>
            await chat.SetPinnedAsync(Id(u), id, body.Pinned, ct) ? Results.NoContent() : Results.NotFound());
        api.MapDelete("/conversations/{id:guid}", async (ClaimsPrincipal u, ChatService chat, Guid id, CancellationToken ct) =>
            await chat.DeleteAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());

        // Usage dashboard data and SEC-7 audit export.
        api.MapGet("/providers", (ProviderAdminService admin, CancellationToken ct) => admin.GetStatusAsync(ct));
        api.MapGet("/audit/export", async (IDbContextFactory<JarvisDbContext> dbf, CancellationToken ct) =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var rows = await db.AuditLog.AsNoTracking().OrderByDescending(a => a.Id).Take(10_000).ToListAsync(ct);
            return Results.Json(rows, contentType: "application/json");
        });

        // Phase 3: tasks, approvals and tools. JSON bodies only, which browsers cannot send cross-site without CORS.
        api.MapGet("/tools", (ToolPermissionService perms, CancellationToken ct) => perms.ListAsync(ct));
        MapCode(api);
        MapKnowledge(api);
        MapAgents(app, api);
        MapTeams(api);
        api.MapGet("/tasks", (ClaimsPrincipal u, TaskService tasks, string? status, CancellationToken ct) => tasks.ListAsync(Id(u), status, 100, ct));
        api.MapGet("/tasks/{id:guid}", async (ClaimsPrincipal u, TaskService tasks, Guid id, CancellationToken ct) =>
            await tasks.GetAsync(Id(u), id, ct) is { } t ? Results.Ok(t) : Results.NotFound());
        api.MapGet("/tasks/{id:guid}/logs", (ClaimsPrincipal u, TaskService tasks, Guid id, long? after, CancellationToken ct) =>
            tasks.GetLogsAsync(Id(u), id, after ?? 0, ct));
        api.MapGet("/tasks/{id:guid}/tool-calls", (ClaimsPrincipal u, TaskService tasks, Guid id, CancellationToken ct) =>
            tasks.GetToolCallsAsync(Id(u), id, ct));
        api.MapPost("/tasks", async (ClaimsPrincipal u, TaskService tasks, UserSettingsService settings, CreateTaskRequest body, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Goal)) return Results.BadRequest("goal is required");
            var intent = IntentNames.Parse(body.Intent) is Intent.Research ? Intent.Research : Intent.Task;
            try
            {
                var t = await tasks.CreateFromGoalAsync(Id(u), null, body.Goal.Trim(), intent, await settings.GetAsync(Id(u), ct), [], ct);
                return Results.Ok(t);
            }
            catch (PlanningException ex) { return Results.Problem(ex.Message, statusCode: 503); }
        });
        api.MapPost("/tasks/{id:guid}/approve-plan", async (ClaimsPrincipal u, TaskService tasks, Guid id, ApprovePlanRequest? body, CancellationToken ct) =>
        {
            IReadOnlyList<PlanStepDraft>? steps = body?.Steps;
            if (steps is null)
            {
                var t = await tasks.GetAsync(Id(u), id, ct);
                steps = t?.PendingPlan?.Steps;
                if (steps is null) return Results.NotFound("No plan is waiting for approval.");
            }
            var errors = await tasks.ApprovePlanAsync(Id(u), id, steps, ct);
            return errors.Count == 0 ? Results.NoContent() : Results.BadRequest(errors);
        });
        api.MapGet("/media/{runId}/{file}", (ClaimsPrincipal u, MediaStore m, string runId, string file) =>
            m.Resolve(Id(u), runId, file) is { } p ? Results.File(p, "image/png") : Results.NotFound());
        api.MapGet("/notifications", (ClaimsPrincipal u, NotificationService n, CancellationToken ct) => n.ListAsync(Id(u), 50, ct));
        api.MapPost("/notifications/read", async (ClaimsPrincipal u, NotificationService n, CancellationToken ct) =>
        {
            await n.MarkAllReadAsync(Id(u), ct);
            return Results.NoContent();
        });
        api.MapGet("/approvals", (ClaimsPrincipal u, TaskService tasks, CancellationToken ct) => tasks.PendingApprovalsAsync(Id(u), ct));
        api.MapPost("/approvals/{id:guid}", async (ClaimsPrincipal u, TaskService tasks, Guid id, DecisionRequest body, CancellationToken ct) =>
            body.Decision is "approve" or "reject"
                ? (await tasks.DecideAsync(Id(u), id, body.Decision == "approve", ct) ? Results.NoContent() : Results.NotFound())
                : Results.BadRequest("decision must be 'approve' or 'reject'"));
        api.MapPost("/tasks/{id:guid}/cancel", async (ClaimsPrincipal u, TaskService tasks, Guid id, CancellationToken ct) =>
            await tasks.CancelAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        api.MapPost("/tasks/{id:guid}/retry", async (ClaimsPrincipal u, TaskService tasks, Guid id, CancellationToken ct) =>
            await tasks.RetryAsync(Id(u), id, ct) ? Results.NoContent() : Results.BadRequest("Only failed or cancelled tasks can be retried."));

        // SEC-8 kill switch. Accepts the antiforgery-protected form in the top bar, so it works even if the page's live connection is broken.
        api.MapPost("/tasks/stop-all", async (ClaimsPrincipal u, KillSwitch kill, HttpRequest req, CancellationToken ct) =>
        {
            var (tasks, codeJobs) = await kill.StopAllAsync(Id(u), ct);
            return req.HasFormContentType ? Results.LocalRedirect("/tasks") : Results.Ok(new { stopped = tasks, codeJobs });
        }).DisableAntiforgery().AddEndpointFilter(async (ctx, next) =>
        {
            // Form posts must carry a valid antiforgery token; JSON/empty posts are CSRF-safe as explained above.
            var http = ctx.HttpContext;
            if (http.Request.HasFormContentType)
            {
                var af = http.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
                if (!await af.IsRequestValidAsync(http)) return Results.BadRequest("Invalid antiforgery token.");
            }
            else if (http.Request.ContentType is not null && !http.Request.ContentType.StartsWith("application/json"))
            {
                return Results.StatusCode(415);
            }
            return await next(ctx);
        });
    }

    public sealed record CreateTaskRequest(string Goal, string? Intent);
    public sealed record AskCodeRequest(string ProjectPath, string Question);
    public sealed record CollectionRequest(string Name, string? Description);
    public sealed record AgentSaveRequest(AgentSpec Spec, string? Note);
    public sealed record GoalRequest(string Goal);
    public sealed record ResumeRequest(int? AddSteps, int? AddTokens);
    public sealed record ItemEditRequest(string? Input, string? Output);
    public sealed record RetryRequest(string? Input);

    /// <summary>Phase 7: multi-agent teams (FR-O1–O5).</summary>
    private static void MapTeams(RouteGroupBuilder api)
    {
        var tm = api.MapGroup("/teams").AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ToolException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        tm.MapGet("", (ClaimsPrincipal u, TeamService t, CancellationToken ct) => t.ListAsync(Id(u), ct));
        tm.MapGet("/presets", () => TeamService.Presets.Select(p => new { p.Id, p.Name, p.Pattern, p.Summary, members = p.Members.Select(m => new { m.Template, m.Role }) }));
        tm.MapPost("/presets/{id}", async (ClaimsPrincipal u, TeamService t, string id, CancellationToken ct) => Results.Ok(new { teamId = await t.CreatePresetAsync(Id(u), id, ct) }));
        tm.MapPost("", async (ClaimsPrincipal u, TeamService t, TeamSpec b, CancellationToken ct) =>
        {
            var (id, errors) = await t.SaveAsync(Id(u), null, b, ct);
            return errors.Count == 0 ? Results.Ok(new { teamId = id }) : Results.BadRequest(new { errors });
        });
        tm.MapGet("/{id:guid}", async (ClaimsPrincipal u, TeamService t, Guid id, CancellationToken ct) => await t.GetAsync(Id(u), id, ct) is { } x ? Results.Ok(x) : Results.NotFound());
        tm.MapPut("/{id:guid}", async (ClaimsPrincipal u, TeamService t, Guid id, TeamSpec b, CancellationToken ct) =>
        {
            var (_, errors) = await t.SaveAsync(Id(u), id, b, ct);
            return errors.Count == 0 ? Results.NoContent() : Results.BadRequest(new { errors });
        });
        tm.MapDelete("/{id:guid}", async (ClaimsPrincipal u, TeamService t, Guid id, CancellationToken ct) => await t.DeleteAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        tm.MapPost("/{id:guid}/runs", async (ClaimsPrincipal u, TeamService t, Guid id, GoalRequest b, CancellationToken ct) => Results.Ok(await t.StartAsync(Id(u), id, b.Goal, ct: ct)));
        tm.MapGet("/runs", (ClaimsPrincipal u, TeamService t, Guid? teamId, CancellationToken ct) => t.ListRunsAsync(Id(u), teamId, ct));
        tm.MapGet("/runs/{runId:guid}", async (ClaimsPrincipal u, TeamService t, Guid runId, CancellationToken ct) => await t.GetRunAsync(Id(u), runId, ct) is { } r ? Results.Ok(r) : Results.NotFound());
        tm.MapPost("/runs/{runId:guid}/pause", async (ClaimsPrincipal u, TeamService t, Guid runId, CancellationToken ct) => await t.PauseAsync(Id(u), runId, ct) ? Results.NoContent() : Results.BadRequest());
        tm.MapPost("/runs/{runId:guid}/resume", async (ClaimsPrincipal u, TeamService t, Guid runId, ResumeRequest? b, CancellationToken ct) =>
            await t.ResumeAsync(Id(u), runId, b?.AddSteps ?? 0, b?.AddTokens ?? 0, ct) ? Results.NoContent() : Results.BadRequest());
        tm.MapPost("/runs/{runId:guid}/cancel", async (ClaimsPrincipal u, TeamService t, Guid runId, CancellationToken ct) => await t.CancelAsync(Id(u), runId, ct) ? Results.NoContent() : Results.BadRequest());
        tm.MapPut("/runs/{runId:guid}/items/{itemId:guid}", async (ClaimsPrincipal u, TeamService t, Guid runId, Guid itemId, ItemEditRequest b, CancellationToken ct) =>
            await t.EditItemAsync(Id(u), runId, itemId, b.Input, b.Output, ct) ? Results.NoContent() : Results.NotFound());
        tm.MapPost("/runs/{runId:guid}/items/{itemId:guid}/retry", async (ClaimsPrincipal u, TeamService t, Guid runId, Guid itemId, RetryRequest? b, CancellationToken ct) =>
            await t.RetryItemAsync(Id(u), runId, itemId, b?.Input, ct) ? Results.NoContent() : Results.BadRequest());
    }
    public sealed record DescriptionRequest(string Description);
    public sealed record ImportRequest(string Text);
    public sealed record RunRequest(string? Input);
    public sealed record ImproveRequest(Guid TaskId);
    public sealed record EnabledRequest(bool Enabled);

    /// <summary>Phase 6: Agent Factory (FR-A1–A6) and the webhook trigger.</summary>
    private static void MapAgents(WebApplication app, RouteGroupBuilder api)
    {
        var ag = api.MapGroup("/agents").AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ToolException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (PlanningException ex) { return Results.Problem(ex.Message, statusCode: 503); }
        });
        IResult Saved(SaveResult r) => r.Ok ? Results.Ok(r) : Results.BadRequest(r);

        ag.MapGet("", (ClaimsPrincipal u, AgentService a, CancellationToken ct) => a.ListAsync(Id(u), ct));
        ag.MapGet("/templates", () => AgentTemplates.All.Select(t => new { t.Id, t.Name, t.Summary, t.Note }));
        ag.MapGet("/templates/{id}", (string id) => Results.Ok(AgentTemplates.FromTemplate(id)));
        ag.MapPost("/draft", async (ClaimsPrincipal u, AgentService a, DescriptionRequest b, CancellationToken ct) =>
        {
            var (spec, notes) = await a.DraftAsync(Id(u), b.Description, ct);
            return Results.Ok(new { spec, notes });
        });
        ag.MapPost("", async (ClaimsPrincipal u, AgentService a, AgentSaveRequest b, CancellationToken ct) => Saved(await a.CreateAsync(Id(u), b.Spec, b.Note, ct)));
        ag.MapPost("/import", async (ClaimsPrincipal u, AgentService a, ImportRequest b, CancellationToken ct) => Saved(await a.ImportAsync(Id(u), b.Text, ct)));
        ag.MapGet("/{id:guid}", async (ClaimsPrincipal u, AgentService a, Guid id, CancellationToken ct) => await a.GetAsync(Id(u), id, ct) is { } d ? Results.Ok(d) : Results.NotFound());
        ag.MapPut("/{id:guid}", async (ClaimsPrincipal u, AgentService a, Guid id, AgentSaveRequest b, CancellationToken ct) => Saved(await a.UpdateAsync(Id(u), id, b.Spec, b.Note, ct)));
        ag.MapDelete("/{id:guid}", async (ClaimsPrincipal u, AgentService a, Guid id, CancellationToken ct) => await a.DeleteAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        ag.MapPost("/{id:guid}/enabled", async (ClaimsPrincipal u, AgentService a, Guid id, EnabledRequest b, CancellationToken ct) =>
            await a.SetEnabledAsync(Id(u), id, b.Enabled, ct) ? Results.NoContent() : Results.NotFound());
        ag.MapGet("/{id:guid}/versions", (ClaimsPrincipal u, AgentService a, Guid id, CancellationToken ct) => a.VersionsAsync(Id(u), id, ct));
        ag.MapGet("/{id:guid}/versions/{version:int}", async (ClaimsPrincipal u, AgentService a, Guid id, int version, CancellationToken ct) =>
            await a.VersionSpecAsync(Id(u), id, version, ct) is { } s ? Results.Ok(s) : Results.NotFound());
        ag.MapPost("/{id:guid}/versions/{version:int}/restore", async (ClaimsPrincipal u, AgentService a, Guid id, int version, CancellationToken ct) => Saved(await a.RestoreAsync(Id(u), id, version, ct)));
        ag.MapGet("/{id:guid}/export", async (ClaimsPrincipal u, AgentService a, Guid id, string? format, CancellationToken ct) =>
        {
            var yaml = string.Equals(format, "yaml", StringComparison.OrdinalIgnoreCase);
            var text = await a.ExportAsync(Id(u), id, yaml ? "yaml" : "json", ct);
            var name = (await a.GetAsync(Id(u), id, ct))!.Spec.Name;
            var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
            return Results.File(System.Text.Encoding.UTF8.GetBytes(text), yaml ? "application/yaml" : "application/json", $"{safe}.agent.{(yaml ? "yaml" : "json")}");
        });
        ag.MapPost("/{id:guid}/run", async (ClaimsPrincipal u, AgentService a, Guid id, RunRequest b, CancellationToken ct) => Results.Ok(await a.RunAsync(Id(u), id, b.Input ?? "", "manual", ct: ct)));
        ag.MapGet("/{id:guid}/runs", (ClaimsPrincipal u, AgentService a, Guid id, CancellationToken ct) => a.RunsAsync(Id(u), id, ct));
        ag.MapPost("/{id:guid}/improve", async (ClaimsPrincipal u, AgentService a, Guid id, ImproveRequest b, CancellationToken ct) => Results.Ok(await a.SuggestImprovementsAsync(Id(u), id, b.TaskId, ct)));
        ag.MapGet("/{id:guid}/memory", (ClaimsPrincipal u, AgentService a, Guid id, CancellationToken ct) => a.MemoryAsync(Id(u), id, ct));
        ag.MapDelete("/{id:guid}/memory", async (ClaimsPrincipal u, AgentService a, Guid id, CancellationToken ct) => Results.Ok(new { forgotten = await a.ForgetMemoryAsync(Id(u), id, ct) }));
        ag.MapPost("/triggers/{triggerId:guid}/token", async (ClaimsPrincipal u, AgentService a, Guid triggerId, CancellationToken ct) =>
            await a.RegenerateWebhookTokenAsync(Id(u), triggerId, ct) is { } token ? Results.Ok(new { token }) : Results.NotFound());

        // FR-A5 webhook: anonymous, authenticated by the trigger's token (header X-Jarvis-Token or ?token=). Body capped and treated as untrusted.
        app.MapPost("/hooks/agents/{triggerId:guid}", async (HttpRequest req, AgentService a, Microsoft.Extensions.Options.IOptionsMonitor<AgentOptions> opts, Guid triggerId, CancellationToken ct) =>
        {
            var token = req.Headers["X-Jarvis-Token"].FirstOrDefault() ?? req.Query["token"].FirstOrDefault();
            var max = opts.CurrentValue.WebhookMaxBytes;
            using var reader = new StreamReader(req.Body);
            var buffer = new char[max + 1];
            var n = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
            if (n > max) return Results.StatusCode(413);
            var (status, message, taskId) = await a.FireWebhookAsync(triggerId, token, new string(buffer, 0, n), ct);
            return Results.Json(new { message, taskId }, statusCode: status);
        }).AllowAnonymous().DisableAntiforgery();
    }
    public sealed record UrlRequest(string Url);
    public sealed record NoteRequest(string? Title, string Text);
    public sealed record PathRequest(string Path, string? Pattern);
    public sealed record SearchRequest(string Query, List<Guid>? CollectionIds, int? K);
    public sealed record FactRequest(string Fact, string? Category);
    public sealed record CollectionsRequest(List<Guid> CollectionIds);

    /// <summary>Phase 5: knowledge base (FR-M1–M5) and memory (FR-M4).</summary>
    private static void MapKnowledge(RouteGroupBuilder api)
    {
        var kb = api.MapGroup("/knowledge").AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ToolException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        kb.MapGet("/collections", (ClaimsPrincipal u, KnowledgeService k, CancellationToken ct) => k.ListCollectionsAsync(Id(u), true, ct));
        kb.MapPost("/collections", async (ClaimsPrincipal u, KnowledgeService k, CollectionRequest b, CancellationToken ct) => Results.Ok(await k.CreateCollectionAsync(Id(u), b.Name, b.Description, ct: ct)));
        kb.MapDelete("/collections/{id:guid}", async (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => await k.DeleteCollectionAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        kb.MapPost("/collections/{id:guid}/reindex", async (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => Results.Ok(new { queued = await k.ReindexCollectionAsync(Id(u), id, ct) }));
        kb.MapGet("/collections/{id:guid}/documents", (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => k.ListDocumentsAsync(Id(u), id, ct));
        // Multipart upload: antiforgery is enforced (get a token from /api/antiforgery and send it in the RequestVerificationToken header).
        kb.MapPost("/collections/{id:guid}/upload", async (ClaimsPrincipal u, KnowledgeService k, Guid id, IFormFileCollection files, CancellationToken ct) =>
        {
            var added = new List<DocumentInfo>();
            foreach (var f in files)
            {
                await using var s = f.OpenReadStream();
                added.AddRange(await k.AddUploadAsync(Id(u), id, f.FileName, s, ct));
            }
            return Results.Ok(added);
        });
        kb.MapPost("/collections/{id:guid}/url", async (ClaimsPrincipal u, KnowledgeService k, Guid id, UrlRequest b, CancellationToken ct) => Results.Ok(await k.AddUrlAsync(Id(u), id, b.Url, ct)));
        kb.MapPost("/collections/{id:guid}/note", async (ClaimsPrincipal u, KnowledgeService k, Guid id, NoteRequest b, CancellationToken ct) => Results.Ok(await k.AddNoteAsync(Id(u), id, b.Title ?? "", b.Text, ct)));
        kb.MapPost("/collections/{id:guid}/file", async (ClaimsPrincipal u, KnowledgeService k, Guid id, PathRequest b, CancellationToken ct) => Results.Ok(await k.AddFileAsync(Id(u), id, b.Path, ct: ct)));
        kb.MapGet("/collections/{id:guid}/folders", (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => k.ListFoldersAsync(Id(u), id, ct));
        kb.MapPost("/collections/{id:guid}/folders", async (ClaimsPrincipal u, KnowledgeService k, Guid id, PathRequest b, CancellationToken ct) => Results.Ok(await k.LinkFolderAsync(Id(u), id, b.Path, b.Pattern, ct)));
        kb.MapDelete("/folders/{id:guid}", async (ClaimsPrincipal u, KnowledgeService k, Guid id, bool? removeDocuments, CancellationToken ct) =>
            await k.UnlinkFolderAsync(Id(u), id, removeDocuments ?? false, ct) ? Results.NoContent() : Results.NotFound());
        kb.MapGet("/documents/{id:guid}/chunks", (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => k.ChunksAsync(Id(u), id, ct));
        kb.MapPost("/documents/{id:guid}/reindex", async (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => await k.ReindexAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        kb.MapDelete("/documents/{id:guid}", async (ClaimsPrincipal u, KnowledgeService k, Guid id, CancellationToken ct) => await k.DeleteDocumentAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        kb.MapPost("/search", async (ClaimsPrincipal u, KnowledgeService k, UserSettingsService settings, SearchRequest b, CancellationToken ct) =>
        {
            var owned = (await k.ListCollectionsAsync(Id(u), true, ct)).Select(c => c.Id).ToHashSet();
            var ids = b.CollectionIds is { Count: > 0 } wanted ? wanted.Where(owned.Contains).ToList() : owned.ToList();
            return Results.Ok(await k.SearchAsync(b.Query, ids, Math.Clamp(b.K ?? 8, 1, 50), (await settings.GetAsync(Id(u), ct)).PrivateMode, ct));
        });

        api.MapGet("/antiforgery", (HttpContext http, Microsoft.AspNetCore.Antiforgery.IAntiforgery af) =>
            Results.Ok(new { token = af.GetAndStoreTokens(http).RequestToken, header = "RequestVerificationToken" }));

        var mem = api.MapGroup("/memory").AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ToolException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        mem.MapGet("", (ClaimsPrincipal u, MemoryService m, string? search, CancellationToken ct) => m.ListAsync(Id(u), search, ct));
        mem.MapPost("", async (ClaimsPrincipal u, MemoryService m, UserSettingsService settings, FactRequest b, CancellationToken ct) =>
            Results.Ok(await m.AddAsync(Id(u), b.Fact, b.Category, "you", (await settings.GetAsync(Id(u), ct)).PrivateMode, ct)));
        mem.MapPut("/{id:guid}", async (ClaimsPrincipal u, MemoryService m, UserSettingsService settings, Guid id, FactRequest b, CancellationToken ct) =>
            await m.UpdateAsync(Id(u), id, b.Fact, b.Category, (await settings.GetAsync(Id(u), ct)).PrivateMode, ct) ? Results.NoContent() : Results.NotFound());
        mem.MapDelete("/{id:guid}", async (ClaimsPrincipal u, MemoryService m, Guid id, CancellationToken ct) => await m.ForgetAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        mem.MapDelete("", async (ClaimsPrincipal u, MemoryService m, CancellationToken ct) => Results.Ok(new { forgotten = await m.ForgetAllAsync(Id(u), ct) }));

        api.MapGet("/conversations/{id:guid}/collections", (ClaimsPrincipal u, ChatService chat, Guid id, CancellationToken ct) => chat.GetCollectionsAsync(Id(u), id, ct));
        api.MapPut("/conversations/{id:guid}/collections", async (ClaimsPrincipal u, ChatService chat, Guid id, CollectionsRequest b, CancellationToken ct) =>
            await chat.SetCollectionsAsync(Id(u), id, b.CollectionIds, ct) ? Results.NoContent() : Results.NotFound());
    }
    public sealed record CodeDecisionRequest(Guid? FileId, string Decision);
    public sealed record FileContentRequest(string Content);
    public sealed record ApplyRequest(bool Force);
    public sealed record ReviseRequest(string Feedback);

    /// <summary>Phase 4: code workspace (section 6). ToolException messages are safe to show and become 400s.</summary>
    private static void MapCode(RouteGroupBuilder api)
    {
        var code = api.MapGroup("/code").AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ToolException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        code.MapGet("/sandbox", (CodeJobService svc, CancellationToken ct) => svc.SandboxStatusAsync(ct));
        code.MapGet("/templates", () => ProjectTemplates.All.Select(t => new { t.Id, t.Name, t.Description, t.Kind, t.BuildNote }));
        code.MapGet("/projects", (CodeJobService svc) => svc.ListProjects());
        code.MapGet("/projects/index", (CodeJobService svc, string path) =>
        {
            var i = svc.Index(path);
            return Results.Ok(new { i.Kind, summary = i.Describe(), files = i.Files, symbols = i.Symbols.Take(5000), i.Manifests, i.TestProjects, i.Truncated });
        });
        code.MapGet("/projects/file", (CodeJobService svc, string path, string file) =>
            svc.ReadFile(path, file) is { } text ? Results.Text(text) : Results.NotFound());
        code.MapPost("/ask", async (ClaimsPrincipal u, CodeJobService svc, UserSettingsService settings, AskCodeRequest body, CancellationToken ct) =>
        {
            var r = await svc.AskAsync(body.ProjectPath, body.Question, (await settings.GetAsync(Id(u), ct)).PrivateMode, ct);
            return Results.Ok(new { answer = r.Text, model = $"{r.Provider}:{r.Model}" });
        });
        code.MapGet("/jobs", (ClaimsPrincipal u, CodeJobService svc, string? project, CancellationToken ct) => svc.ListAsync(Id(u), project, ct));
        code.MapPost("/jobs", async (ClaimsPrincipal u, CodeJobService svc, UserSettingsService settings, NewCodeJob body, CancellationToken ct) =>
            Results.Ok(await svc.CreateJobAsync(Id(u), body, (await settings.GetAsync(Id(u), ct)).PrivateMode, ct)));
        code.MapGet("/jobs/{id:guid}", async (ClaimsPrincipal u, CodeJobService svc, Guid id, CancellationToken ct) =>
            await svc.GetAsync(Id(u), id, ct) is { } j ? Results.Ok(j) : Results.NotFound());
        code.MapGet("/jobs/{id:guid}/logs", (ClaimsPrincipal u, CodeJobService svc, Guid id, long? after, CancellationToken ct) => svc.LogsAsync(Id(u), id, after ?? 0, ct));
        code.MapGet("/jobs/{id:guid}/files/{fileId:guid}/diff", async (ClaimsPrincipal u, CodeJobService svc, Guid id, Guid fileId, CancellationToken ct) =>
            await svc.DiffAsync(Id(u), id, fileId, ct) is { } d ? Results.Ok(d) : Results.NotFound());
        code.MapPost("/jobs/{id:guid}/decisions", async (ClaimsPrincipal u, CodeJobService svc, Guid id, CodeDecisionRequest body, CancellationToken ct) =>
            Enum.TryParse<FileDecision>(body.Decision, true, out var d)
                ? (await svc.DecideAsync(Id(u), id, body.FileId, d, ct) ? Results.NoContent() : Results.NotFound())
                : Results.BadRequest("decision must be Accepted, Rejected or Pending"));
        code.MapPut("/jobs/{id:guid}/files/{fileId:guid}", async (ClaimsPrincipal u, CodeJobService svc, Guid id, Guid fileId, FileContentRequest body, CancellationToken ct) =>
            await svc.EditFileAsync(Id(u), id, fileId, body.Content, ct) ? Results.NoContent() : Results.NotFound());
        code.MapPost("/jobs/{id:guid}/apply", async (ClaimsPrincipal u, CodeJobService svc, Guid id, ApplyRequest? body, CancellationToken ct) =>
        {
            var r = await svc.ApplyAsync(Id(u), id, body?.Force ?? false, ct);
            return r.Applied ? Results.Ok(r) : Results.Conflict(r);
        });
        code.MapPost("/jobs/{id:guid}/revise", async (ClaimsPrincipal u, CodeJobService svc, Guid id, ReviseRequest body, CancellationToken ct) =>
            await svc.ReviseAsync(Id(u), id, body.Feedback, ct) ? Results.NoContent() : Results.BadRequest("Only reviewed or failed jobs with staged files can be revised."));
        code.MapPost("/jobs/{id:guid}/rebuild", async (ClaimsPrincipal u, CodeJobService svc, Guid id, CancellationToken ct) =>
            await svc.RebuildAsync(Id(u), id, ct) ? Results.NoContent() : Results.BadRequest("Only reviewed or failed jobs with staged files can be rebuilt."));
        code.MapPost("/jobs/{id:guid}/cancel", async (ClaimsPrincipal u, CodeJobService svc, Guid id, CancellationToken ct) =>
            await svc.CancelAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        code.MapPost("/jobs/{id:guid}/discard", async (ClaimsPrincipal u, CodeJobService svc, Guid id, CancellationToken ct) =>
            await svc.DiscardAsync(Id(u), id, ct) ? Results.NoContent() : Results.NotFound());
        code.MapGet("/jobs/{id:guid}/zip", async (ClaimsPrincipal u, CodeJobService svc, Guid id, CancellationToken ct) =>
            await svc.ZipAsync(Id(u), id, ct) is { } z ? Results.File(z.Path, "application/zip", z.FileName) : Results.NotFound());
    }
    public sealed record ApprovePlanRequest(List<PlanStepDraft>? Steps);
    public sealed record DecisionRequest(string Decision);

    private static string Id(ClaimsPrincipal u) => u.FindFirstValue(ClaimTypes.NameIdentifier)!;
}
