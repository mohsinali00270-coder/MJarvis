using System.IO.Compression;
using System.Text;
using Jarvis.Core.Entities;
using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Code;

public sealed record ProjectInfo(string Name, string Path, string Kind, int Files, DateTime LastWrite);

public sealed record CodeJobFileDto(Guid Id, string Path, string Change, string Decision, bool EditedByUser, int LinesAdded, int LinesRemoved);

public sealed record CodeJobDto(Guid Id, string Title, string Request, string ProjectPath, bool IsNewProject, string? Template, string ProjectKind,
    string Status, string? Summary, IReadOnlyList<string> PlanLines, int Iteration, int MaxIterations, bool? BuildPassed, string? BuildLog,
    string? SandboxNote, string? ModelUsed, string? Error, DateTime CreatedAt, DateTime? EndedAt, IReadOnlyList<CodeJobFileDto> Files,
    string? CommandsOverride)
{
    public bool IsActive => Status is nameof(CodeJobStatus.Queued) or nameof(CodeJobStatus.Preparing) or nameof(CodeJobStatus.Planning)
        or nameof(CodeJobStatus.Generating) or nameof(CodeJobStatus.Building) or nameof(CodeJobStatus.Fixing);
}

public sealed record CodeJobSummary(Guid Id, string Title, string Status, string ProjectPath, bool? BuildPassed, int FileCount, DateTime CreatedAt);

public sealed record FileDiff(string Path, string Change, string Unified, string? OldText, string? NewText, bool Binary);

public sealed record NewCodeJob(string Request, string? ProjectPath = null, string? NewProjectName = null, string? Template = null,
    bool AddTests = true, string? Commands = null);

public sealed record ApplyResult(bool Applied, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Written, string? BackupFolder);

public sealed class CodeJobService(
    IDbContextFactory<JarvisDbContext> dbFactory,
    WorkspaceGuard guard,
    CodeIndexer indexer,
    CodeStaging staging,
    ICodeJobQueue queue,
    ISandbox sandbox,
    IModelRouter router,
    TaskEvents events,
    IAuditLogger audit,
    IOptionsMonitor<CodeOptions> options,
    TimeProvider time)
{
    public string ProjectsFolder
    {
        get
        {
            var folder = options.CurrentValue.ProjectsFolder is { Length: > 0 } f ? guard.Resolve(f) : Path.Combine(guard.Workspace, "projects");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    public Task<SandboxStatus> SandboxStatusAsync(CancellationToken ct = default) => sandbox.CheckAsync(ct);

    public IReadOnlyList<ProjectInfo> ListProjects()
    {
        var list = new List<ProjectInfo>();
        foreach (var dir in Directory.EnumerateDirectories(ProjectsFolder).OrderBy(d => d))
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var files = ProjectFiles.Enumerate(dir, 5000).ToList();
            list.Add(new ProjectInfo(info.Name, dir, CodeIndexer.DetectKind(dir, files), files.Count, info.LastWriteTimeUtc));
        }
        return list;
    }

    /// <summary>Validates a project folder against the allow-list (SEC-5) and returns its absolute path.</summary>
    public string ResolveProject(string path)
    {
        var full = guard.Resolve(path);
        if (!Directory.Exists(full)) throw new ToolException($"Folder not found: {guard.Display(full)}");
        if (full == guard.Workspace) throw new ToolException("Pick a project folder inside the workspace, not the workspace itself.");
        return full;
    }

    public ProjectIndex Index(string projectPath) => indexer.Index(ResolveProject(projectPath));

    public string? ReadFile(string projectPath, string relative) =>
        ProjectFiles.ReadText(ProjectFiles.SafeJoin(ResolveProject(projectPath), relative));

    /// <summary>FR-E4 / FR-G7: answers questions about a codebase with file:line citations.</summary>
    public async Task<LlmCompletion> AskAsync(string projectPath, string question, bool privateMode, CancellationToken ct = default)
    {
        var index = Index(projectPath);
        var o = options.CurrentValue;
        var context = CodeContext.Build(index, question, [], o.ContextChars, o.MaxFileChars, lineNumbers: true);
        return await router.CompleteAsync(new LlmRequest
        {
            TaskType = LlmTaskType.Code,
            PrivateMode = privateMode,
            Temperature = 0.1,
            Messages =
            [
                LlmMessage.System("You explain and review a codebase for its developer. Answer from the code shown, at the level asked " +
                                  "(beginner or expert; English or Urdu if asked). Cite every claim as `path:line` using the line numbers shown " +
                                  "(e.g. `src/Orders/OrderService.cs:42`). If the answer is not in the code shown, say which files to look at. " +
                                  "For reviews, list bugs, security issues (SQL injection, hard-coded secrets), performance and dead code, " +
                                  "each with severity and a suggested fix."),
                LlmMessage.User($"Question: {question}\n\n{context}"),
            ],
        }, ct);
    }

    public async Task<CodeJobDto> CreateJobAsync(string userId, NewCodeJob req, bool privateMode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Request) && req.Template is null) throw new ToolException("Describe what you want.");
        string projectPath;
        bool isNew;
        if (!string.IsNullOrWhiteSpace(req.NewProjectName))
        {
            var template = req.Template is null ? null : ProjectTemplates.Get(req.Template) ?? throw new ToolException($"Unknown template '{req.Template}'.");
            var folderName = ProjectTemplates.ProjectName(req.NewProjectName, template?.Kind ?? "dotnet");
            projectPath = Path.Combine(ProjectsFolder, folderName);
            if (Directory.Exists(projectPath) && Directory.EnumerateFileSystemEntries(projectPath).Any())
                throw new ToolException($"A project named '{folderName}' already exists. Choose another name.");
            isNew = true;
        }
        else
        {
            projectPath = ResolveProject(req.ProjectPath ?? throw new ToolException("Choose a project or a new project name."));
            isNew = false;
        }

        var request = string.IsNullOrWhiteSpace(req.Request) ? $"Create the {ProjectTemplates.Get(req.Template)?.Name} project and make sure it builds and its tests pass." : req.Request.Trim();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = new CodeJob
        {
            UserId = userId, Request = request, Title = Clip(request.Split('\n')[0], 120), ProjectPath = projectPath, IsNewProject = isNew,
            Template = req.Template, AddTests = req.AddTests, CommandsOverride = string.IsNullOrWhiteSpace(req.Commands) ? null : req.Commands.Trim(),
            MaxIterations = Math.Clamp(options.CurrentValue.MaxFixIterations, 1, 10), PrivateMode = privateMode,
        };
        db.CodeJobs.Add(job);
        db.TaskLogs.Add(new TaskLog { TaskId = job.Id, Level = TaskLogLevel.Info, Text = "Queued." });
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "code.job.created", new { jobId = job.Id, project = guard.Display(projectPath), isNew, req.Template }, ct);
        queue.Enqueue(job.Id);
        events.Publish(job.Id, userId);
        return (await GetAsync(userId, job.Id, ct))!;
    }

    public async Task<CodeJobDto?> GetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var j = await db.CodeJobs.AsNoTracking().Include(x => x.Files).FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct);
        return j is null ? null : ToDto(j);
    }

    public async Task<IReadOnlyList<CodeJobSummary>> ListAsync(string userId, string? projectPath = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.CodeJobs.AsNoTracking().Where(j => j.UserId == userId);
        if (projectPath is not null) q = q.Where(j => j.ProjectPath == projectPath);
        return await q.OrderByDescending(j => j.CreatedAt).Take(100)
            .Select(j => new CodeJobSummary(j.Id, j.Title, j.Status.ToString(), j.ProjectPath, j.BuildPassed, j.Files.Count, j.CreatedAt)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TaskLogDto>> LogsAsync(string userId, Guid id, long after = 0, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.CodeJobs.AnyAsync(j => j.Id == id && j.UserId == userId, ct)) return [];
        return await db.TaskLogs.AsNoTracking().Where(l => l.TaskId == id && l.Id > after).OrderBy(l => l.Id).Take(2000)
            .Select(l => new TaskLogDto(l.Id, l.StepNo, l.Level.ToString(), l.Text, l.CreatedAt)).ToListAsync(ct);
    }

    /// <summary>FR-G6: unified diff for one changed file.</summary>
    public async Task<FileDiff?> DiffAsync(string userId, Guid jobId, Guid fileId, CancellationToken ct = default)
    {
        var (job, file) = await FindFileAsync(userId, jobId, fileId, ct);
        if (job is null || file is null) return null;
        var oldPath = Path.Combine(staging.Base(job.Id), file.Path);
        var newPath = Path.Combine(staging.Work(job.Id), file.Path);
        var oldText = file.Change == FileChangeKind.Added ? null : ProjectFiles.ReadText(oldPath);
        var newText = file.Change == FileChangeKind.Deleted ? null : ProjectFiles.ReadText(newPath);
        var binary = (file.Change != FileChangeKind.Added && oldText is null && File.Exists(oldPath)) || (file.Change != FileChangeKind.Deleted && newText is null && File.Exists(newPath));
        var unified = binary ? "Binary file changed." : LineDiff.Unified(file.Path, oldText, newText);
        return new FileDiff(file.Path, file.Change.ToString(), unified, oldText, newText, binary);
    }

    public async Task<bool> DecideAsync(string userId, Guid jobId, Guid? fileId, FileDecision decision, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.Include(j => j.Files).FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        if (job is null || job.Status != CodeJobStatus.Review) return false;
        foreach (var f in job.Files.Where(f => fileId is null || f.Id == fileId)) f.Decision = decision;
        await db.SaveChangesAsync(ct);
        events.Publish(jobId, userId);
        return true;
    }

    /// <summary>The user's own edit of a staged file: saved in staging and marked accepted.</summary>
    public async Task<bool> EditFileAsync(string userId, Guid jobId, Guid fileId, string content, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.Include(j => j.Files).FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        var file = job?.Files.FirstOrDefault(f => f.Id == fileId);
        if (job is null || file is null || job.Status != CodeJobStatus.Review || file.Change == FileChangeKind.Deleted) return false;
        var full = ProjectFiles.SafeJoin(staging.Work(job.Id), file.Path);
        await File.WriteAllTextAsync(full, content.Replace("\r\n", "\n"), new UTF8Encoding(false), ct);
        var (added, removed) = LineDiff.Count(file.Change == FileChangeKind.Added ? null : ProjectFiles.ReadText(Path.Combine(staging.Base(job.Id), file.Path)), content);
        file.EditedByUser = true;
        file.Decision = FileDecision.Accepted;
        file.LinesAdded = added;
        file.LinesRemoved = removed;
        job.BuildPassed = null; // the edit has not been built yet
        db.TaskLogs.Add(new TaskLog { TaskId = job.Id, Level = TaskLogLevel.Info, Text = $"You edited {file.Path}. Re-run the build to check it." });
        await db.SaveChangesAsync(ct);
        events.Publish(jobId, userId);
        return true;
    }

    /// <summary>
    /// Writes accepted files into the real project. Refuses (unless forced) when the project changed since the job started,
    /// and backs up every file it overwrites or deletes into the trash folder.
    /// </summary>
    public async Task<ApplyResult> ApplyAsync(string userId, Guid jobId, bool force = false, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.Include(j => j.Files).FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        if (job is null || job.Status != CodeJobStatus.Review) throw new ToolException("Only a job in review can be applied.");
        var accepted = job.Files.Where(f => f.Decision == FileDecision.Accepted).ToList();
        if (accepted.Count == 0) throw new ToolException("Accept at least one file first.");

        var target = guard.Resolve(job.ProjectPath); // still allowed?
        var baseDir = staging.Base(job.Id);
        var work = staging.Work(job.Id);

        var conflicts = new List<string>();
        foreach (var f in accepted)
        {
            var dest = ProjectFiles.SafeJoin(target, f.Path);
            var basePath = Path.Combine(baseDir, f.Path);
            var changedOnDisk = f.Change == FileChangeKind.Added ? File.Exists(dest) : !ProjectFiles.SameContent(basePath, dest);
            if (changedOnDisk) conflicts.Add(f.Path);
        }
        if (conflicts.Count > 0 && !force) return new ApplyResult(false, conflicts, [], null);

        Directory.CreateDirectory(target);
        var backup = Path.Combine(guard.Trash, $"{time.GetUtcNow():yyyyMMdd-HHmmss}-code-{job.Id.ToString("N")[..8]}");
        var written = new List<string>();
        foreach (var f in accepted)
        {
            var dest = ProjectFiles.SafeJoin(target, f.Path);
            if (File.Exists(dest))
            {
                var bak = Path.Combine(backup, f.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(bak)!);
                File.Copy(dest, bak, overwrite: true);
            }
            if (f.Change == FileChangeKind.Deleted)
            {
                if (File.Exists(dest)) File.Delete(dest);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(work, f.Path), dest, overwrite: true);
            }
            written.Add(f.Path);
        }

        job.Status = CodeJobStatus.Applied;
        job.EndedAt = DateTime.UtcNow;
        var rejected = job.Files.Count(f => f.Decision != FileDecision.Accepted);
        db.TaskLogs.Add(new TaskLog
        {
            TaskId = job.Id, Level = TaskLogLevel.Info,
            Text = $"Applied {written.Count} file(s) to {guard.Display(target)}" + (rejected > 0 ? $"; {rejected} not applied" : "") +
                   (Directory.Exists(backup) ? $". Previous versions saved in {backup}." : "."),
        });
        await db.SaveChangesAsync(ct);
        indexer.Invalidate(target);
        await audit.LogAsync(userId, "code.job.applied", new { jobId, files = written.Count, forced = force && conflicts.Count > 0 }, ct);
        events.Publish(jobId, userId);
        return new ApplyResult(true, conflicts, written, Directory.Exists(backup) ? backup : null);
    }

    public Task<bool> ReviseAsync(string userId, Guid jobId, string feedback, CancellationToken ct = default) =>
        RequeueAsync(userId, jobId, CodeJobAction.Revise, string.IsNullOrWhiteSpace(feedback) ? throw new ToolException("Write what to change.") : feedback.Trim(), ct);

    public Task<bool> RebuildAsync(string userId, Guid jobId, CancellationToken ct = default) => RequeueAsync(userId, jobId, CodeJobAction.Rebuild, null, ct);

    private async Task<bool> RequeueAsync(string userId, Guid jobId, CodeJobAction action, string? feedback, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        if (job is null || job.Status is not (CodeJobStatus.Review or CodeJobStatus.Failed)) return false;
        if (!Directory.Exists(staging.Work(jobId))) return false;
        job.NextAction = action;
        job.Feedback = feedback;
        job.Status = CodeJobStatus.Queued;
        job.Error = null;
        job.EndedAt = null;
        db.TaskLogs.Add(new TaskLog { TaskId = jobId, Level = TaskLogLevel.Info, Text = action == CodeJobAction.Revise ? "Revision requested." : "Re-run build requested." });
        await db.SaveChangesAsync(ct);
        queue.Enqueue(jobId);
        events.Publish(jobId, userId);
        return true;
    }

    public async Task<bool> CancelAsync(string userId, Guid jobId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        if (job is null) return false;
        if (queue.Cancel(jobId)) return true;
        if (job.Status is CodeJobStatus.Applied or CodeJobStatus.Cancelled) return false;
        job.Status = CodeJobStatus.Cancelled;
        job.EndedAt = DateTime.UtcNow;
        db.TaskLogs.Add(new TaskLog { TaskId = jobId, Level = TaskLogLevel.Warning, Text = "Discarded." });
        await db.SaveChangesAsync(ct);
        events.Publish(jobId, userId);
        return true;
    }

    /// <summary>Discards the job and deletes its staging folder. The real project is not touched.</summary>
    public async Task<bool> DiscardAsync(string userId, Guid jobId, CancellationToken ct = default)
    {
        if (!await CancelAsync(userId, jobId, ct) && await GetAsync(userId, jobId, ct) is null) return false;
        try { staging.Delete(jobId); } catch (IOException) { /* a running build may still hold files; deleted on next discard */ }
        return true;
    }

    /// <summary>SEC-8: stops every active code job of the user.</summary>
    public async Task<int> StopAllAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = new[] { CodeJobStatus.Queued, CodeJobStatus.Preparing, CodeJobStatus.Planning, CodeJobStatus.Generating, CodeJobStatus.Building, CodeJobStatus.Fixing };
        var ids = await db.CodeJobs.Where(j => j.UserId == userId && active.Contains(j.Status)).Select(j => j.Id).ToListAsync(ct);
        foreach (var id in ids) await CancelAsync(userId, id, ct);
        return ids.Count;
    }

    /// <summary>FR-G2: the staged project as a zip (build output and dependencies excluded).</summary>
    public async Task<(string Path, string FileName)?> ZipAsync(string userId, Guid jobId, CancellationToken ct = default)
    {
        var job = await GetAsync(userId, jobId, ct);
        if (job is null) return null;
        var work = staging.Work(jobId);
        if (!Directory.Exists(work)) return null;
        var zipPath = Path.Combine(staging.Root(jobId), "export.zip");
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var rel in ProjectFiles.Enumerate(work))
                zip.CreateEntryFromFile(Path.Combine(work, rel), rel, CompressionLevel.Optimal);
        }
        return (zipPath, Path.GetFileName(job.ProjectPath) + ".zip");
    }

    /// <summary>FR-G3: extracts an uploaded zip into a new project folder, refusing path traversal and zip bombs.</summary>
    public async Task<ProjectInfo> ImportZipAsync(string userId, string name, Stream zipStream, CancellationToken ct = default)
    {
        var folder = Path.Combine(ProjectsFolder, ProjectTemplates.ProjectName(name, "node"));
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) throw new ToolException($"A project named '{Path.GetFileName(folder)}' already exists.");
        var max = options.CurrentValue.MaxProjectBytes;
        await using var buffer = new MemoryStream();
        await zipStream.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        if (zip.Entries.Count > 50_000) throw new ToolException("The zip has too many entries.");

        // Strip a single top-level folder ("repo-main/...") so the project root is the repo root.
        var tops = zip.Entries.Where(e => e.FullName.Length > 0).Select(e => e.FullName.Replace('\\', '/').Split('/')[0]).Distinct().ToList();
        var strip = tops.Count == 1 && zip.Entries.Any(e => e.FullName.Replace('\\', '/').Contains('/')) ? tops[0] + "/" : "";

        Directory.CreateDirectory(folder);
        long total = 0;
        var count = 0;
        try
        {
            foreach (var entry in zip.Entries)
            {
                var rel = entry.FullName.Replace('\\', '/');
                if (strip.Length > 0 && rel.StartsWith(strip)) rel = rel[strip.Length..];
                if (rel.Length == 0 || rel.EndsWith('/') || ProjectFiles.IsIgnored(rel)) continue;
                total += entry.Length;
                if (total > max) throw new ToolException($"The project is larger than {max / 1_000_000} MB uncompressed.");
                var dest = ProjectFiles.SafeJoin(folder, rel); // refuses ../ and absolute paths (zip slip)
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: false);
                count++;
            }
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
        await audit.LogAsync(userId, "code.project.imported", new { project = Path.GetFileName(folder), files = count }, ct);
        var files = ProjectFiles.Enumerate(folder).ToList();
        return new ProjectInfo(Path.GetFileName(folder), folder, CodeIndexer.DetectKind(folder, files), files.Count, DateTime.UtcNow);
    }

    public string Display(string path) => guard.Display(path);

    private async Task<(CodeJob? Job, CodeJobFile? File)> FindFileAsync(string userId, Guid jobId, Guid fileId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var job = await db.CodeJobs.AsNoTracking().Include(j => j.Files).FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        return (job, job?.Files.FirstOrDefault(f => f.Id == fileId));
    }

    private CodeJobDto ToDto(CodeJob j)
    {
        var plan = new List<string>();
        string? summary = j.Summary;
        if (j.PlanJson is { } pj)
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(pj);
                summary ??= node?["Summary"]?.ToString();
                foreach (var f in node?["Files"]?.AsArray() ?? [])
                    plan.Add($"{f?["Action"]} {f?["Path"]} — {f?["Why"]}");
            }
            catch (System.Text.Json.JsonException) { }
        }
        return new CodeJobDto(j.Id, j.Title, j.Request, j.ProjectPath, j.IsNewProject, j.Template, j.ProjectKind, j.Status.ToString(), summary, plan,
            j.Iteration, j.MaxIterations, j.BuildPassed, j.BuildLog, j.SandboxNote, j.ModelUsed, j.Error, j.CreatedAt, j.EndedAt,
            j.Files.OrderBy(f => f.Path).Select(f => new CodeJobFileDto(f.Id, f.Path, f.Change.ToString(), f.Decision.ToString(), f.EditedByUser, f.LinesAdded, f.LinesRemoved)).ToList(),
            j.CommandsOverride);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
