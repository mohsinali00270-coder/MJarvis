using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Data;
using Jarvis.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Infrastructure.Electronics;

public sealed record HwProjectSummary(Guid Id, string Name, string? Board, int Version, int Parts, DateTime UpdatedAt, string? Template);
public sealed record HwEditResult(int Version, IReadOnlyList<string> Summary, string Diff, int Errors, int Warnings, IReadOnlyList<string> NewErrors);

/// <summary>Section 9.8: one workspace per robot — design, revisions, calculations, test log and exported files.</summary>
public sealed partial class HardwareService(IDbContextFactory<JarvisDbContext> dbFactory, WorkspaceGuard guard, IAuditLogger audit)
{
    public event Action<Guid>? Changed;

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NonSlug();
    private static string Slug(string name) => NonSlug().Replace(name.ToLowerInvariant(), "-").Trim('-') is { Length: > 0 } s ? s : "project";

    public string FolderPath(HardwareProject p) => Path.Combine(guard.Workspace, p.Folder.Replace('/', Path.DirectorySeparatorChar));

    public async Task<List<HwProjectSummary>> ListAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.HardwareProjects.AsNoTracking().Where(p => p.UserId == userId).OrderByDescending(p => p.UpdatedAt).ToListAsync(ct);
        return rows.Select(p => { var d = HwDesign.Parse(p.DesignJson); return new HwProjectSummary(p.Id, p.Name, d.BoardInfo?.Name, p.Version, d.Parts.Count, p.UpdatedAt, p.Template); }).ToList();
    }

    /// <summary>By id or (case-insensitive) name.</summary>
    public async Task<HardwareProject> GetAsync(string userId, string idOrName, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.HardwareProjects.AsNoTracking().Where(p => p.UserId == userId);
        var p = Guid.TryParse(idOrName, out var id) ? await q.FirstOrDefaultAsync(x => x.Id == id, ct) : await q.FirstOrDefaultAsync(x => x.Name.ToLower() == idOrName.Trim().ToLower(), ct);
        return p ?? throw new ToolException($"No hardware project '{idOrName}'. Projects: {string.Join(", ", (await ListAsync(userId, ct)).Select(x => x.Name))}");
    }

    public async Task<HwDesign> DesignAsync(string userId, string idOrName, CancellationToken ct = default) => HwDesign.Parse((await GetAsync(userId, idOrName, ct)).DesignJson);

    public async Task<HardwareProject> CreateAsync(string userId, string name, string? template, string? description, CancellationToken ct = default)
    {
        name = name.Trim();
        if (name.Length is 0 or > 120) throw new ToolException("Project name: 1–120 characters.");
        HwDesign design;
        if (template is { Length: > 0 })
        {
            design = (HwTemplates.Get(template) ?? throw new ToolException($"Unknown template '{template}'. Templates: {string.Join(", ", HwTemplates.All.Select(t => t.Id))}")).Build();
            design.Name = name;
            if (description is { Length: > 0 }) design.Description = description;
            design.Robot ??= Robotics.RobotPresets.ForHardwareTemplate(template);
        }
        else design = new HwDesign { Name = name, Description = description };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.HardwareProjects.AnyAsync(p => p.UserId == userId && p.Name.ToLower() == name.ToLower(), ct)) throw new ToolException($"A project named '{name}' already exists.");
        var slug = Slug(name);
        var folder = $"hardware/{slug}";
        var n = 2;
        while (await db.HardwareProjects.AnyAsync(p => p.Folder == folder, ct) || Directory.Exists(Path.Combine(guard.Workspace, "hardware", folder["hardware/".Length..])))
            folder = $"hardware/{slug}-{n++}";
        var p = new HardwareProject { UserId = userId, Name = name, Folder = folder, DesignJson = design.ToJson(), Template = template };
        db.HardwareProjects.Add(p);
        db.HardwareRevisions.Add(new HardwareRevision { ProjectId = p.Id, Version = 1, DesignJson = p.DesignJson, Note = template is null ? "created" : $"from template {template}" });
        await db.SaveChangesAsync(ct);
        WriteDesignFile(p);
        await audit.LogAsync(userId, "hardware.create", new { p.Id, p.Name, template }, ct);
        Changed?.Invoke(p.Id);
        return p;
    }

    public async Task DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = await db.HardwareProjects.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct) ?? throw new ToolException("Project not found.");
        db.HardwareProjects.Remove(p);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(userId, "hardware.delete", new { id, p.Name }, ct);
        Changed?.Invoke(id);
    }

    /// <summary>FR-ES3/ED10: applies edit operations as a new revision; the review is re-run so new errors are reported straight away.</summary>
    public async Task<HwEditResult> EditAsync(string userId, string idOrName, JsonArray ops, string? note, CancellationToken ct = default)
    {
        var current = await GetAsync(userId, idOrName, ct);
        var before = HwDesign.Parse(current.DesignJson);
        var (after, summary) = HwEdits.Apply(before, ops);
        var diff = HwEdits.Diff(before, after);
        var oldErrors = DesignReview.Run(before).Findings.Where(f => f.Severity == Severity.Error).Select(f => f.Message).ToHashSet();
        var review = DesignReview.Run(after);
        var version = await SaveVersionAsync(userId, current.Id, after, note ?? string.Join("; ", summary), ct);
        return new HwEditResult(version, summary, diff, review.Errors, review.Warnings,
            review.Findings.Where(f => f.Severity == Severity.Error && !oldErrors.Contains(f.Message)).Select(f => f.Message).ToList());
    }

    /// <summary>Replaces the whole design (UI JSON editor, import) as a new revision.</summary>
    public Task<int> ReplaceAsync(string userId, Guid id, HwDesign design, string note, CancellationToken ct = default) => SaveVersionAsync(userId, id, design, note, ct);

    private async Task<int> SaveVersionAsync(string userId, Guid id, HwDesign design, string note, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = await db.HardwareProjects.FirstOrDefaultAsync(x => x.Id == id && x.UserId == userId, ct) ?? throw new ToolException("Project not found.");
        design.Name = p.Name;
        p.DesignJson = design.ToJson();
        p.Version++;
        p.UpdatedAt = DateTime.UtcNow;
        db.HardwareRevisions.Add(new HardwareRevision { ProjectId = p.Id, Version = p.Version, DesignJson = p.DesignJson, Note = note.Length > 500 ? note[..500] : note });
        await db.SaveChangesAsync(ct);
        WriteDesignFile(p);
        await audit.LogAsync(userId, "hardware.edit", new { p.Id, p.Version, note }, ct);
        Changed?.Invoke(p.Id);
        return p.Version;
    }

    public async Task<List<HardwareRevision>> RevisionsAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.HardwareProjects.AnyAsync(p => p.Id == id && p.UserId == userId, ct)) throw new ToolException("Project not found.");
        return await db.HardwareRevisions.AsNoTracking().Where(r => r.ProjectId == id).OrderByDescending(r => r.Version).ToListAsync(ct);
    }

    public async Task<string> DiffAsync(string userId, Guid id, int from, int to, CancellationToken ct = default)
    {
        var revs = await RevisionsAsync(userId, id, ct);
        var a = revs.FirstOrDefault(r => r.Version == from) ?? throw new ToolException($"No version {from}.");
        var b = revs.FirstOrDefault(r => r.Version == to) ?? throw new ToolException($"No version {to}.");
        return HwEdits.Diff(HwDesign.Parse(a.DesignJson), HwDesign.Parse(b.DesignJson));
    }

    public async Task<int> RestoreAsync(string userId, Guid id, int version, CancellationToken ct = default)
    {
        var rev = (await RevisionsAsync(userId, id, ct)).FirstOrDefault(r => r.Version == version) ?? throw new ToolException($"No version {version}.");
        return await SaveVersionAsync(userId, id, HwDesign.Parse(rev.DesignJson), $"restored version {version}", ct);
    }

    /// <summary>FR-EC4: stores a calculation (inputs and results) in the project.</summary>
    public async Task<int> SaveCalculationAsync(string userId, string idOrName, CalcResult result, IReadOnlyDictionary<string, string?> inputs, string? note, CancellationToken ct = default)
    {
        if (!result.Ok) throw new ToolException("Only complete calculations can be saved.");
        var p = await GetAsync(userId, idOrName, ct);
        var d = HwDesign.Parse(p.DesignJson);
        d.Calculations.Add(new HwCalc { Calculator = result.Id, Inputs = inputs.ToDictionary(k => k.Key, k => k.Value), Results = result.Outputs.ToDictionary(o => o.Name, o => o.Value), Note = note });
        return await SaveVersionAsync(userId, p.Id, d, $"saved calculation {result.Id}", ct);
    }

    public async Task<HardwareTestLog> AddTestLogAsync(string userId, string idOrName, HardwareTestLog entry, CancellationToken ct = default)
    {
        var p = await GetAsync(userId, idOrName, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        entry.ProjectId = p.Id;
        entry.DesignVersion = p.Version;
        entry.Name = entry.Name.Length > 200 ? entry.Name[..200] : entry.Name;
        db.HardwareTestLogs.Add(entry);
        await db.SaveChangesAsync(ct);
        Changed?.Invoke(p.Id);
        return entry;
    }

    public async Task<List<HardwareTestLog>> TestLogAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.HardwareProjects.AnyAsync(p => p.Id == id && p.UserId == userId, ct)) throw new ToolException("Project not found.");
        return await db.HardwareTestLogs.AsNoTracking().Where(t => t.ProjectId == id).OrderByDescending(t => t.CreatedAt).ToListAsync(ct);
    }

    private void WriteDesignFile(HardwareProject p)
    {
        var dir = FolderPath(p);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "design.json"), p.DesignJson);
    }

    public static readonly string[] ExportKinds = ["schematic", "pinout", "block", "wiring", "bom", "kicad", "spice", "wokwi", "testplan", "report"];

    /// <summary>Writes the requested exports into the project folder and returns the relative paths.</summary>
    public async Task<List<string>> ExportAsync(string userId, string idOrName, IReadOnlyCollection<string> kinds, CancellationToken ct = default)
    {
        var p = await GetAsync(userId, idOrName, ct);
        var d = HwDesign.Parse(p.DesignJson);
        var dir = FolderPath(p);
        Directory.CreateDirectory(Path.Combine(dir, "exports"));
        var written = new List<string>();
        void Write(string rel, string content)
        {
            var full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            written.Add($"{p.Folder}/{rel}");
        }
        var all = kinds.Count == 0 || kinds.Contains("all");
        bool Want(string k) => all || kinds.Contains(k, StringComparer.OrdinalIgnoreCase);
        if (Want("schematic")) Write("exports/schematic.svg", HwExports.SchematicSvg(d));
        if (Want("pinout") && d.BoardInfo is not null) Write("exports/pinout.svg", HwExports.PinoutSvg(d));
        if (Want("block")) Write("exports/block-diagram.mmd", HwExports.BlockDiagramMermaid(d));
        if (Want("wiring"))
        {
            Write("exports/wiring.md", HwExports.WiringMarkdown(d));
            Write("exports/wiring.csv", DocCreateTool.ToCsv([["From", "To", "Net", "Wire colour"], .. HwExports.Wiring(d).Select(w => new List<string> { w.From, w.To, w.Net, w.Colour })]));
        }
        if (Want("bom"))
        {
            Write("exports/bom.csv", DocCreateTool.ToCsv(HwExports.BomRows(d)));
            var xlsx = Path.Combine(dir, "exports", "bom.xlsx");
            DocCreateTool.WriteXlsx(xlsx, HwExports.BomRows(d), "BOM");
            written.Add($"{p.Folder}/exports/bom.xlsx");
        }
        if (Want("kicad")) Write("exports/netlist.net", HwExports.KicadNetlist(d));
        if (Want("spice")) Write("exports/circuit.cir", HwExports.SpiceNetlist(d).Netlist);
        if (Want("wokwi") && d.BoardInfo is not null)
        {
            Write("firmware/diagram.json", HwExports.WokwiDiagram(d).Json);
            Write("firmware/wokwi.toml", HwExports.WokwiToml(d));
        }
        if (Want("testplan")) Write("exports/test-plan.md", TestPlan.Markdown(d));
        if (Want("report"))
        {
            var report = await ReportAsync(userId, p, d, ct);
            Write("exports/report.md", report);
            DocCreateTool.WriteDocx(Path.Combine(dir, "exports", "report.docx"), report);
            written.Add($"{p.Folder}/exports/report.docx");
        }
        await audit.LogAsync(userId, "hardware.export", new { p.Id, kinds = string.Join(",", kinds) }, ct);
        return written;
    }

    /// <summary>FR-EP4: the full project report.</summary>
    public async Task<string> ReportAsync(string userId, HardwareProject p, HwDesign d, CancellationToken ct = default)
    {
        var sb = new StringBuilder($"# {d.Name}\n\n{d.Description}\n\nVersion {p.Version} · {d.BoardInfo?.Name ?? "no controller"} · generated {DateTime.Now:yyyy-MM-dd}\n");
        if (d.Requirements.Count > 0) { sb.AppendLine("\n## Requirements"); foreach (var r in d.Requirements) sb.AppendLine($"- {r}"); }
        sb.AppendLine("\n## Block diagram\n\n```mermaid\n" + HwExports.BlockDiagramMermaid(d) + "```");
        sb.AppendLine("\n" + DesignReview.Run(d).ToMarkdown().Replace("## ", "### ").Replace("### Design review", "## Design review"));
        sb.AppendLine("\n## Bill of materials\n\n" + HwExports.BomMarkdown(d));
        if (d.BoardInfo is not null) sb.AppendLine("\n## Pin map\n\n" + HwExports.PinMapMarkdown(d));
        sb.AppendLine("\n## Wiring\n\n" + HwExports.WiringMarkdown(d));
        if (d.Calculations.Count > 0)
        {
            sb.AppendLine("\n## Calculations");
            foreach (var c in d.Calculations)
                sb.AppendLine($"- **{Calculators.Get(c.Calculator)?.Title ?? c.Calculator}** ({string.Join(", ", c.Inputs.Select(i => $"{i.Key} = {i.Value}"))}): {string.Join(", ", c.Results.Select(r => $"{r.Key} = {Eng.N(r.Value)}"))}{(c.Note is null ? "" : " — " + c.Note)}");
        }
        if (d.Robot is { } robot)
        {
            // Phase 10: mechanics, physics, safety review and the design review checklist (FR-RI9).
            var analysis = Robotics.RobotPhysics.Analyze(robot, d);
            sb.AppendLine("\n" + analysis.ToMarkdown(working: false).Replace("## Physics check", "## Mechanics: physics check"));
            sb.AppendLine("\n## Mechanical bill of materials\n\n" + Robotics.RobotExports.MechBomMarkdown(robot));
            sb.AppendLine("\n" + Robotics.RobotImprove.SafetyMarkdown(Robotics.RobotImprove.SafetyReview(robot, analysis, d), Robotics.RobotImprove.Fmea(robot, analysis)));
            sb.AppendLine("\n" + Robotics.RobotImprove.ChecklistMarkdown(robot, analysis, d));
        }
        sb.AppendLine("\n" + TestPlan.Markdown(d).Replace("# Test plan", "## Test plan").Replace("\n## ", "\n### "));
        var log = await TestLogAsync(userId, p.Id, ct);
        if (log.Count > 0)
        {
            sb.AppendLine("\n## Test log\n\n| Date | Kind | Test | Expected | Measured | Result | Notes |\n|---|---|---|---|---|---|---|");
            foreach (var t in log.OrderBy(t => t.CreatedAt))
                sb.AppendLine($"| {t.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} | {t.Kind} | {t.Name} | {t.Expected} | {t.Measured} | {(t.Pass is null ? "—" : t.Pass.Value ? "PASS" : "FAIL")} | {t.Notes} |");
        }
        var revs = await RevisionsAsync(userId, p.Id, ct);
        sb.AppendLine("\n## Revision history");
        foreach (var r in revs.Take(30)) sb.AppendLine($"- v{r.Version} ({r.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}): {r.Note}");
        sb.AppendLine($"\n_{CalcResult.DatasheetNote}_");
        return sb.ToString();
    }

    /// <summary>FR-EP2: step-by-step build guide from the design.</summary>
    public static string BuildGuide(HwDesign d)
    {
        var sb = new StringBuilder($"# Build guide: {d.Name}\n\n⚠ Work with the battery disconnected. {ElectronicsSafety.FirstPower}\n");
        var step = 1;
        sb.AppendLine($"\n{step++}. **Gather the parts** (see the BOM): {string.Join(", ", HwExports.Bom(d).Select(l => $"{l.Qty}× {l.Part}{(l.Value is null ? "" : " " + l.Value)}"))}.");
        foreach (var r in d.Power.Where(p => p.Kind == "regulator" && p.Part is not null && d.Part(p.Part)?.Info?.Category == "power"))
            sb.AppendLine($"{step++}. **Set {r.Part} to {r.Voltage} V** before connecting anything to it: power its input, turn the trimmer while measuring the output.");
        sb.AppendLine($"{step++}. **Mount** the controller, drivers and sensors on the chassis; keep motor wires away from sensor wires; place the battery low and central.");
        sb.AppendLine($"{step++}. **Ground first:** run black wires from every module's GND to one common point.");
        foreach (var r in d.Power) sb.AppendLine($"{step++}. **{r.Name} ({r.Voltage} V):** wire {string.Join(", ", d.Net(r.Name)?.Nodes ?? [])} with red wire{(r.Kind == "battery" ? " through the fuse" : "")}.");
        sb.AppendLine($"{step++}. **Signals:** follow the wiring table one row at a time and tick each off:");
        foreach (var w in HwExports.Wiring(d).Where(w => !HwDesign.IsGround(w.Net) && d.Power.All(p => p.Name != w.Net))) sb.AppendLine($"   - {w.From} → {w.To} ({w.Colour})");
        sb.AppendLine($"{step++}. **Check before power:** do the visual and continuity checks of the test plan.");
        sb.AppendLine($"{step++}. **First power-on** with a current limit, then upload the self-test firmware and work through the module tests.");
        return sb.ToString();
    }
}
