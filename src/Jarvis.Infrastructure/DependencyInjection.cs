using Jarvis.Core.Llm;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Agents;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Chat;
using Jarvis.Infrastructure.Electronics;
using Jarvis.Infrastructure.Robotics;
using Jarvis.Infrastructure.Email;
using Jarvis.Infrastructure.Notifications;
using Jarvis.Infrastructure.Voice;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Knowledge;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Tasks;
using Jarvis.Infrastructure.Teams;
using Jarvis.Infrastructure.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Security;
using Jarvis.Infrastructure.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddJarvisInfrastructure(this IServiceCollection services, IConfiguration config, string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        services.Configure<JarvisOptions>(config.GetSection("Jarvis"));
        services.AddSingleton(TimeProvider.System);

        // Database: SQLite (zero setup) or PostgreSQL (Docker Compose). SQL Server can be added the same way.
        var dbProvider = config["Database:Provider"] ?? "Sqlite";
        var cs = config.GetConnectionString("Jarvis");
        services.AddDbContextFactory<JarvisDbContext>(o =>
        {
            switch (dbProvider.ToLowerInvariant())
            {
                case "postgres" or "postgresql":
                    o.UseNpgsql(cs ?? throw new InvalidOperationException("ConnectionStrings:Jarvis is required for PostgreSQL"),
                        b => b.MigrationsAssembly("Jarvis.Migrations.Postgres"));
                    break;
                case "sqlite":
                    o.UseSqlite(cs ?? $"Data Source={Path.Combine(dataDirectory, "jarvis.db")}",
                        b => b.MigrationsAssembly("Jarvis.Migrations.Sqlite"));
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported Database:Provider '{dbProvider}'");
            }
        });
        services.AddSingleton<DatabaseInitializer>();

        // SEC-2: keys for the vault are persisted so saved provider keys survive restarts.
        var dp = services.AddDataProtection()
            .SetApplicationName("Jarvis")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
        // On Windows the key ring itself is encrypted with DPAPI (tied to the Windows user).
        // In Docker/Linux it sits in the data volume; keep that volume private.
        if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();
        services.AddSingleton<ISecretVault, DataProtectionVault>();
        services.AddSingleton<IAuditLogger, AuditLogger>();

        // Model router (section 4).
        services.AddHttpClient(OpenAiCompatibleClient.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<ILlmClient, OpenAiCompatibleClient>();
        services.AddSingleton(sp => new UsageTracker(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<JarvisOptions>>().Value.Routing.SkipThreshold));
        services.AddSingleton<IUsageTracker>(sp => sp.GetRequiredService<UsageTracker>());
        services.AddSingleton<IProviderCatalog, ProviderCatalog>();
        services.AddSingleton<ModelRouter>();
        services.AddSingleton<IModelRouter>(sp => sp.GetRequiredService<ModelRouter>());
        services.AddSingleton<IEmbeddingRouter>(sp => sp.GetRequiredService<ModelRouter>());
        services.AddHostedService<UsagePersistenceService>();

        services.AddSingleton<ChatService>();
        services.AddSingleton<UserSettingsService>();
        services.AddSingleton<ProviderAdminService>();

        // Phase 3: tools (section 7), planner/executor (section 5).
        services.Configure<ToolsOptions>(config.GetSection("Jarvis:Tools"));
        services.Configure<TaskOptions>(config.GetSection("Jarvis:Tasks"));
        services.AddSingleton(new JarvisPaths(dataDirectory));
        services.AddSingleton<WorkspaceGuard>();
        var allowPrivateFetch = config.GetValue<bool>("Jarvis:Tools:AllowPrivateNetworkFetch");
        var fetchTimeout = config.GetValue<int?>("Jarvis:Tools:FetchTimeoutSeconds") ?? 20;
        services.AddHttpClient(SafeWeb.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(fetchTimeout))
            .ConfigurePrimaryHttpMessageHandler(() => SafeWeb.CreateHandler(allowPrivateFetch));
        services.AddHttpClient(WebSearchTool.SearxngClientName, c => c.Timeout = TimeSpan.FromSeconds(15));

        services.AddSingleton<ITool, FsListTool>();
        services.AddSingleton<ITool, FsReadTool>();
        services.AddSingleton<ITool, FsSearchTool>();
        services.AddSingleton<ITool, FsWriteTool>();
        services.AddSingleton<ITool, FsMoveTool>();
        services.AddSingleton<ITool, FsDeleteTool>();
        services.AddSingleton<ITool, WebSearchTool>();
        services.AddSingleton<ITool, WebFetchTool>();
        services.AddSingleton<ITool, DocReadTool>();
        services.AddSingleton<ITool, DocCreateTool>();
        services.AddSingleton<ITool, ComposeTool>();
        services.AddSingleton<IToolRegistry, ToolRegistry>();
        services.AddSingleton<ToolPermissionService>();

        services.AddSingleton<TaskEvents>();
        services.AddSingleton<IntentClassifier>();
        services.AddSingleton<Planner>();
        services.AddSingleton<TaskRunner>();
        services.AddSingleton<ITaskQueue>(sp => sp.GetRequiredService<TaskRunner>());
        services.AddHostedService(sp => sp.GetRequiredService<TaskRunner>());
        services.AddSingleton<TaskService>();
        services.AddSingleton<AssistantService>();

        // Phase 4: code generation (section 6), sandbox (SEC-4).
        services.Configure<CodeOptions>(config.GetSection("Jarvis:Code"));
        services.AddSingleton<CodeIndexer>();
        services.AddSingleton<CodeStaging>();
        services.AddSingleton<DockerSandbox>();
        services.AddSingleton<LocalSandbox>();
        services.AddSingleton<DisabledSandbox>();
        services.AddSingleton<ISandbox, SandboxSelector>();
        services.AddSingleton<CodeJobRunner>();
        services.AddSingleton<ICodeJobQueue>(sp => sp.GetRequiredService<CodeJobRunner>());
        services.AddHostedService(sp => sp.GetRequiredService<CodeJobRunner>());
        services.AddSingleton<CodeJobService>();
        services.AddSingleton<ITool, CodeMapTool>();
        services.AddSingleton<KillSwitch>();

        // Phase 5: memory and knowledge base (section 10).
        services.Configure<KnowledgeOptions>(config.GetSection("Jarvis:Knowledge"));
        services.AddSingleton<TextExtraction>();
        services.AddSingleton<KnowledgeSearch>();
        services.AddSingleton<IngestionWorker>();
        services.AddSingleton<IIngestionQueue>(sp => sp.GetRequiredService<IngestionWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<IngestionWorker>());
        services.AddSingleton<KnowledgeService>();
        services.AddHostedService<FolderWatcher>();
        services.AddSingleton<MemoryService>();
        services.AddSingleton<ChatContextBuilder>();
        services.AddSingleton<ITool, KbSearchTool>();
        services.AddSingleton<ITool, KbAddTool>();

        // Phase 6: Agent Factory (section 8).
        services.Configure<AgentOptions>(config.GetSection("Jarvis:Agents"));
        services.AddSingleton<IAgentProfiles, AgentProfileStore>();
        services.AddSingleton<AgentService>();
        services.AddHostedService<AgentScheduler>();
        services.AddSingleton<ITool, CodeAskTool>();
        services.AddSingleton<ITool, CodeJobTool>();
        services.AddSingleton<ITool, AgentRememberTool>();

        // Phase 7: multi-agent teams (FR-O1–O5).
        services.AddSingleton<TeamService>();
        services.AddSingleton<TeamRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<TeamRunner>());
        services.AddSingleton<ITool, AskAgentTool>();

        // Phase 8b: browser automation and QA (FR-Q2, Q3, Q5, Q8, Q9).
        services.Configure<AutomationOptions>(config.GetSection("Jarvis:Automation"));
        services.AddSingleton<UrlGuard>();
        services.AddSingleton<MediaStore>();
        services.AddSingleton<BrowserHost>();
        services.AddSingleton<BrowserAgent>();
        services.AddHttpClient(QaHttp.ClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(sp => QaHttp.CreateHandler(sp.GetRequiredService<UrlGuard>()));
        services.AddSingleton<ITool, BrowserReadTool>();
        services.AddSingleton<ITool, BrowserTaskTool>();
        services.AddSingleton<ITool, WebTestTool>();
        services.AddSingleton<ITool, WebExploreTool>();
        services.AddSingleton<ITool, ApiTestTool>();
        services.AddSingleton<ITool, DependencyAuditTool>();

        // Phase 8c: computer control (section 12), off unless enabled in config and in the user's settings.
        services.AddSingleton<IDesktopProvider, ProcessDesktopProvider>();
        services.AddSingleton<DesktopHost>();
        services.AddSingleton<DesktopAgent>();
        services.AddSingleton<ISystemCommands, ProcessSystemCommands>();
        services.AddSingleton<ITool, DesktopObserveTool>();
        services.AddSingleton<ITool, DesktopTaskTool>();
        services.AddSingleton<ITool, ClipboardTool>();
        services.AddSingleton<ITool, SystemInfoTool>();
        services.AddSingleton<ITool, DesktopSystemTool>();

        // Phase 8d: email, calendar and notifications (section 12).
        services.AddSingleton<IMailTransport, MailKitTransport>();
        services.AddSingleton<EmailService>();
        services.AddSingleton<ITool, EmailSearchTool>();
        services.AddSingleton<ITool, EmailReadTool>();
        services.AddSingleton<ITool, EmailDraftTool>();
        services.AddSingleton<ITool, EmailSendTool>();
        services.AddSingleton<ITool, CalendarEventsTool>();
        services.AddSingleton<ITool, CalendarInviteTool>();
        services.AddHttpClient(NotificationService.TelegramClient, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<NotificationService>();
        services.AddSingleton<TaskNotifier>();
        services.AddHostedService(sp => sp.GetRequiredService<TaskNotifier>());

        // Phase 8a: voice through the local sidecar (jarvis-voice).
        services.Configure<VoiceOptions>(config.GetSection("Jarvis:Voice"));
        services.AddHttpClient(VoiceService.ClientName, c => c.Timeout = TimeSpan.FromSeconds(120));
        services.AddSingleton<VoiceService>();

        // Phase 9: electronics (section 9) — calculators, component KB, hardware projects, firmware, simulation, troubleshooting.
        services.Configure<ElectronicsOptions>(config.GetSection("Jarvis:Electronics"));
        services.AddSingleton<HardwareService>();
        services.AddSingleton<ISerialPorts, SystemSerialPorts>();
        services.AddSingleton<FirmwareService>();
        services.AddSingleton<SpiceRunner>();
        services.AddSingleton<HardwareAssistant>();
        services.AddSingleton<ITool, ElecCalcTool>();
        services.AddSingleton<ITool, ComponentInfoTool>();
        services.AddSingleton<ITool, HwProjectCreateTool>();
        services.AddSingleton<ITool, HwProjectShowTool>();
        services.AddSingleton<ITool, HwEditTool>();
        services.AddSingleton<ITool, HwExportTool>();
        services.AddSingleton<ITool, FwGenerateTool>();
        services.AddSingleton<ITool, FwBuildTool>();
        services.AddSingleton<ITool, FwUploadTool>();
        services.AddSingleton<ITool, SerialReadTool>();
        services.AddSingleton<ITool, HilTestTool>();
        services.AddSingleton<ITool, SerialExplainTool>();
        services.AddSingleton<ITool, TroubleshootTool>();
        services.AddSingleton<ITool, DatasheetReadTool>();
        services.AddSingleton<ITool, SpiceSimTool>();
        services.AddSingleton<ITool, HwTestLogTool>();

        // Phase 10: robot design and physics (sections 9.12–9.16) — concepts, physics checks, simulation, optimisation, CAD/URDF/MJCF exports.
        services.AddSingleton<RobotService>();
        services.AddSingleton<ITool, RobotDesignTool>();
        services.AddSingleton<ITool, RobotAnalyzeTool>();
        services.AddSingleton<ITool, RobotSimulateTool>();
        services.AddSingleton<ITool, RobotImproveTool>();
        services.AddSingleton<ITool, RobotConceptsTool>();
        services.AddSingleton<ITool, RobotExportTool>();
        services.AddSingleton<ITool, RobotExplainTool>();
        return services;
    }
}
