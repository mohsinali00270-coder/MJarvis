using System.Security.Claims;
using System.Text.Json.Nodes;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;
using Jarvis.Infrastructure.Robotics;
using Jarvis.Infrastructure.Tools;
using Microsoft.AspNetCore.StaticFiles;

namespace Jarvis.Web.Endpoints;

/// <summary>Section 9: REST API for hardware projects, calculators and the component library.</summary>
public static class ElectronicsEndpoints
{
    public sealed record CreateRequest(string Name, string? Template, string? Description);
    public sealed record EditRequest(JsonArray Ops, string? Note);
    public sealed record RobotInitRequest(string Kind);
    public sealed record RobotPatchRequest(JsonObject Patch, string? Note);
    public sealed record SimRequest(List<string>? Scenarios, int? MonteCarlo, int? Seed);
    public sealed record ApplyRequest(string Suggestion);

    public static void MapJarvisElectronics(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization().AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ToolException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        api.MapGet("/electronics/calculators", () => Calculators.All.Select(c => new { c.Id, c.Category, c.Title, c.Description,
            inputs = c.Inputs.Select(i => new { i.Name, i.Label, i.Unit, kind = i.Kind.ToString().ToLowerInvariant(), i.Default, i.DefaultText, i.Required, i.Choices }) }));
        api.MapPost("/electronics/calculators/{id}", (string id, Dictionary<string, string?> inputs) =>
            Calculators.Get(id) is { } c ? Results.Ok(c.Evaluate(inputs) is var r ? new { r.Ok, r.Missing, r.Errors, r.Assumptions, r.Warnings, r.Steps, r.Outputs, markdown = r.ToMarkdown() } : null) : Results.NotFound());
        api.MapGet("/electronics/components", (string? q) => (q is { Length: > 0 } ? ComponentLibrary.Search(q, 20) : ComponentLibrary.All).Select(c => new { c.Key, c.Name, c.Category, c.Summary }));
        api.MapGet("/electronics/components/{key}", (string key) => ComponentLibrary.Get(key) is { } c ? Results.Ok(c) : Results.NotFound());
        api.MapGet("/electronics/templates", () => HwTemplates.All.Select(t => new { t.Id, t.Name, t.Summary }));

        var hw = api.MapGroup("/hardware");
        hw.MapGet("", (ClaimsPrincipal u, HardwareService h, CancellationToken ct) => h.ListAsync(Id(u), ct));
        hw.MapPost("", async (ClaimsPrincipal u, HardwareService h, CreateRequest b, CancellationToken ct) =>
        {
            var p = await h.CreateAsync(Id(u), b.Name, b.Template, b.Description, ct);
            return Results.Created($"/api/hardware/{p.Id}", new { p.Id, p.Name, p.Folder });
        });
        hw.MapGet("/{id:guid}", async (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) =>
        {
            var p = await h.GetAsync(Id(u), id.ToString(), ct);
            return Results.Ok(new { p.Id, p.Name, p.Version, p.Folder, design = JsonNode.Parse(p.DesignJson) });
        });
        hw.MapDelete("/{id:guid}", async (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) => { await h.DeleteAsync(Id(u), id, ct); return Results.NoContent(); });
        hw.MapPost("/{id:guid}/edit", (ClaimsPrincipal u, HardwareService h, Guid id, EditRequest b, CancellationToken ct) => h.EditAsync(Id(u), id.ToString(), b.Ops, b.Note, ct));
        hw.MapGet("/{id:guid}/review", async (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) =>
        {
            var r = DesignReview.Run(await h.DesignAsync(Id(u), id.ToString(), ct));
            return Results.Ok(new { r.Errors, r.Warnings, findings = r.Findings.Select(f => new { severity = f.Severity.ToString(), f.Rule, f.Message, f.Fix, f.Refs }),
                budget = r.Budget.Select(b => new { b.Rail, b.Voltage, b.TypicalA, b.PeakA, b.MaxA, b.RunTimeHours }) });
        });
        hw.MapGet("/{id:guid}/revisions", (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) => h.RevisionsAsync(Id(u), id, ct));
        hw.MapGet("/{id:guid}/diff", async (ClaimsPrincipal u, HardwareService h, Guid id, int from, int to, CancellationToken ct) => Results.Text(await h.DiffAsync(Id(u), id, from, to, ct)));
        hw.MapGet("/{id:guid}/testlog", (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) => h.TestLogAsync(Id(u), id, ct));
        hw.MapGet("/{id:guid}/bom.csv", async (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) =>
        {
            var p = await h.GetAsync(Id(u), id.ToString(), ct);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(HwExports.BomCsv(HwDesign.Parse(p.DesignJson))), "text/csv", $"{p.Name}-bom.csv");
        });
        hw.MapGet("/{id:guid}/pins.h", async (ClaimsPrincipal u, HardwareService h, Guid id, CancellationToken ct) =>
            Results.Text(Firmware.PinsHeader(await h.DesignAsync(Id(u), id.ToString(), ct)), "text/plain"));
        // Phase 10: robot mechanics, physics, simulation and improvement.
        api.MapGet("/robots/kinds", () => RobotSpec.Kinds);
        api.MapGet("/robots/catalog", () => new { motors = RobotParts.Motors, batteries = RobotParts.Batteries, materials = Materials.All });
        api.MapPost("/robots/concepts", (RobotGoals goals) =>
        {
            if (string.IsNullOrWhiteSpace(goals.Task)) throw new ToolException("task is required.");
            var list = RobotConcepts.Propose(goals);
            return new { concepts = list.Select(c => new { c.Kind, c.Title, c.Summary, c.Total, c.Pros, c.Cons, c.Scores, failed = c.Analysis.Failed, spec = JsonNode.Parse(c.Spec.ToJson()) }), markdown = RobotConcepts.Markdown(goals, list) };
        });
        var robot = hw.MapGroup("/{id:guid}/robot");
        robot.MapGet("", async (ClaimsPrincipal u, RobotService r, Guid id, CancellationToken ct) =>
        {
            var (_, d, s) = await r.GetAsync(Id(u), id.ToString(), ct);
            var a = RobotPhysics.Analyze(s, d);
            return Results.Ok(new { spec = JsonNode.Parse(s.ToJson()), checks = a.Checks.Select(c => new { c.Id, c.Area, c.Title, c.Need, c.Have, c.Unit, rule = c.Rule.ToString(), c.MarginPct, c.Pass, c.Tight, c.Advice }),
                metrics = a.Metrics, a.Warnings, a.Assumptions, power = a.Power, markdown = a.ToMarkdown() });
        });
        robot.MapPost("/init", (ClaimsPrincipal u, RobotService r, Guid id, RobotInitRequest b, CancellationToken ct) => r.InitAsync(Id(u), id.ToString(), b.Kind, ct));
        robot.MapPost("/patch", async (ClaimsPrincipal u, RobotService r, Guid id, RobotPatchRequest b, CancellationToken ct) =>
        {
            var (v, diff) = await r.PatchAsync(Id(u), id.ToString(), b.Patch, b.Note, ct);
            return new { version = v, diff };
        });
        robot.MapPost("/simulate", async (ClaimsPrincipal u, RobotService r, Guid id, SimRequest b, CancellationToken ct) =>
        {
            var rep = await r.SimulateAsync(Id(u), id.ToString(), b.Scenarios, b.MonteCarlo ?? 20, b.Seed ?? 42, ct);
            return new { rep.Passed, rep.Summary, runs = rep.Runs.Select(x => new { x.Scenario, x.Success, x.Outcome, x.Metrics, x.Events }),
                robustness = rep.Robustness.ToDictionary(k => k.Key, k => new { ok = k.Value.Ok, total = k.Value.Total }),
                comparisons = rep.Comparisons.Select(c => new { c.Quantity, c.Simulated, c.Calculated, c.Unit, c.DiffPct, c.Flagged }), markdown = rep.ToMarkdown() };
        });
        robot.MapGet("/suggestions", async (ClaimsPrincipal u, RobotService r, Guid id, string? area, CancellationToken ct) =>
        {
            var (_, d, s) = await r.GetAsync(Id(u), id.ToString(), ct);
            return RobotImprove.Suggest(s, d, 6, area).Select(x => new { x.Id, x.Title, x.Why, x.Effort, x.CostDelta, x.SideEffects, x.Effect, x.FixedChecks, x.BrokenChecks, x.Score, table = x.Table });
        });
        robot.MapGet("/optimise", async (ClaimsPrincipal u, RobotService r, Guid id, string goal, CancellationToken ct) =>
        {
            var (_, d, s) = await r.GetAsync(Id(u), id.ToString(), ct);
            var o = RobotImprove.Optimise(s, goal, d);
            return new { o.Goal, o.Before, o.After, o.Unit, o.Evaluated, o.Feasible, o.Changes, table = o.Table };
        });
        robot.MapPost("/apply", async (ClaimsPrincipal u, RobotService r, Guid id, ApplyRequest b, CancellationToken ct) =>
        {
            var x = await r.ApplyAsync(Id(u), id.ToString(), b.Suggestion, true, ct);
            return new { x.Version, x.Change, x.FailedBefore, x.FailedAfter, table = x.Table, simulation = x.Simulation?.Summary };
        });
        robot.MapGet("/robot.urdf", async (ClaimsPrincipal u, RobotService r, Guid id, CancellationToken ct) =>
        {
            var (p, _, s) = await r.GetAsync(Id(u), id.ToString(), ct);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(RobotExports.Urdf(s, p.Name)), "application/xml", "robot.urdf");
        });
        robot.MapGet("/robot.xml", async (ClaimsPrincipal u, RobotService r, Guid id, CancellationToken ct) =>
        {
            var (p, _, s) = await r.GetAsync(Id(u), id.ToString(), ct);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(RobotExports.Mjcf(s, p.Name)), "application/xml", "robot.xml");
        });
        robot.MapPost("/export", (ClaimsPrincipal u, RobotService r, Guid id, List<string>? kinds, CancellationToken ct) => r.ExportAsync(Id(u), id.ToString(), kinds ?? [], ct));

        // Files written by exports and firmware generation, only inside the project's own folder.
        hw.MapGet("/{id:guid}/files/{**path}", async (ClaimsPrincipal u, HardwareService h, WorkspaceGuard guard, Guid id, string path, CancellationToken ct) =>
        {
            var p = await h.GetAsync(Id(u), id.ToString(), ct);
            var root = Path.GetFullPath(h.FolderPath(p)) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return Results.NotFound();
            guard.Resolve(full); // also refuses links/junctions
            if (!new FileExtensionContentTypeProvider().TryGetContentType(full, out var type)) type = "application/octet-stream";
            // Always a download (Content-Disposition: attachment): files in the workspace are never rendered as pages here.
            return Results.File(full, type is "text/html" or "image/svg+xml" ? "application/octet-stream" : type, Path.GetFileName(full));
        });
    }

    private static string Id(ClaimsPrincipal u) => u.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
}
