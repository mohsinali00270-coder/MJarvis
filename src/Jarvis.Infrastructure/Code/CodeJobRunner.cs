using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Code;

/// <summary>Where a job's files live: base = snapshot of the project before changes, work = staged result.</summary>
public sealed class CodeStaging(JarvisPaths paths)
{
    public string Root(Guid jobId) => Path.Combine(paths.DataDirectory, "code-jobs", jobId.ToString("N"));
    public string Base(Guid jobId) => Path.Combine(Root(jobId), "base");
    public string Work(Guid jobId) => Path.Combine(Root(jobId), "work");

    public void Delete(Guid jobId)
    {
        var root = Root(jobId);
        if (!Directory.Exists(root)) return;
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }
}

public interface ICodeJobQueue
{
    void Enqueue(Guid jobId);
    bool Cancel(Guid jobId);
}

/// <summary>
/// The code agent loop (section 6):
/// 1 read the request and the indexed workspace, 2 plan the files, 3 generate them, 4 build and test in the sandbox,
/// 5 on failure read the errors and fix (max 5 tries), 6 present the diff, test results and summary for approval.
/// </summary>
public sealed class CodeJobRunner(
    IDbContextFactory<JarvisDbContext> dbFactory,
    CodeStaging staging,
    CodeIndexer indexer,
    ISandbox sandbox,
    IModelRouter router,
    UserSettingsService userSettings,
    TaskEvents events,
    IAuditLogger audit,
    IOptionsMonitor<CodeOptions> options,
    ILogger<CodeJobRunner> logger) : BackgroundService, ICodeJobQueue
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<Guid, bool> _userCancelled = new();

    public void Enqueue(Guid jobId) => _queue.Writer.TryWrite(jobId);

    public bool Cancel(Guid jobId)
    {
        if (!_running.TryGetValue(jobId, out var cts)) return false;
        _userCancelled[jobId] = true;
        cts.Cancel();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        await Task.WhenAll(Enumerable.Range(0, Math.Max(1, options.CurrentValue.MaxConcurrentJobs)).Select(_ => WorkerAsync(stoppingToken)));
    }

    private async Task WorkerAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                if (!_running.TryAdd(id, cts)) continue;
                try { await RunAsync(id, cts.Token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Code job {JobId} crashed", id);
                    await MarkFailedAsync(id, "Unexpected error: " + ex.Message);
                }
                finally
                {
                    _running.TryRemove(id, out _);
                    _userCancelled.TryRemove(id, out _);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = new[] { CodeJobStatus.Preparing, CodeJobStatus.Planning, CodeJobStatus.Generating, CodeJobStatus.Building, CodeJobStatus.Fixing };
        foreach (var j in await db.CodeJobs.Where(j => active.Contains(j.Status)).ToListAsync(ct))
        {
            j.Status = CodeJobStatus.Failed;
            j.Error = "Interrupted by a restart. Use Re-run build or Revise to continue, or Discard.";
            j.EndedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        foreach (var id in await db.CodeJobs.Where(j => j.Status == CodeJobStatus.Queued).Select(j => j.Id).ToListAsync(ct)) Enqueue(id);
    }

    internal async Task RunAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.Include(j => j.Files).FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.Status != CodeJobStatus.Queued) return;
        var settings = await userSettings.GetAsync(job.UserId, ct);
        var privateMode = job.PrivateMode || settings.PrivateMode;
        var o = options.CurrentValue;
        var work = staging.Work(job.Id);
        var baseDir = staging.Base(job.Id);
        job.StartedAt ??= DateTime.UtcNow;
        job.Error = null;

        try
        {
            switch (job.NextAction)
            {
                case CodeJobAction.Generate:
                    await PrepareAsync(db, job, baseDir, work, ct);
                    var plan = await PlanAsync(db, job, work, privateMode, ct);
                    await GenerateAsync(db, job, work, plan, privateMode, ct);
                    await BuildAndFixAsync(db, job, work, privateMode, allowFix: true, ct);
                    break;
                case CodeJobAction.Revise:
                    if (!Directory.Exists(work)) throw new ToolException("The staged files of this job are gone; start a new job.");
                    await ReviseAsync(db, job, baseDir, work, privateMode, ct);
                    await BuildAndFixAsync(db, job, work, privateMode, allowFix: true, ct);
                    break;
                case CodeJobAction.Rebuild:
                    if (!Directory.Exists(work)) throw new ToolException("The staged files of this job are gone; start a new job.");
                    await BuildAndFixAsync(db, job, work, privateMode, allowFix: false, ct);
                    break;
            }

            await RefreshChangesAsync(db, job, baseDir, work);
            job.Status = CodeJobStatus.Review;
            job.Feedback = null;
            job.EndedAt = DateTime.UtcNow;
            Log(db, job, TaskLogLevel.Info, job.BuildPassed switch
            {
                true => $"Ready for review: {job.Files.Count} changed file(s), build and tests passed.",
                false => $"Ready for review: {job.Files.Count} changed file(s). The build or tests still FAIL — check before applying.",
                null => $"Ready for review: {job.Files.Count} changed file(s), not built ({job.SandboxNote}).",
            });
            await SaveAsync(db, job, CancellationToken.None);
            await audit.LogAsync(job.UserId, "code.job.review", new { jobId = job.Id, files = job.Files.Count, job.BuildPassed, job.Iteration }, CancellationToken.None);
        }
        catch (OperationCanceledException) when (_userCancelled.ContainsKey(job.Id))
        {
            job.Status = CodeJobStatus.Cancelled;
            job.Error = "Stopped by you.";
            job.EndedAt = DateTime.UtcNow;
            Log(db, job, TaskLogLevel.Warning, "Stopped.");
            await SaveAsync(db, job, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            job.Status = CodeJobStatus.Failed;
            job.Error = "Interrupted because JARVIS shut down.";
            job.EndedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is ToolException or PlanningException or AllProvidersFailedException or LlmException)
        {
            job.Status = CodeJobStatus.Failed;
            job.Error = ex is AllProvidersFailedException apf ? "No coding model is available:\n" + string.Join("\n", apf.Attempts) : ex.Message;
            job.EndedAt = DateTime.UtcNow;
            Log(db, job, TaskLogLevel.Error, job.Error);
            if (Directory.Exists(work) && Directory.Exists(baseDir)) await RefreshChangesAsync(db, job, baseDir, work);
            await SaveAsync(db, job, CancellationToken.None);
        }
    }

    // 0. Staging copy (and scaffold for new projects).
    private async Task PrepareAsync(JarvisDbContext db, CodeJob job, string baseDir, string work, CancellationToken ct)
    {
        await SetStatus(db, job, CodeJobStatus.Preparing, job.IsNewProject ? "Creating the project from the template…" : "Copying the project to a staging area…");
        staging.Delete(job.Id);
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(work);

        if (!job.IsNewProject)
        {
            var bytes = ProjectFiles.CopyProject(job.ProjectPath, baseDir, options.CurrentValue.MaxProjectBytes);
            ProjectFiles.CopyProject(baseDir, work, long.MaxValue);
            Log(db, job, TaskLogLevel.Info, $"Staged {ProjectFiles.Enumerate(work).Count()} files ({bytes / 1024:N0} KB). Your project is not changed until you apply.");
            return;
        }

        var template = ProjectTemplates.Get(job.Template);
        if (template is null) return; // empty new project: the coder writes everything
        var name = ProjectTemplates.ProjectName(Path.GetFileName(job.ProjectPath), template.Kind);
        if (template.Files is { } files)
        {
            ProjectTemplates.WriteFiles(work, files(name));
        }
        else if (template.Commands is { } commands)
        {
            var status = await sandbox.CheckAsync(ct);
            if (!status.Available) throw new ToolException($"The {template.Name} template runs 'dotnet new' in the sandbox, which is not available: {status.Detail}");
            foreach (var argv in commands(name))
            {
                var r = await sandbox.RunAsync(new SandboxRequest(work, "dotnet", argv, false, BuildProfile.Env("dotnet")), ct);
                Log(db, job, r.Success ? TaskLogLevel.Info : TaskLogLevel.Error, $"$ {string.Join(' ', argv)}\n{Trim(r.Output, 2000)}");
                if (!r.Success) throw new ToolException($"Template command failed: {string.Join(' ', argv)}\n{Trim(r.Output, 1500)}");
            }
        }
        if (template.BuildNote is not null) Log(db, job, TaskLogLevel.Warning, template.BuildNote);
        Log(db, job, TaskLogLevel.Info, $"Template '{template.Name}' created {ProjectFiles.Enumerate(work).Count()} files.");
        await SaveAsync(db, job, ct);
    }

    private sealed record PlannedFile(string Path, string Action, string Why);
    private sealed record CodePlan(string Title, string Summary, List<PlannedFile> Files, List<string> Read);

    // 1-2. Read the request and the indexed workspace; plan the files to create or change.
    private async Task<CodePlan> PlanAsync(JarvisDbContext db, CodeJob job, string work, bool privateMode, CancellationToken ct)
    {
        await SetStatus(db, job, CodeJobStatus.Planning, "Indexing the project and planning the change…");
        var index = indexer.Index(work);
        job.ProjectKind = index.Kind;
        Log(db, job, TaskLogLevel.Info, "Indexed: " + index.Describe());
        var o = options.CurrentValue;
        var context = CodeContext.Build(index, job.Request, [], o.ContextChars / 2, o.MaxFileChars);

        var reply = await AskModelAsync(job, privateMode,
        [
            LlmMessage.System(CoderSystemPrompt(job, index) +
                "\n\nFirst you plan. Reply with JSON only:\n" +
                "{\"title\": \"short title\", \"summary\": \"2-4 sentences on the approach\", " +
                "\"files\": [{\"path\": \"relative/path\", \"action\": \"create|modify|delete\", \"why\": \"…\"}], " +
                "\"read\": [\"other existing files you need to see\"]}"),
            LlmMessage.User($"Request:\n{job.Request}\n\n{context}"),
        ], ct);

        var json = LlmExtensions.ExtractJsonObject(reply);
        var files = (json?["files"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(f => new PlannedFile(CodeEdits.NormalizePath(f["path"]?.ToString() ?? ""), f["action"]?.ToString() ?? "modify", f["why"]?.ToString() ?? ""))
            .Where(f => f.Path.Length > 0)
            .Take(40).ToList();
        var read = (json?["read"] as JsonArray ?? []).Select(n => CodeEdits.NormalizePath(n?.ToString() ?? "")).Where(p => p.Length > 0).Take(30).ToList();
        var plan = new CodePlan(
            json?["title"]?.ToString() is { Length: > 0 } t ? Trim(t, 180) : job.Title,
            json?["summary"]?.ToString() ?? (json is null ? "The model did not return a plan; generating directly." : ""),
            files, read);

        job.Title = plan.Title;
        job.PlanJson = JsonSerializer.Serialize(plan);
        Log(db, job, TaskLogLevel.Info, $"Plan: {plan.Summary}\n" + string.Join("\n", plan.Files.Select(f => $"  {f.Action} {f.Path} — {f.Why}")));
        await SaveAsync(db, job, ct);
        return plan;
    }

    // 3. Generate the files.
    private async Task GenerateAsync(JarvisDbContext db, CodeJob job, string work, CodePlan plan, bool privateMode, CancellationToken ct)
    {
        await SetStatus(db, job, CodeJobStatus.Generating, "Writing the code…");
        var index = indexer.Index(work);
        var o = options.CurrentValue;
        var targets = plan.Files.Where(f => f.Action != "create").Select(f => f.Path).Concat(plan.Read).Where(p => File.Exists(Path.Combine(work, p))).Distinct().ToList();
        var context = CodeContext.Build(index, job.Request, targets, o.ContextChars, o.MaxFileChars);
        var planText = plan.Files.Count == 0 ? "(no plan)" : string.Join("\n", plan.Files.Select(f => $"- {f.Action} {f.Path}: {f.Why}"));

        var messages = new List<LlmMessage>
        {
            LlmMessage.System(CoderSystemPrompt(job, index) + "\n\n" + CodeEdits.FormatInstructions),
            LlmMessage.User($"Request:\n{job.Request}\n\nYour plan:\n{plan.Summary}\n{planText}\n\n{context}"),
        };
        await ApplyModelEditsAsync(db, job, work, messages, privateMode, ct);
    }

    // Revise with user feedback, starting from the staged files.
    private async Task ReviseAsync(JarvisDbContext db, CodeJob job, string baseDir, string work, bool privateMode, CancellationToken ct)
    {
        await SetStatus(db, job, CodeJobStatus.Generating, "Revising with your feedback…");
        var index = indexer.Index(work);
        var o = options.CurrentValue;
        var changed = ProjectFiles.Compare(baseDir, work).Where(c => c.Kind != FileChangeKind.Deleted).Select(c => c.Path).ToList();
        var context = CodeContext.Build(index, job.Request + "\n" + job.Feedback, changed, o.ContextChars, o.MaxFileChars);
        var messages = new List<LlmMessage>
        {
            LlmMessage.System(CoderSystemPrompt(job, index) + "\n\n" + CodeEdits.FormatInstructions),
            LlmMessage.User($"Original request:\n{job.Request}\n\nThe files changed so far are included below in their current state.\n\n" +
                            $"The user reviewed the changes and asks:\n{job.Feedback}\n\n{context}"),
        };
        Log(db, job, TaskLogLevel.Info, "Feedback: " + job.Feedback);
        await ApplyModelEditsAsync(db, job, work, messages, privateMode, ct);
    }

    // 4-5. Build and test in the sandbox; on failure feed the errors back and fix, up to MaxIterations.
    private async Task BuildAndFixAsync(JarvisDbContext db, CodeJob job, string work, bool privateMode, bool allowFix, CancellationToken ct)
    {
        var status = await sandbox.CheckAsync(ct);
        if (!status.Available)
        {
            job.BuildPassed = null;
            job.SandboxNote = status.Detail;
            Log(db, job, TaskLogLevel.Warning, "Not built: " + status.Detail);
            await SaveAsync(db, job, ct);
            return;
        }
        job.SandboxNote = status.Detail;
        var max = Math.Clamp(job.MaxIterations, 1, 10);
        string? restoredFor = null;

        for (job.Iteration = 1; job.Iteration <= max; job.Iteration++)
        {
            await SetStatus(db, job, CodeJobStatus.Building, $"Build and test, attempt {job.Iteration} of {max} ({status.Mode})…");
            var index = indexer.Index(work);
            var plan = BuildProfile.For(index, job.CommandsOverride);
            if (plan.Commands.Count == 0)
            {
                job.BuildPassed = null;
                job.SandboxNote = $"No build commands for a {index.Kind} project. Add your own under Advanced.";
                Log(db, job, TaskLogLevel.Warning, job.SandboxNote);
                await SaveAsync(db, job, ct);
                return;
            }

            var (passed, log, restored) = await RunCommandsAsync(job, work, index, plan, restoredFor, ct);
            restoredFor = restored;
            job.BuildPassed = passed;
            job.BuildLog = Trim(log, 60_000);
            Log(db, job, passed ? TaskLogLevel.Info : TaskLogLevel.Warning, passed ? "Build and tests passed." : $"Attempt {job.Iteration} failed.");
            await SaveAsync(db, job, ct);
            if (passed || !allowFix || job.Iteration == max) return;

            await SetStatus(db, job, CodeJobStatus.Fixing, "Reading the errors and fixing…");
            var mentioned = CodeContext.FilesInLog(log, work, index);
            var changed = ProjectFiles.Compare(staging.Base(job.Id), work).Where(c => c.Kind != FileChangeKind.Deleted).Select(c => c.Path);
            var o = options.CurrentValue;
            var context = CodeContext.Build(index, job.Request, mentioned.Concat(changed).Distinct().ToList(), o.ContextChars, o.MaxFileChars);
            var messages = new List<LlmMessage>
            {
                LlmMessage.System(CoderSystemPrompt(job, index) + "\n\n" + CodeEdits.FormatInstructions),
                LlmMessage.User($"Request:\n{job.Request}\n\nThe build or tests FAILED (attempt {job.Iteration} of {max}). " +
                                "Fix the cause with the smallest correct change. Do not delete or weaken tests to make them pass.\n\n" +
                                $"Build/test output:\n```\n{CodeContext.Digest(log)}\n```\n\n{context}"),
            };
            await ApplyModelEditsAsync(db, job, work, messages, privateMode, ct);
        }
        job.Iteration = max;
    }

    private async Task<(bool Passed, string Log, string? Restored)> RunCommandsAsync(CodeJob job, string work, ProjectIndex index, BuildPlan plan, string? restoredFor, CancellationToken ct)
    {
        var o = options.CurrentValue.Sandbox;
        var sb = new StringBuilder();
        // Restore again only when dependency manifests changed.
        var manifestStamp = string.Join("|", index.Manifests.Select(m => m + ":" + ProjectFiles.Hash(Path.Combine(work, m))));
        foreach (var cmd in plan.Commands)
        {
            if (cmd.Phase == BuildPhase.Restore && restoredFor == manifestStamp) continue;
            sb.AppendLine($"$ {cmd}{(cmd.Phase == BuildPhase.Restore && o.AllowNetworkForRestore ? "   [network: on for package restore]" : "")}");
            var r = await sandbox.RunAsync(new SandboxRequest(work, plan.ImageKey, cmd.Argv, cmd.Phase == BuildPhase.Restore && o.AllowNetworkForRestore, plan.Env), ct);
            sb.AppendLine(r.Output.TrimEnd());
            sb.AppendLine($"[exit {r.ExitCode}, {r.Duration.TotalSeconds:0.0} s]\n");
            if (!r.Success) return (false, sb.ToString(), cmd.Phase == BuildPhase.Restore ? restoredFor : manifestStamp);
        }
        return (true, sb.ToString(), manifestStamp);
    }

    /// <summary>Asks the coder for file blocks, applies them in staging, and asks once more if the reply was incomplete.</summary>
    private async Task ApplyModelEditsAsync(JarvisDbContext db, CodeJob job, string work, List<LlmMessage> messages, bool privateMode, CancellationToken ct)
    {
        var o = options.CurrentValue;
        for (var round = 1; round <= 2; round++)
        {
            var reply = await AskModelAsync(job, privateMode, messages, ct);
            var current = ProjectFiles.Enumerate(work).ToDictionary(p => p, p => ProjectFiles.ReadText(Path.Combine(work, p)), StringComparer.Ordinal);
            var parsed = CodeEdits.Parse(reply, current);
            if (parsed.Edits.Count == 0)
            {
                if (round == 2) throw new ToolException("The model did not return any files in the required format.");
                messages.Add(LlmMessage.Assistant(reply));
                messages.Add(LlmMessage.User("I could not find any file blocks. " + CodeEdits.FormatInstructions));
                continue;
            }

            var good = parsed.Edits.Where(e => !parsed.Problems.Any(p => p.StartsWith(e.Path + ":"))).ToList();
            var (applied, errors) = CodeEdits.Apply(work, good, o.MaxFileChars);
            Log(db, job, TaskLogLevel.Info, $"Model ({job.ModelUsed}) wrote {applied.Count} file(s): {string.Join(", ", applied.Take(15))}{(applied.Count > 15 ? ", …" : "")}"
                                            + (parsed.Notes.Length > 0 ? $"\n{Trim(parsed.Notes, 800)}" : ""));
            foreach (var e in errors) Log(db, job, TaskLogLevel.Warning, e);
            await SaveAsync(db, job, ct);

            var problems = parsed.Problems.Concat(errors).ToList();
            if (problems.Count == 0 || round == 2)
            {
                foreach (var p in problems) Log(db, job, TaskLogLevel.Warning, p);
                return;
            }
            messages.Add(LlmMessage.Assistant(reply));
            messages.Add(LlmMessage.User("Some files were not usable:\n- " + string.Join("\n- ", problems) + "\nResend only those files, complete. " + CodeEdits.FormatInstructions));
        }
    }

    private async Task<string> AskModelAsync(CodeJob job, bool privateMode, IReadOnlyList<LlmMessage> messages, CancellationToken ct)
    {
        var r = await router.CompleteAsync(new LlmRequest { TaskType = LlmTaskType.Code, PrivateMode = privateMode, Temperature = 0.2, Messages = messages }, ct);
        job.ModelUsed = $"{r.Provider}:{r.Model}";
        return r.Text;
    }

    private static string CoderSystemPrompt(CodeJob job, ProjectIndex index)
    {
        var tests = job.AddTests || index.TestProjects.Count > 0 || index.Files.Any(f => f.Path.Contains("test", StringComparison.OrdinalIgnoreCase))
            ? "Add or update unit tests for the change (xUnit for .NET, pytest for Python, Vitest or Jest for JavaScript), following the existing test style."
            : "Add unit tests when they are cheap and useful.";
        return "You are the Coder agent of JARVIS. You change a software project that will be built and tested automatically in a sandbox " +
               "with no network access (packages are restored beforehand from the project's manifests).\n" +
               $"Project type: {index.Kind}.\n" +
               "Follow the project's existing structure, naming, style and patterns. Prefer small, focused, correct changes. " +
               "Code must compile and tests must pass. Never put secrets in code. " + tests + " " +
               "If you add a package, add it to the manifest (.csproj, package.json or requirements.txt) with a specific version.";
    }

    /// <summary>Recomputes the diff list, keeping earlier decisions for files whose state did not change.</summary>
    internal async Task RefreshChangesAsync(JarvisDbContext db, CodeJob job, string baseDir, string work)
    {
        var previous = job.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        db.CodeJobFiles.RemoveRange(job.Files);
        job.Files.Clear();
        var fresh = new List<CodeJobFile>();
        foreach (var c in ProjectFiles.Compare(baseDir, work))
        {
            var (added, removed) = LineDiff.Count(
                c.Kind == FileChangeKind.Added ? null : ProjectFiles.ReadText(Path.Combine(baseDir, c.Path)),
                c.Kind == FileChangeKind.Deleted ? null : ProjectFiles.ReadText(Path.Combine(work, c.Path)));
            var f = new CodeJobFile { JobId = job.Id, Path = c.Path, Change = c.Kind, LinesAdded = added, LinesRemoved = removed };
            if (previous.TryGetValue(c.Path, out var old) && old.EditedByUser) { f.EditedByUser = true; f.Decision = old.Decision; }
            fresh.Add(f);
        }
        db.CodeJobFiles.AddRange(fresh);
        // EF fix-up usually adds them to job.Files already; add only what is missing so nothing is counted twice.
        foreach (var f in fresh.Where(f => !job.Files.Contains(f))) job.Files.Add(f);
        await db.SaveChangesAsync();
    }

    private async Task SetStatus(JarvisDbContext db, CodeJob job, CodeJobStatus status, string message)
    {
        job.Status = status;
        Log(db, job, TaskLogLevel.Info, message);
        await SaveAsync(db, job, CancellationToken.None);
    }

    private static void Log(JarvisDbContext db, CodeJob job, TaskLogLevel level, string text) =>
        db.TaskLogs.Add(new TaskLog { TaskId = job.Id, Level = level, Text = Trim(text, 8000) });

    private async Task SaveAsync(JarvisDbContext db, CodeJob job, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        events.Publish(job.Id, job.UserId);
    }

    private async Task MarkFailedAsync(Guid jobId, string error)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var job = await db.CodeJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        if (job is null) return;
        job.Status = CodeJobStatus.Failed;
        job.Error = error;
        job.EndedAt = DateTime.UtcNow;
        Log(db, job, TaskLogLevel.Error, error);
        await SaveAsync(db, job, CancellationToken.None);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
