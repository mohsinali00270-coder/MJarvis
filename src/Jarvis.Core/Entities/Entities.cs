namespace Jarvis.Core.Entities;

// Core tables from spec section 14. Users live in Infrastructure (ASP.NET Core Identity).

public class Conversation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Title { get; set; } = "New chat";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public bool IsPinned { get; set; }
    /// <summary>Section 10 short-term memory: running summary of messages older than the history window.</summary>
    public string? Summary { get; set; }
    /// <summary>How many of the oldest messages the summary covers.</summary>
    public int SummaryMessageCount { get; set; }
    /// <summary>FR-M3: knowledge collections (ids, JSON array) this conversation may search.</summary>
    public string CollectionsJson { get; set; } = "[]";
    public List<Message> Messages { get; set; } = [];
}

public enum MessageRole { System, User, Assistant, Tool }

public class Message
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConversationId { get; set; }
    public Conversation? Conversation { get; set; }
    public MessageRole Role { get; set; }
    public string Content { get; set; } = "";
    public string? ModelUsed { get; set; }
    public int Tokens { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>FR-C2: detected intent of a user message (chat, code, task, research, agent-build, schedule).</summary>
    public string? Intent { get; set; }
    /// <summary>Set on the assistant message that carries a task card.</summary>
    public Guid? TaskId { get; set; }
    /// <summary>FR-M2: knowledge-base sources retrieved for this answer (JSON), with which ones were cited.</summary>
    public string? SourcesJson { get; set; }
}

public enum JarvisTaskStatus { Queued, Running, WaitingForApproval, Done, Failed, Cancelled }

public class JarvisTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Goal { get; set; } = "";
    public string Title { get; set; } = "";
    public JarvisTaskStatus Status { get; set; } = JarvisTaskStatus.Queued;
    public string? PlanJson { get; set; }
    public Guid? ParentTaskId { get; set; }
    public Guid? AgentId { get; set; }
    public Guid? ConversationId { get; set; }
    public string? Intent { get; set; }
    /// <summary>The final report shown to the user.</summary>
    public string? ResultText { get; set; }
    public string? Error { get; set; }
    public int ReplanCount { get; set; }
    public bool PrivateMode { get; set; }
    /// <summary>SEC-6: the goal came from outside (webhook, file change, email). Every step counts as built from untrusted content.</summary>
    public bool InputUntrusted { get; set; }
    /// <summary>manual, test, chat, schedule, fileChange, webhook, team or agent.</summary>
    public string? TriggeredBy { get; set; }
    /// <summary>Set when the task works a team board item (section 8 multi-agent).</summary>
    public Guid? TeamRunId { get; set; }
    /// <summary>FR-O4: when another agent called this one, its risk ceiling caps this run's.</summary>
    public RiskLevel? RiskCap { get; set; }
    /// <summary>FR-O5: model tokens used by planning, steps and the report.</summary>
    public int TokensUsed { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public List<TaskStep> Steps { get; set; } = [];
}

public class TaskStep
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public int StepNo { get; set; }
    public string Title { get; set; } = "";
    public string Tool { get; set; } = "";
    public string? InputJson { get; set; }
    /// <summary>Text output that later steps and the final report see.</summary>
    public string? OutputJson { get; set; }
    public JarvisTaskStatus Status { get; set; } = JarvisTaskStatus.Queued;
    public int Attempts { get; set; }
    public string? Error { get; set; }
    /// <summary>SEC-6: the output came from untrusted content, or the input was built from it.</summary>
    public bool Untrusted { get; set; }
    public long DurationMs { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

public enum TaskLogLevel { Info, Warning, Error }

/// <summary>FR-C5: live log lines for a task.</summary>
public class TaskLog
{
    public long Id { get; set; }
    public Guid TaskId { get; set; }
    public int? StepNo { get; set; }
    public TaskLogLevel Level { get; set; }
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>FR-T4: every tool call with input, output, duration and the agent that called it.</summary>
public class ToolCall
{
    public long Id { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? StepId { get; set; }
    public string Tool { get; set; } = "";
    public string Agent { get; set; } = "jarvis";
    public string InputJson { get; set; } = "{}";
    public string? Output { get; set; }
    public bool Success { get; set; }
    public string? Error { get; set; }
    public long DurationMs { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum MemoryScope { None, Private, Shared }

/// <summary>Section 8: a saved agent (role + models + tools + memory + triggers + limits).</summary>
public class AgentDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Role { get; set; } = "";
    public string Instructions { get; set; } = "";
    /// <summary>Ordered "provider:model" list; empty = the default routes.</summary>
    public string ModelPrefsJson { get; set; } = "[]";
    /// <summary>Allowed tool names.</summary>
    public string ToolsJson { get; set; } = "[]";
    /// <summary>The highest risk any of its tool calls may have.</summary>
    public RiskLevel RiskCeiling { get; set; } = RiskLevel.Medium;
    public MemoryScope MemoryScope { get; set; } = MemoryScope.Private;
    /// <summary>Also give the agent the user's own remembered facts (for personal agents).</summary>
    public bool UseUserMemory { get; set; }
    /// <summary>Knowledge collections (ids, JSON) the agent may search.</summary>
    public string CollectionsJson { get; set; } = "[]";
    public string InputsDescription { get; set; } = "";
    public string OutputFormat { get; set; } = "";
    public int MaxSteps { get; set; } = 8;
    public int MaxTokens { get; set; } = 4000;
    public int TimeoutMinutes { get; set; } = 15;
    /// <summary>Start runs without waiting for plan approval when every planned step is low risk. Risky steps still ask.</summary>
    public bool AutoApprovePlan { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public string? TemplateId { get; set; }
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<AgentTrigger> Triggers { get; set; } = [];
}

public enum AgentTriggerType { Manual, Schedule, FileChange, Webhook, Email }

/// <summary>FR-A5: what starts an agent run.</summary>
public class AgentTrigger
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AgentId { get; set; }
    public AgentTriggerType Type { get; set; }
    /// <summary>5-field cron expression for schedules, e.g. "0 2 * * *".</summary>
    public string? Cron { get; set; }
    /// <summary>Folder watched by a file-change trigger.</summary>
    public string? Path { get; set; }
    public string? Pattern { get; set; }
    /// <summary>The input the run starts with.</summary>
    public string? Input { get; set; }
    /// <summary>SHA-256 of the webhook token. The token itself is shown once and never stored.</summary>
    public string? WebhookSecretHash { get; set; }
    /// <summary>Email trigger: the name of the user's email account to watch.</summary>
    public string? Account { get; set; }
    /// <summary>Email trigger: highest IMAP UID already seen in the inbox.</summary>
    public long? LastUid { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime? NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>FR-A3: every saved version of an agent, as its portable JSON.</summary>
public class AgentVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AgentId { get; set; }
    public int Version { get; set; }
    public string Json { get; set; } = "";
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>FR-O1 team patterns.</summary>
public enum TeamPattern { Pipeline, Supervisor, GroupChat, FanOut }

/// <summary>Section 8 multi-agent team: member agents with roles, a pattern and budgets.</summary>
public class AgentTeam
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public TeamPattern Pattern { get; set; } = TeamPattern.Pipeline;
    /// <summary>Ordered [{ "agentId", "role" }]; roles: stage, worker, supervisor, merger, debater, judge.</summary>
    public string MembersJson { get; set; } = "[]";
    /// <summary>Debate rounds (group chat) or review rounds (supervisor).</summary>
    public int Rounds { get; set; } = 2;
    public int MaxParallel { get; set; } = 3;
    /// <summary>FR-O5: the team pauses and asks before going past these.</summary>
    public int StepBudget { get; set; } = 40;
    public int TokenBudget { get; set; } = 60_000;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public enum TeamRunStatus { Running, Paused, Done, Failed, Cancelled }

/// <summary>One run of a team on a goal.</summary>
public class TeamRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TeamId { get; set; }
    public string UserId { get; set; } = "";
    public string TeamName { get; set; } = "";
    public string Goal { get; set; } = "";
    public TeamPattern Pattern { get; set; }
    public TeamRunStatus Status { get; set; } = TeamRunStatus.Running;
    /// <summary>Why the run is paused (budget, failed item, or the user).</summary>
    public string? PauseReason { get; set; }
    public int StepBudget { get; set; }
    public int TokenBudget { get; set; }
    public int StepsUsed { get; set; }
    public int TokensUsed { get; set; }
    /// <summary>Snapshot of the members at start, so editing the team does not change a running board.</summary>
    public string MembersJson { get; set; } = "[]";
    public int Rounds { get; set; }
    public int MaxParallel { get; set; }
    public string? ResultText { get; set; }
    public string? Error { get; set; }
    public Guid? ConversationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAt { get; set; }
    public List<TeamBoardItem> Items { get; set; } = [];
}

public enum BoardItemStatus { Queued, Running, WaitingForApproval, Done, Failed, Skipped }

/// <summary>Task: a full agent run with tools. Reply: one model call in the agent's voice (debate turns, supervisor decisions).</summary>
public enum BoardItemKind { Task, Reply }

/// <summary>FR-O2: one card on the shared task board — task, owner, status and artefact (its output).</summary>
public class TeamBoardItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TeamRunId { get; set; }
    public int Seq { get; set; }
    public string Title { get; set; } = "";
    public Guid OwnerAgentId { get; set; }
    public string OwnerName { get; set; } = "";
    /// <summary>stage, worker, merge, plan, review, turn or judge.</summary>
    public string Role { get; set; } = "worker";
    public BoardItemKind Kind { get; set; }
    public BoardItemStatus Status { get; set; } = BoardItemStatus.Queued;
    public string Input { get; set; } = "";
    public string? Output { get; set; }
    /// <summary>Seq numbers this item waits for (JSON array).</summary>
    public string DependsOnJson { get; set; } = "[]";
    public int Round { get; set; }
    public Guid? TaskId { get; set; }
    public bool Untrusted { get; set; }
    public int StepsUsed { get; set; }
    public int TokensUsed { get; set; }
    public bool EditedByUser { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

public enum RiskLevel { Low, Medium, High }

/// <summary>SEC-3: Off = never run; Ask = approval every time; Auto = run without asking (Low risk only).</summary>
public enum ToolPermission { Off, Ask, Auto }

public class ToolDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Schema { get; set; } = "{}";
    public RiskLevel RiskLevel { get; set; }
    public string? McpServerUrl { get; set; }
    public bool IsEnabled { get; set; } = true;
    public ToolPermission Permission { get; set; } = ToolPermission.Ask;
}

/// <summary>A model provider. Defaults are seeded from configuration; the Settings screen can override the key and enabled flag.</summary>
public class Provider
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string? EncryptedKey { get; set; }
    public string LimitsJson { get; set; } = "{}";
    public bool IsEnabled { get; set; } = true;
    public bool IsLocal { get; set; }
    public bool TrainsOnData { get; set; }
}

public class ProviderUsage
{
    public Guid ProviderId { get; set; }
    public DateOnly Date { get; set; }
    public int Requests { get; set; }
    public long Tokens { get; set; }
}

/// <summary>Section 10 long-term memory: one editable, deletable fact about the user.</summary>
public class MemoryFact
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Fact { get; set; } = "";
    /// <summary>preference, person, project, decision or other.</summary>
    public string Category { get; set; } = "other";
    /// <summary>Where it came from: "you" (typed or /remember) or "chat:&lt;conversation id&gt;" (learned).</summary>
    public string? Source { get; set; }
    public byte[]? Embedding { get; set; }
    public string? EmbeddingModel { get; set; }
    /// <summary>Set for an agent's private memory; null for the user's own facts.</summary>
    public Guid? AgentId { get; set; }
    /// <summary>Set for team-shared memory (agents with memory scope "shared").</summary>
    public Guid? TeamId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>FR-M3: a named set of documents; chats and agents search only the collections they are given.</summary>
public class KbCollection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Created automatically for files attached in one chat.</summary>
    public Guid? ConversationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<KbDocument> Documents { get; set; } = [];
}

public enum KbDocStatus { Pending, Indexing, Indexed, Failed }

public class KbDocument
{
    public Guid DocId { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public Guid CollectionId { get; set; }
    /// <summary>Original location: file path, URL, or "note".</summary>
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>upload, file, folder, url, note or image.</summary>
    public string SourceType { get; set; } = "upload";
    /// <summary>Copy kept under data/kb for re-indexing and download (uploads, URLs, notes).</summary>
    public string? StoredFile { get; set; }
    public string? ContentHash { get; set; }
    public KbDocStatus Status { get; set; } = KbDocStatus.Pending;
    public string? Error { get; set; }
    public int ChunkCount { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>Indexed for keyword search, but vectors are missing (no embedding model was available).</summary>
    public bool NeedsEmbedding { get; set; }
    public Guid? LinkedFolderId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? IndexedAt { get; set; }
    public List<KbChunk> Chunks { get; set; } = [];
}

public class KbChunk
{
    public Guid ChunkId { get; set; } = Guid.NewGuid();
    public Guid DocId { get; set; }
    public int Ordinal { get; set; }
    public string Text { get; set; } = "";
    /// <summary>Human-readable place in the source, e.g. "page 3", "§ Pricing", "lines 40–92".</summary>
    public string? Location { get; set; }
    /// <summary>Unit-length float32 vector, little-endian bytes. Portable across SQLite and PostgreSQL.</summary>
    public byte[]? Embedding { get; set; }
    /// <summary>"provider:model" that produced the vector; only vectors from the same model are compared.</summary>
    public string? EmbeddingModel { get; set; }
}

/// <summary>FR-M5: a folder whose files are kept indexed in a collection.</summary>
public class KbLinkedFolder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public Guid CollectionId { get; set; }
    public string Path { get; set; } = "";
    /// <summary>Semicolon-separated file patterns, e.g. "*.md;*.pdf". Empty = all supported files.</summary>
    public string Pattern { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTime? LastScanAt { get; set; }
    public string? LastError { get; set; }
}

public enum ApprovalKind { Plan, Step }

public class Approval
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    /// <summary>Null for a plan approval.</summary>
    public Guid? TaskStepId { get; set; }
    public ApprovalKind Kind { get; set; }
    public string Preview { get; set; } = "";
    /// <summary>null = pending, otherwise "approved" or "rejected".</summary>
    public string? Decision { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? DecidedAt { get; set; }
}

public class AuditLog
{
    public long Id { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string DetailsJson { get; set; } = "{}";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Section 12 (email): an IMAP/SMTP account. The password is encrypted with the secret vault.</summary>
public class EmailAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    /// <summary>Short name used by tools and triggers, e.g. "work".</summary>
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string ImapHost { get; set; } = "";
    public int ImapPort { get; set; } = 993;
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string Username { get; set; } = "";
    public string PasswordCipher { get; set; } = "";
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum NotificationKind { TaskDone, TaskFailed, ApprovalNeeded, Info }

/// <summary>An in-app notification; also pushed to Telegram or email when the user turned those on.</summary>
public class Notification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public NotificationKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Link { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReadAt { get; set; }
}

/// <summary>Where and when to notify the user. The Telegram bot token is encrypted with the secret vault.</summary>
public class NotificationPrefs
{
    public string UserId { get; set; } = "";
    public bool OnDone { get; set; } = true;
    public bool OnFailed { get; set; } = true;
    public bool OnApproval { get; set; } = true;
    public string? TelegramTokenCipher { get; set; }
    public string? TelegramChatId { get; set; }
    /// <summary>Send notifications by email from the default account to this address.</summary>
    public string? EmailTo { get; set; }
}

/// <summary>Section 9.8: one robot / hardware project. The design JSON holds parts, nets, pin map, power and calculations.</summary>
public class HardwareProject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Folder under the workspace (hardware/&lt;slug&gt;) with exports and firmware.</summary>
    public string Folder { get; set; } = "";
    public string DesignJson { get; set; } = "{}";
    public int Version { get; set; } = 1;
    public string? Template { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<HardwareRevision> Revisions { get; set; } = [];
    public List<HardwareTestLog> TestLog { get; set; } = [];
}

/// <summary>FR-ED10: every saved version of a design.</summary>
public class HardwareRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public int Version { get; set; }
    public string DesignJson { get; set; } = "{}";
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>FR-ET11: a measurement, test result, photo or fix recorded for a project.</summary>
public class HardwareTestLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    /// <summary>measurement, test, fix, photo or note.</summary>
    public string Kind { get; set; } = "measurement";
    public string Name { get; set; } = "";
    public string? Expected { get; set; }
    public string? Measured { get; set; }
    /// <summary>true = pass, false = fail, null = not judged / manual.</summary>
    public bool? Pass { get; set; }
    public string? Notes { get; set; }
    public string? PhotoPath { get; set; }
    public int DesignVersion { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
