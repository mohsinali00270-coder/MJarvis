using System.Text;
using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Security;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;
using Jarvis.Infrastructure.Tools;

namespace Jarvis.Infrastructure.Robotics;

/// <summary>FR-RI4: the result of applying a change — new version, what changed, and the re-run numbers.</summary>
public sealed record ApplyResult(int Version, string Change, IReadOnlyList<BeforeAfter> Table, int FailedBefore, int FailedAfter, SimReport? Simulation);

/// <summary>
/// Phase 10: the robot workspace on top of a hardware project. The robot spec lives in the design JSON, so every change is a
/// revision with a diff, and calculations, drawings and simulations are always re-run from the current version (FR-PH5).
/// </summary>
public sealed class RobotService(HardwareService hardware, IAuditLogger audit)
{
    public async Task<(HardwareProject Project, HwDesign Design, RobotSpec Spec)> GetAsync(string userId, string idOrName, CancellationToken ct = default)
    {
        var p = await hardware.GetAsync(userId, idOrName, ct);
        var d = HwDesign.Parse(p.DesignJson);
        if (d.Robot is null) throw new ToolException($"Project '{p.Name}' has no robot mechanics yet. Start them with robot_design action init and a kind ({string.Join(", ", RobotSpec.Kinds)}).");
        return (p, d, d.Robot);
    }

    /// <summary>Starts (or replaces) the mechanics from a preset for the kind.</summary>
    public async Task<int> InitAsync(string userId, string idOrName, string kind, CancellationToken ct = default)
    {
        var p = await hardware.GetAsync(userId, idOrName, ct);
        var d = HwDesign.Parse(p.DesignJson);
        d.Robot = RobotPresets.ForHardwareTemplate(p.Template) is { } t && t.Kind == kind ? t : RobotPresets.For(kind);
        if (d.Robot.Purpose is null && d.Description is { Length: > 0 } desc) d.Robot.Purpose = desc.Length > 200 ? desc[..200] : desc;
        return await hardware.ReplaceAsync(userId, p.Id, d, $"robot mechanics: {kind} preset", ct);
    }

    /// <summary>Applies a JSON merge patch to the spec as a new version (validated before saving).</summary>
    public async Task<(int Version, string Diff)> PatchAsync(string userId, string idOrName, JsonObject patch, string? note, CancellationToken ct = default)
    {
        var (p, d, spec) = await GetAsync(userId, idOrName, ct);
        var before = d.Clone();
        ResolveCatalog(patch);
        d.Robot = spec.Patch(patch);
        var diff = HwEdits.Diff(before, d);
        var v = await hardware.ReplaceAsync(userId, p.Id, d, note ?? "robot: " + diff.Replace("~ robot: ", ""), ct);
        return (v, diff);
    }

    public async Task<int> SaveAsync(string userId, Guid id, RobotSpec spec, string note, CancellationToken ct = default)
    {
        spec.Validate();
        var p = await hardware.GetAsync(userId, id.ToString(), ct);
        var d = HwDesign.Parse(p.DesignJson);
        d.Robot = spec;
        return await hardware.ReplaceAsync(userId, p.Id, d, note, ct);
    }

    /// <summary>Lets the model write {"drive":{"motor":"MG996R"}} or {"battery":"3S LiPo 2200mAh"}: catalogue names become full specs.</summary>
    public static void ResolveCatalog(JsonObject patch)
    {
        JsonNode? Motor(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var name)
            ? JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(RobotParts.Motor(name) ?? throw new ToolException($"No motor '{name}' in the catalogue. Motors: {string.Join("; ", RobotParts.Motors.Select(m => m.Name))}. Or give the full motor spec."), RobotSpec.Json))
            : n;
        if (patch["drive"] is JsonObject drive && drive["motor"] is JsonValue) drive["motor"] = Motor(drive["motor"]);
        if (patch["battery"] is JsonValue bv && bv.TryGetValue<string>(out var bname))
            patch["battery"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(RobotParts.Battery(bname) ?? throw new ToolException($"No battery '{bname}' in the catalogue. Batteries: {string.Join("; ", RobotParts.Batteries.Select(b => b.Name))}."), RobotSpec.Json));
        if (patch["arm"] is JsonObject arm && arm["links"] is JsonArray links)
            foreach (var l in links.OfType<JsonObject>()) if (l["joint"] is JsonValue) l["joint"] = Motor(l["joint"]);
        if (patch["legs"] is JsonObject legs && legs["servo"] is JsonValue) legs["servo"] = Motor(legs["servo"]);
    }

    public async Task<RobotAnalysis> AnalyzeAsync(string userId, string idOrName, CancellationToken ct = default)
    {
        var (_, d, spec) = await GetAsync(userId, idOrName, ct);
        return RobotPhysics.Analyze(spec, d);
    }

    /// <summary>Runs the scenarios, records each one in the project's test log (FR-RS10) and writes the report.</summary>
    public async Task<SimReport> SimulateAsync(string userId, string idOrName, IEnumerable<string>? scenarios, int monteCarlo, int seed, CancellationToken ct = default)
    {
        var (p, _, spec) = await GetAsync(userId, idOrName, ct);
        var report = await Task.Run(() => RobotSim.Run(spec, scenarios, monteCarlo, seed), ct);
        foreach (var run in report.Runs)
        {
            var rob = report.Robustness.TryGetValue(run.Scenario, out var x) && x.Total > 0 ? $"; robustness {x.Ok}/{x.Total}" : "";
            await hardware.AddTestLogAsync(userId, p.Id.ToString(), new HardwareTestLog
            {
                Kind = "simulation",
                Name = "Sim: " + (RobotSim.Scenarios.FirstOrDefault(s => s.Id == run.Scenario)?.Title ?? run.Scenario),
                Expected = "pass",
                Measured = Trunc(run.Outcome, 200),
                Pass = run.Success,
                Notes = Trunc(string.Join(", ", run.Metrics.Select(m => $"{m.Key} {m.Value:0.###}")) + rob, 2000),
            }, ct);
        }
        Write(p, "exports/robot/simulation-report.md", report.ToMarkdown());
        await audit.LogAsync(userId, "robot.simulate", new { p.Id, report.Summary }, ct);
        return report;
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>FR-RI4: applies a ranked suggestion (or the optimiser's best design) as a new version, then re-runs the physics and simulation.</summary>
    public async Task<ApplyResult> ApplyAsync(string userId, string idOrName, string suggestion, bool simulate = true, CancellationToken ct = default)
    {
        var (p, d, spec) = await GetAsync(userId, idOrName, ct);
        var before = RobotPhysics.Analyze(spec, d);
        RobotSpec after; string title;
        if (suggestion.StartsWith("optimise:", StringComparison.OrdinalIgnoreCase) || suggestion.StartsWith("optimize:", StringComparison.OrdinalIgnoreCase))
        {
            var r = await Task.Run(() => RobotImprove.Optimise(spec, suggestion[(suggestion.IndexOf(':') + 1)..], d), ct);
            if (r.Feasible == 0) throw new ToolException("The optimiser found no design that passes every check; nothing to apply.");
            if (r.Changes.Count == 0) throw new ToolException("The current design is already the optimiser's best; nothing to apply.");
            after = r.Best; title = $"optimised for {r.Goal}: {string.Join("; ", r.Changes)}";
        }
        else
        {
            var list = RobotImprove.Suggest(spec, d, 20);
            var s = list.FirstOrDefault(x => x.Id.Equals(suggestion, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolException($"No suggestion '{suggestion}' for the current version. Suggestions now: {(list.Count == 0 ? "none" : string.Join(", ", list.Select(x => x.Id)))}.");
            after = s.After; title = s.Title;
        }
        d.Robot = after;
        var version = await hardware.ReplaceAsync(userId, p.Id, d, "robot: " + title, ct);
        var afterA = RobotPhysics.Analyze(after, d);
        SimReport? sim = null;
        if (simulate && RobotSim.For(after).Any())
            sim = await Task.Run(() => RobotSim.Run(after, null, 0), ct);
        return new ApplyResult(version, title, RobotImprove.Compare(before, afterA), before.Failed, afterA.Failed, sim);
    }

    /// <summary>Compares the robot's key numbers between two saved versions (FR-RI4 "versions compared").</summary>
    public async Task<(IReadOnlyList<BeforeAfter> Table, string Diff)> CompareVersionsAsync(string userId, Guid id, int from, int to, CancellationToken ct = default)
    {
        var revs = await hardware.RevisionsAsync(userId, id, ct);
        var a = HwDesign.Parse((revs.FirstOrDefault(r => r.Version == from) ?? throw new ToolException($"No version {from}.")).DesignJson);
        var b = HwDesign.Parse((revs.FirstOrDefault(r => r.Version == to) ?? throw new ToolException($"No version {to}.")).DesignJson);
        if (a.Robot is null || b.Robot is null) throw new ToolException("Both versions need robot mechanics to compare.");
        return (RobotImprove.Compare(RobotPhysics.Analyze(a.Robot, a), RobotPhysics.Analyze(b.Robot, b)), HwEdits.Diff(a, b));
    }

    public static readonly string[] ExportKinds = ["urdf", "mjcf", "scad", "drawings", "charts", "bom", "assembly", "report", "all"];

    /// <summary>Writes simulation models, CAD, drawings, charts, BOM, assembly guide and the mechanics report into exports/robot/.</summary>
    public async Task<List<string>> ExportAsync(string userId, string idOrName, IReadOnlyCollection<string> kinds, CancellationToken ct = default)
    {
        var (p, d, s) = await GetAsync(userId, idOrName, ct);
        var unknown = kinds.Where(k => !ExportKinds.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0) throw new ToolException($"Unknown export(s) {string.Join(", ", unknown)}. Choose from {string.Join(", ", ExportKinds)}.");
        var all = kinds.Count == 0 || kinds.Contains("all", StringComparer.OrdinalIgnoreCase);
        bool Want(string k) => all || kinds.Contains(k, StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        void W(string rel, string content) => written.Add(Write(p, rel, content));
        var a = RobotPhysics.Analyze(s, d);
        if (Want("urdf")) W("exports/robot/robot.urdf", RobotExports.Urdf(s, p.Name));
        if (Want("mjcf")) W("exports/robot/robot.xml", RobotExports.Mjcf(s, p.Name));
        if (Want("scad")) W("exports/robot/robot.scad", RobotExports.OpenScad(s, p.Name));
        if (Want("drawings"))
        {
            W("exports/robot/drawings.svg", RobotDrawings.Views(s));
            W("exports/robot/exploded.svg", RobotDrawings.Exploded(s));
            if (s.HasArm) { W("exports/robot/arm-kinematics.svg", RobotDrawings.ArmDiagram(s.Arm!)); W("exports/robot/fbd-arm.svg", RobotDrawings.ArmFbd(s)); }
            if (s.IsWheeled) W("exports/robot/fbd-slope.svg", RobotDrawings.SlopeFbd(s));
        }
        if (Want("charts"))
        {
            if (RobotDrawings.TorqueSpeedChart(s) is { } c1) W("exports/robot/chart-torque-speed.svg", c1);
            if (RobotDrawings.RunTimeChart(s, a) is { } c2) W("exports/robot/chart-runtime.svg", c2);
            if (RobotDrawings.JointTorqueChart(s) is { } c3) W("exports/robot/chart-joint-torque.svg", c3);
            if (RobotDrawings.StabilityChart(s) is { } c4) W("exports/robot/chart-stability.svg", c4);
        }
        if (Want("bom"))
        {
            W("exports/robot/mech-bom.md", RobotExports.MechBomMarkdown(s));
            W("exports/robot/mech-bom.csv", DocCreateTool.ToCsv(RobotExports.MechBomRows(s)));
        }
        if (Want("assembly")) W("exports/robot/assembly.md", RobotExports.AssemblyGuide(s, p.Name));
        if (Want("report")) W("exports/robot/mechanics-report.md", Report(p, d, s, a));
        await audit.LogAsync(userId, "robot.export", new { p.Id, kinds = string.Join(",", kinds) }, ct);
        return written;
    }

    public static string Report(HardwareProject p, HwDesign d, RobotSpec s, RobotAnalysis a)
    {
        var sb = new StringBuilder($"# {p.Name} — mechanics (version {p.Version})\n\n{s.Purpose ?? d.Description}\n");
        sb.AppendLine("\n" + RobotConcepts.Explain(s, a, "expert"));
        sb.AppendLine("\n" + a.ToMarkdown());
        if (s.HasArm) sb.AppendLine("\n## DH parameters\n\n" + Kinematics.DhMarkdown(s.Arm!));
        sb.AppendLine("\n## Mechanical bill of materials\n\n" + RobotExports.MechBomMarkdown(s));
        var suggestions = RobotImprove.Suggest(s, d, 5);
        sb.AppendLine("\n" + RobotImprove.SuggestionsMarkdown(a, suggestions));
        sb.AppendLine("\n" + RobotImprove.SafetyMarkdown(RobotImprove.SafetyReview(s, a, d), RobotImprove.Fmea(s, a)));
        sb.AppendLine("\n" + RobotImprove.ChecklistMarkdown(s, a, d));
        return sb.ToString();
    }

    private string Write(HardwareProject p, string rel, string content)
    {
        var dir = Path.GetFullPath(hardware.FolderPath(p));
        var full = Path.GetFullPath(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new ToolException("Export path escapes the project folder.");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return $"{p.Folder}/{rel}";
    }
}
