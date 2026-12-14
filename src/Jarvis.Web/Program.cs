using Jarvis.Infrastructure;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tools;
using Jarvis.Web.Components;
using Jarvis.Web.Endpoints;
using Jarvis.Web.Hubs;
using Jarvis.Web.Services;
using Microsoft.AspNetCore.Identity;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

var dataDir = Path.GetFullPath(builder.Configuration["Jarvis:DataDirectory"] ?? Path.Combine(builder.Environment.ContentRootPath, "data"));

// Observability: structured logs to console and a daily rolling file (section 12).
builder.Host.UseSerilog((ctx, lc) => lc
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(Path.Combine(dataDir, "logs", "jarvis-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14));

builder.Services.AddJarvisInfrastructure(builder.Configuration, dataDir);

// SEC-1: ASP.NET Core Identity with cookie sign-in.
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.AddIdentityCore<AppUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        // Length-based policy (NIST 800-63B style) rather than character-class rules.
        o.Password.RequiredLength = 10;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireDigit = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
    })
    .AddEntityFrameworkStores<JarvisDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
builder.Services.ConfigureApplicationCookie(o =>
{
    o.LoginPath = "/account/login";
    o.ExpireTimeSpan = TimeSpan.FromDays(14);
    o.SlidingExpiration = true;
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Lax;
    // API and hub callers get 401 instead of an HTML redirect.
    o.Events.OnRedirectToLogin = ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/hubs"))
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        else
            ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSignalR();
// API clients get "High" / "Ask" instead of enum numbers.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddSingleton<MarkdownRenderer>();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddScoped<AgentDraftHolder>();
builder.Services.AddHostedService<TaskHubBridge>();

var app = builder.Build();

await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
await app.Services.GetRequiredService<ToolPermissionService>().SyncAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseSerilogRequestLogging();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.UseWebSockets(); // voice wake-word stream

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapHub<ChatHub>("/hubs/chat");
app.MapHub<TaskHub>("/hubs/tasks");
app.MapJarvisApi();
app.MapJarvisVoice();
app.MapJarvisElectronics();

app.Run();

public partial class Program;
