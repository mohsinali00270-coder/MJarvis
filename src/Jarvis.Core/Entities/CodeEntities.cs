namespace Jarvis.Core.Entities;

public enum CodeJobStatus { Queued, Preparing, Planning, Generating, Building, Fixing, Review, Applied, Failed, Cancelled }

/// <summary>What the runner does on its next pass over a job.</summary>
public enum CodeJobAction { Generate, Revise, Rebuild }

/// <summary>
/// One run of the code agent loop (section 6): read the project, plan, generate, build and test in the sandbox,
/// fix up to N times, then present a diff for approval. All edits happen in a staging copy until applied.
/// </summary>
public class CodeJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Request { get; set; } = "";
    /// <summary>Absolute path of the project folder the changes are for (new folder for scaffolded projects).</summary>
    public string ProjectPath { get; set; } = "";
    public bool IsNewProject { get; set; }
    /// <summary>Scaffolding template id (FR-G2), or null for changes to an existing project.</summary>
    public string? Template { get; set; }
    public string ProjectKind { get; set; } = "unknown";
    public CodeJobStatus Status { get; set; } = CodeJobStatus.Queued;
    public CodeJobAction NextAction { get; set; } = CodeJobAction.Generate;
    public string? PlanJson { get; set; }
    public string? Summary { get; set; }
    /// <summary>Build/test attempt number in the current pass (FR-G5: at most MaxIterations).</summary>
    public int Iteration { get; set; }
    public int MaxIterations { get; set; } = 5;
    /// <summary>User-provided build/test commands, one per line. Null = detected from the project.</summary>
    public string? CommandsOverride { get; set; }
    public bool AddTests { get; set; }
    public bool? BuildPassed { get; set; }
    public string? BuildLog { get; set; }
    public string? SandboxNote { get; set; }
    /// <summary>Feedback for the next Revise pass.</summary>
    public string? Feedback { get; set; }
    public string? ModelUsed { get; set; }
    public string? Error { get; set; }
    public bool PrivateMode { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public List<CodeJobFile> Files { get; set; } = [];
}

public enum FileChangeKind { Added, Modified, Deleted }
public enum FileDecision { Pending, Accepted, Rejected }

/// <summary>FR-G6: one changed file in a job's diff, with the user's decision.</summary>
public class CodeJobFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    /// <summary>Path relative to the project root, with forward slashes.</summary>
    public string Path { get; set; } = "";
    public FileChangeKind Change { get; set; }
    public FileDecision Decision { get; set; } = FileDecision.Pending;
    public bool EditedByUser { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
}
