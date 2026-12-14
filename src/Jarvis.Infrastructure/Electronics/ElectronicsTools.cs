using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Tools;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text;

namespace Jarvis.Infrastructure.Electronics;

// Section 9: the electronics tools for the assistant and agents.

internal static class HwInput
{
    public static IReadOnlyDictionary<string, string?> Dict(JsonNode? n)
    {
        return (n is JsonObject source) ? source.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString()) : new Dictionary<string, string?>();
    }
}

public sealed class ElecCalcTool(HardwareService hardware) : ITool
{
    public string Name => "elec_calc";

    public string Description => "Run an electronics or robotics calculation in exact code (never guess numbers). Shows formula, substituted values, result with units and the nearest standard part, states assumptions and asks for missing inputs. Values may carry units (\"4.7k\", \"100uF\", \"20mA\", \"65mm\"). Calculators: " + string.Join("; ", Calculators.All.Select((Calculator c) => c.Signature())) + ". Optionally save the result into a hardware project (saveTo).";

    public JsonObject InputSchema => S.Obj(new string[2] { "calculator", "inputs" }, ("calculator", S.Enum("Calculator id.", Calculators.All.Select((Calculator c) => c.Id).ToArray())), ("inputs", new JsonObject
    {
        ["type"] = "object",
        ["description"] = "Input name → value with unit, e.g. {\"vs\":\"5V\",\"if\":\"20mA\"}.",
        ["additionalProperties"] = new JsonObject { ["type"] = "string" }
    }), ("saveTo", S.Str("Hardware project to save the calculation into (optional).")), ("note", S.Str("Why this calculation matters for the design (optional).")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public RiskLevel AssessRisk(JsonObject input)
    {
        string? text = input.Str("saveTo");
        return (text != null && text.Length > 0) ? RiskLevel.Medium : RiskLevel.Low;
    }

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        string? text = input.Str("calculator");
        string? text2 = input.Str("saveTo");
        return Task.FromResult("Calculate " + text + ((text2 != null && text2.Length > 0) ? (" and save it to " + text2) : ""));
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        Calculator calc = Calculators.Get(input.Required("calculator")) ?? throw new ToolException("Unknown calculator. Use one of: " + string.Join(", ", Calculators.All.Select((Calculator c) => c.Id)) + ".");
        IReadOnlyDictionary<string, string?> inputs = HwInput.Dict(input["inputs"]);
        CalcResult r = calc.Evaluate(inputs);
        string md = r.ToMarkdown();
        string? project = default;
        int num;
        if (r.Ok)
        {
            project = input.Str("saveTo");
            num = ((project != null && project.Length > 0) ? 1 : 0);
        }
        else
        {
            num = 0;
        }
        if (num != 0)
        {
            int v = await hardware.SaveCalculationAsync(ctx.UserId, project!, r, inputs, input.Str("note"), ct);
            md += $"\nSaved to project {project} (version {v}).";
        }
        return (r.Errors.Count > 0) ? new ToolResult(Success: false, md, Untrusted: false, string.Join("; ", r.Errors)) : ToolResult.Ok(md);
    }
}

public sealed class ComponentInfoTool : ITool
{
    public string Name => "component_info";

    public string Description => "Look up electronic components and modules in the built-in knowledge base (pinout, ratings, how it works, typical uses, common mistakes, alternatives), or compare several side by side. Covers controllers (Arduino, ESP32, Pico, STM32, Raspberry Pi), motor drivers, sensors, radios, regulators, batteries, passives and semiconductors.";

    public JsonObject InputSchema => S.Obj(Array.Empty<string>(), ("query", S.Str("Part name or description, e.g. \"HC-SR04\" or \"motor driver\".")), ("compare", S.Array("Parts to compare side by side.", S.Str("part"))));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Look up " + (input.Str("query") ?? string.Join(", ", BrowserTaskTool.Strings(input["compare"]))));
    }

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        List<string> list = BrowserTaskTool.Strings(input["compare"]);
        if (list.Count >= 2)
        {
            List<ComponentInfo> parts = list.Select((string c) => ComponentLibrary.Get(c) ?? ComponentLibrary.Search(c, 1).FirstOrDefault() ?? throw new ToolException("'" + c + "' is not in the knowledge base.")).ToList();
            return Task.FromResult(ToolResult.Ok($"## Comparison\n\n{ComponentLibrary.Compare(parts)}\n\n_{"Verify every value against the component datasheets before building (FR-ESF3)."}_"));
        }
        string text = input.Str("query") ?? list.FirstOrDefault() ?? throw new ToolException("Give a query or parts to compare.");
        IReadOnlyList<ComponentInfo> readOnlyList = ComponentLibrary.Search(text, 4);
        if (readOnlyList.Count == 0)
        {
            return Task.FromResult(ToolResult.Ok("'" + text + "' is not in the built-in knowledge base. Use web_search or datasheet_read for it."));
        }
        StringBuilder stringBuilder = new StringBuilder(readOnlyList[0].ToMarkdown());
        if (readOnlyList.Count > 1)
        {
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(16, 1, stringBuilder2);
            handler.AppendLiteral("\nAlso matching: ");
            handler.AppendFormatted(string.Join(", ", from f in readOnlyList.Skip(1)
                select f.Name + " (`" + f.Key + "`)"));
            stringBuilder2.AppendLine(ref handler);
        }
        return Task.FromResult(ToolResult.Ok(stringBuilder.ToString()));
    }
}

public sealed class DatasheetReadTool(WorkspaceGuard guard) : ITool
{
    public string Name => "datasheet_read";

    public string Description => "Read a PDF datasheet from the workspace: pinout, absolute maximum ratings, operating conditions, electrical characteristics and application circuits, with page numbers, plus the pages most relevant to a question.";

    public JsonObject InputSchema => S.Obj(new string[1] { "path" }, ("path", S.Str("PDF path in the workspace.")), ("question", S.Str("What you want to know (optional).")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Read datasheet " + input.Required("path"));
    }

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        string text = guard.Resolve(input.Required("path"));
        if (!File.Exists(text) || !text.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException(input.Required("path") + " is not a PDF in the workspace.");
        }
        return Task.FromResult(ToolResult.Ok(DatasheetReader.Read(text, input.Str("question")), untrusted: true));
    }
}

public sealed class HwProjectCreateTool(HardwareService hardware) : ITool
{
    public string Name => "hw_project_create";

    public string Description => "Create a hardware/robot project (design workspace with parts, nets, pin map, power, BOM, test log and firmware). Start empty or from a template: " + string.Join("; ", HwTemplates.All.Select((HwTemplates.Template t) => t.Id + " (" + t.Summary + ")")) + ".";

    public JsonObject InputSchema => S.Obj(new string[1] { "name" }, ("name", S.Str("Project name.")), ("template", S.Enum("Template (optional).", HwTemplates.All.Select((HwTemplates.Template t) => t.Id).ToArray())), ("description", S.Str("What it should do.")));

    public RiskLevel Risk => RiskLevel.Medium;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        string text = input.Required("name");
        string? text2 = input.Str("template");
        return Task.FromResult("Create hardware project \"" + text + "\"" + ((text2 != null && text2.Length > 0) ? (" from template " + text2) : ""));
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        HardwareProject p = await hardware.CreateAsync(ctx.UserId, input.Required("name"), input.Str("template"), input.Str("description"), ct);
        HwDesign d = HwDesign.Parse(p.DesignJson);
        ReviewResult review = DesignReview.Run(d);
        return ToolResult.Ok($"Created project \"{p.Name}\" in workspace/{p.Folder} ({d.Parts.Count} parts, review: {review.Errors} errors, {review.Warnings} warnings).\n\n{HwProjectShowTool.Summary(d)}");
    }
}

public sealed class HwProjectShowTool(HardwareService hardware) : ITool
{
    public string Name => "hw_project_show";

    public string Description => "Show a hardware project: summary, design (JSON), pins (pin map), bom, wiring, power (budget), review (design-rule check), testplan, buildguide, calcs, log (test log), revisions, diff (from/to versions), report. Without a project: list projects.";

    public JsonObject InputSchema => S.Obj(Array.Empty<string>(), ("project", S.Str("Project name or id.")), ("view", S.Enum("What to show (default summary).", "summary", "design", "pins", "bom", "wiring", "power", "review", "testplan", "buildguide", "calcs", "log", "revisions", "diff", "report")), ("from", S.Int("diff: older version.")), ("to", S.Int("diff: newer version (default current).")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Show " + (input.Str("view") ?? "summary") + " of " + (input.Str("project") ?? "all projects"));
    }

    public static string Summary(HwDesign d)
    {
        StringBuilder stringBuilder = new StringBuilder($"## {d.Name}\n{d.Description}\n\nController: {d.BoardInfo?.Name ?? "none"} · {d.Parts.Count} parts · {d.Nets.Count} nets · {d.Pins.Count} pins mapped\n");
        if (d.Requirements.Count > 0)
        {
            stringBuilder.AppendLine("\nRequirements: " + string.Join("; ", d.Requirements));
        }
        stringBuilder.AppendLine("\n| Ref | Part | Value | Rail |\n|---|---|---|---|");
        foreach (HwPart part in d.Parts)
        {
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(13, 4, stringBuilder2);
            handler.AppendLiteral("| ");
            handler.AppendFormatted(part.Ref);
            handler.AppendLiteral(" | ");
            handler.AppendFormatted(part.DisplayName);
            handler.AppendLiteral(" | ");
            handler.AppendFormatted(part.Value);
            handler.AppendLiteral(" | ");
            handler.AppendFormatted(part.Rail);
            handler.AppendLiteral(" |");
            stringBuilder2.AppendLine(ref handler);
        }
        if (d.Power.Count > 0)
        {
            stringBuilder.AppendLine("\nPower: " + string.Join("; ", d.Power.Select((HwPower p) =>
            {
                DefaultInterpolatedStringHandler defaultInterpolatedStringHandler = new DefaultInterpolatedStringHandler(4, 5);
                defaultInterpolatedStringHandler.AppendFormatted(p.Name);
                defaultInterpolatedStringHandler.AppendLiteral(" ");
                defaultInterpolatedStringHandler.AppendFormatted(p.Voltage);
                defaultInterpolatedStringHandler.AppendLiteral(" V ");
                defaultInterpolatedStringHandler.AppendFormatted(p.Kind);
                defaultInterpolatedStringHandler.AppendFormatted((p.From == null) ? "" : (" from " + p.From));
                double? maxCurrentA = p.MaxCurrentA;
                string value;
                if (maxCurrentA.HasValue)
                {
                    double valueOrDefault = maxCurrentA.GetValueOrDefault();
                    value = $" max {valueOrDefault} A";
                }
                else
                {
                    value = "";
                }
                defaultInterpolatedStringHandler.AppendFormatted(value);
                return defaultInterpolatedStringHandler.ToStringAndClear();
            })));
        }
        stringBuilder.AppendLine("\nNets: " + string.Join("; ", d.Nets.Select((HwNet n) => n.Name + ": " + string.Join(" ", n.Nodes))));
        return stringBuilder.ToString();
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        string? project = input.Str("project");
        if (project == null || project.Length <= 0)
        {
            List<HwProjectSummary> list = await hardware.ListAsync(ctx.UserId, ct);
            return ToolResult.Ok((list.Count == 0) ? "No hardware projects yet." : string.Join("\n", list.Select((HwProjectSummary p) => $"- {p.Name} ({p.Board ?? "no controller"}, {p.Parts} parts, v{p.Version})")));
        }
        HardwareProject proj = await hardware.GetAsync(ctx.UserId, project, ct);
        HwDesign d = HwDesign.Parse(proj.DesignJson);
        string text = input.Str("view") ?? "summary";
        if (1 == 0)
        {
        }
        string text2;
        string text3;
        switch (text)
        {
        case "design":
            text2 = "```json\n" + d.ToJson() + "\n```";
            break;
        case "pins":
            text2 = HwExports.PinMapMarkdown(d);
            break;
        case "bom":
            text2 = HwExports.BomMarkdown(d);
            break;
        case "wiring":
            text2 = HwExports.WiringMarkdown(d);
            break;
        case "power":
        case "review":
            text2 = DesignReview.Run(d).ToMarkdown();
            break;
        case "testplan":
            text2 = TestPlan.Markdown(d);
            break;
        case "buildguide":
            text2 = HardwareService.BuildGuide(d);
            break;
        case "calcs":
            text2 = ((d.Calculations.Count == 0) ? "No saved calculations." : string.Join("\n", d.Calculations.Select((HwCalc c) => "- " + c.Calculator + ": " + string.Join(", ", c.Results.Select((KeyValuePair<string, double> r) => r.Key + " = " + Eng.N(r.Value))))));
            break;
        case "log":
        {
            string l = string.Join("\n", (await hardware.TestLogAsync(ctx.UserId, proj.Id, ct)).Select((HardwareTestLog t) => $"- {t.CreatedAt.ToLocalTime():MM-dd HH:mm} {t.Kind} {t.Name}: {t.Measured} {((!t.Pass.HasValue) ? "" : (t.Pass.Value ? "PASS" : "FAIL"))} {t.Notes}"));
            if (l != null)
            {
                int length = l.Length;
                if (length > 0)
                {
                    text3 = l;
                    goto IL_0630;
                }
            }
            text3 = "The test log is empty.";
            goto IL_0630;
        }
        case "revisions":
            text2 = string.Join("\n", (await hardware.RevisionsAsync(ctx.UserId, proj.Id, ct)).Select((HardwareRevision r) => $"- v{r.Version} {r.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}: {r.Note}"));
            break;
        case "diff":
            text2 = await hardware.DiffAsync(ctx.UserId, proj.Id, input.Int("from", Math.Max(1, proj.Version - 1), 1), input.Int("to", proj.Version, 1), ct);
            break;
        case "report":
            text2 = await hardware.ReportAsync(ctx.UserId, proj, d, ct);
            break;
        default:
            {
                text2 = Summary(d);
                break;
            }
            IL_0630:
            text2 = text3;
            break;
        }
        if (1 == 0)
        {
        }
        string text4 = text2;
        return ToolResult.Ok(ToolInput.Truncate(text4, 40000));
    }
}

public sealed class HwEditTool(HardwareService hardware) : ITool
{
    public string Name => "hw_edit";

    public string Description => "Change a hardware project's design (parts, connections, pin map, power) with a list of operations. Every edit is saved as a new version and re-checked by the design rules; the BOM, diagrams, wiring and firmware all follow automatically. Use component_info keys as part names. Nodes are REF.PIN. Operations (JSON array): {\"op\":\"add_part\",\"part\":\"electrolytic-capacitor\",\"value\":\"100uF 16V\",\"ref\":\"C5\"?,\"rail\":\"VMOT\"?,\"connect\":{\"+\":\"VMOT\",\"-\":\"GND\"}?} · {\"op\":\"remove_part\",\"ref\":\"R3\"} · {\"op\":\"update_part\",\"ref\":\"R1\",\"set\":{\"value\":\"220\"}} · {\"op\":\"connect\",\"net\":\"SDA\",\"nodes\":[\"U1.GPIO21\",\"U3.SDA\"]} · {\"op\":\"disconnect\",\"node\":\"U3.SDA\"} · {\"op\":\"rename_net\",\"from\":\"N1\",\"to\":\"ECHO_5V\"} · {\"op\":\"assign_pin\",\"pin\":\"GPIO25\",\"function\":\"Left motor PWM\",\"mode\":\"pwm\",\"net\":\"PWMA\",\"part\":\"U2\",\"symbol\":\"PIN_PWMA\"} · {\"op\":\"unassign_pin\",\"pin\":\"GPIO25\"} · {\"op\":\"set_power\",\"name\":\"VMOT\",\"voltage\":7.4,\"kind\":\"battery\",\"capacityAh\":1.0,\"chemistry\":\"lipo\",\"cells\":2,\"maxCurrentA\":20} · {\"op\":\"remove_power\",\"name\":\"5V\"} · {\"op\":\"set\",\"field\":\"description|name|notes|board\",\"value\":\"…\"} · {\"op\":\"add_requirement\",\"text\":\"…\"}";

    public JsonObject InputSchema => S.Obj(new string[2] { "project", "ops" }, ("project", S.Str("Project name or id.")), ("ops", new JsonObject
    {
        ["type"] = "array",
        ["description"] = "Operations, applied in order.",
        ["items"] = new JsonObject { ["type"] = "object" }
    }), ("note", S.Str("Why (saved with the version).")));

    public RiskLevel Risk => RiskLevel.Medium;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public async Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        HwDesign d = await hardware.DesignAsync(ctx.UserId, input.Required("project"), ct);
        try
        {
            HwDesign after;
            List<string> summary;
            (after, summary) = HwEdits.Apply(d, (input["ops"] as JsonArray) ?? throw new ToolException("ops must be an array."));
            return $"Edit {input.Required("project")}:\n- {string.Join("\n- ", summary)}\n\nChanges:\n{HwEdits.Diff(d, after)}";
        }
        catch (ToolException ex)
        {
            ToolException ex2 = ex;
            return "Edit " + input.Required("project") + " — this would fail: " + ex2.Message;
        }
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        HwEditResult r = await hardware.EditAsync(ctx.UserId, input.Required("project"), (input["ops"] as JsonArray) ?? throw new ToolException("ops must be an array."), input.Str("note"), ct);
        string md = $"Saved version {r.Version}.\n- {string.Join("\n- ", r.Summary)}\n\nReview: {r.Errors} errors, {r.Warnings} warnings." + ((r.NewErrors.Count > 0) ? ("\n\n**New problems from this change:**\n- " + string.Join("\n- ", r.NewErrors)) : "");
        return ToolResult.Ok(md);
    }
}

public sealed class HwExportTool(HardwareService hardware) : ITool
{
    public string Name => "hw_export";

    public string Description => "Write a hardware project's files into its workspace folder: schematic (SVG), pinout (SVG), block (Mermaid), wiring (MD/CSV), bom (CSV/XLSX), kicad (netlist), spice (.cir), wokwi (diagram.json), testplan, report (Markdown + DOCX), or all.";

    public JsonObject InputSchema
    {
        get
        {
            string[] required = new string[1] { "project" };
            (string, JsonObject)[] array = new (string, JsonObject)[2]
            {
                ("project", S.Str("Project name or id.")),
                default
            };
            string[] exportKinds = HardwareService.ExportKinds;
            int num = 0;
            string[] array2 = new string[1 + exportKinds.Length];
            ReadOnlySpan<string> readOnlySpan = new ReadOnlySpan<string>(exportKinds);
            readOnlySpan.CopyTo(new Span<string>(array2).Slice(num, readOnlySpan.Length));
            num += readOnlySpan.Length;
            array2[num] = "all";
            array[1] = ("formats", S.Array("Formats (default all).", S.Enum("format", array2)));
            return S.Obj(required, array);
        }
    }

    public RiskLevel Risk => RiskLevel.Medium;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult($"Write {((input["formats"] is JsonArray { Count: >0 } jsonArray) ? string.Join(", ", jsonArray) : "all exports")} for {input.Required("project")} into its workspace folder");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return ToolResult.Ok("Wrote:\n" + string.Join("\n", (await hardware.ExportAsync(ctx.UserId, input.Required("project"), BrowserTaskTool.Strings(input["formats"]), ct)).Select((string f) => "- workspace/" + f)));
    }
}

public sealed class HwTestLogTool(HardwareService hardware) : ITool
{
    public string Name => "hw_test_log";

    public string Description => "Record measurements, test results, photos (workspace paths) and fixes in a hardware project's test log (date, measured value, pass/fail, notes).";

    public JsonObject InputSchema => S.Obj(new string[2] { "project", "entries" }, ("project", S.Str("Project name or id.")), ("entries", new JsonObject
    {
        ["type"] = "array",
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["kind"] = S.Enum("measurement, test, fix, photo or note", "measurement", "test", "fix", "photo", "note"),
                ["name"] = S.Str("What was tested (e.g. TP1 5V rail)."),
                ["expected"] = S.Str("Expected value."),
                ["measured"] = S.Str("Measured value."),
                ["pass"] = S.Bool("Pass?"),
                ["notes"] = S.Str("Notes."),
                ["photo"] = S.Str("Photo path in the workspace.")
            }
        }
    }));

    public RiskLevel Risk => RiskLevel.Medium;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult($"Add {(input["entries"] as JsonArray)?.Count ?? 0} test-log entries to {input.Required("project")}");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        int n = 0;
        foreach (JsonNode? e in (input["entries"] as JsonArray) ?? new JsonArray())
        {
            if (e is JsonObject o)
            {
                await hardware.AddTestLogAsync(ctx.UserId, input.Required("project"), new HardwareTestLog
                {
                    Kind = (o.Str("kind") ?? "measurement"),
                    Name = o.Required("name"),
                    Expected = o.Str("expected"),
                    Measured = o.Str("measured"),
                    Pass = ((o["pass"] == null) ? ((bool?)null) : new bool?(o.Bool("pass"))),
                    Notes = o.Str("notes"),
                    PhotoPath = o.Str("photo")
                }, ct);
                n++;
            }
        }
        return ToolResult.Ok($"Recorded {n} entr{((n == 1) ? "y" : "ies")}.");
    }
}

public sealed class FwGenerateTool(FirmwareService firmware) : ITool
{
    public string Name => "fw_generate";

    public string Description => "Generate the PlatformIO firmware project from a hardware project's pin map: include/pins.h, src/selftest.cpp (module self-tests), platformio.ini, Wokwi files, and a starter src/main.cpp (non-blocking state machine, watchdog, fail-safe stop, low-battery cut-off) if it does not exist yet. Extend main.cpp with code_job.";

    public JsonObject InputSchema => S.Obj(new string[1] { "project" }, ("project", S.Str("Project name or id.")), ("overwriteMain", S.Bool("Replace an existing main.cpp (default false).")));

    public RiskLevel Risk => RiskLevel.Medium;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public RiskLevel AssessRisk(JsonObject input)
    {
        return (!input.Bool("overwriteMain")) ? RiskLevel.Medium : RiskLevel.High;
    }

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Generate firmware files for " + input.Required("project") + (input.Bool("overwriteMain") ? " (REPLACES main.cpp)" : " (keeps an existing main.cpp)"));
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return ToolResult.Ok("Wrote:\n" + string.Join("\n", (await firmware.GenerateAsync(ctx.UserId, input.Required("project"), input.Bool("overwriteMain"), ct)).Select((string f) => "- workspace/" + f)) + "\n\nBuild with fw_build; upload the self-test with fw_upload (selftest: true) or run hil_test.");
    }
}

public sealed class FwBuildTool(FirmwareService firmware) : ITool
{
    public string Name => "fw_build";

    public string Description => "Compile a hardware project's firmware with PlatformIO and report flash/RAM usage and compile errors.";

    public JsonObject InputSchema => S.Obj(new string[1] { "project" }, ("project", S.Str("Project name or id.")), ("selftest", S.Bool("Build the self-test instead of main.cpp.")));

    public RiskLevel Risk => RiskLevel.Medium;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("pio run for " + input.Required("project") + (input.Bool("selftest") ? " (self-test)" : ""));
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        BuildResult r = await firmware.BuildAsync(ctx.UserId, input.Required("project"), input.Bool("selftest"), ct);
        string md = (r.Ok ? ("Build OK (" + r.Env + "). " + r.Usage) : $"Build FAILED ({r.Env}).\n\nErrors:\n{string.Join("\n", r.Errors)}\n\n```\n{r.OutputTail}\n```");
        return r.Ok ? ToolResult.Ok(md) : new ToolResult(Success: false, md, Untrusted: false, "compile failed");
    }
}

public sealed class FwUploadTool(FirmwareService firmware) : ITool
{
    public string Name => "fw_upload";

    public string Description => "Build and upload firmware to the board over USB (PlatformIO). Motors may move after upload: lift wheels off the ground first.";

    public JsonObject InputSchema => S.Obj(new string[1] { "project" }, ("project", S.Str("Project name or id.")), ("selftest", S.Bool("Upload the self-test.")), ("port", S.Str("Serial port, e.g. COM5 or /dev/ttyUSB0 (default: auto).")));

    public RiskLevel Risk => RiskLevel.High;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult($"Upload {(input.Bool("selftest") ? "the SELF-TEST" : "the main firmware")} of {input.Required("project")} to the board on {input.Str("port") ?? "the auto-detected port"}.\n⚠ Motors may start: wheels off the ground, battery with a fuse.");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        BuildResult r = await firmware.UploadAsync(ctx.UserId, input.Required("project"), input.Bool("selftest"), input.Str("port"), ct);
        string md = (r.Ok ? ("Uploaded (" + r.Env + "). " + r.Usage) : $"Upload FAILED ({r.Env}).\n{string.Join("\n", r.Errors)}\n```\n{r.OutputTail}\n```\n{string.Join("\n", from x in SerialDiagnostics.Explain(r.OutputTail)
            select "- " + x.Meaning + " Fix: " + x.Fix)}");
        return r.Ok ? ToolResult.Ok(md) : new ToolResult(Success: false, md, Untrusted: false, "upload failed");
    }
}

public sealed class SerialReadTool(FirmwareService firmware) : ITool
{
    public string Name => "serial_read";

    public string Description => "Read the board's serial output for a few seconds (serial monitor), optionally resetting it first, and explain known error messages. Without a port: list ports.";

    public JsonObject InputSchema => S.Obj(Array.Empty<string>(), ("port", S.Str("COM5, /dev/ttyUSB0…")), ("baud", S.Int("Baud rate (default 115200).")), ("seconds", S.Int("How long to listen (default 10, max 120).")), ("until", S.Str("Stop when this text appears.")), ("reset", S.Bool("Reset the board first.")), ("project", S.Str("Project (for the board's reset method).")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult($"Listen on {input.Str("port") ?? "(list ports)"} for {input.Int("seconds", 10)} s");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        string? port = input.Str("port");
        if (port == null || port.Length <= 0)
        {
            IReadOnlyList<string> ports = firmware.Ports();
            return ToolResult.Ok((ports != null && ports.Count > 0) ? ("Serial ports: " + string.Join(", ", ports)) : "No serial ports found. Plug the board in with a data USB cable and install its USB driver (CH340/CP210x).");
        }
        string text = await firmware.ReadSerialAsync(port, input.Int("baud", 115200, 300, 2000000), input.Int("seconds", 10, 1, 120), input.Str("until"), input.Bool("reset"), null, ct);
        List<(string Line, string Meaning, string Fix)> explained = SerialDiagnostics.Explain(text);
        string md = "```\n" + ToolInput.Truncate(text, 12000) + "\n```" + ((explained.Count > 0) ? ("\n\n**What it means:**\n" + string.Join("\n", explained.Select(((string Line, string Meaning, string Fix) e) => $"- `{e.Line}` — {e.Meaning} Fix: {e.Fix}"))) : "");
        return ToolResult.Ok(md, untrusted: true);
    }
}

public sealed class SerialExplainTool : ITool
{
    public string Name => "serial_explain";

    public string Description => "Explain serial-monitor output, reset reasons, panic messages and upload errors (ESP32, ESP8266, AVR) with the likely fix.";

    public JsonObject InputSchema => S.Obj(new string[1] { "log" }, ("log", S.Str("Pasted serial or build output.")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Explain the serial log");
    }

    public Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        List<(string, string, string)> list = SerialDiagnostics.Explain(input.Required("log"));
        return Task.FromResult(ToolResult.Ok((list.Count == 0) ? "No known error patterns found; describe the symptom to troubleshoot." : string.Join("\n", list.Select(((string Line, string Meaning, string Fix) f) => $"- `{f.Line}`\n  {f.Meaning}\n  Fix: {f.Fix}"))));
    }
}

public sealed class HilTestTool(FirmwareService firmware) : ITool
{
    public string Name => "hil_test";

    public string Description => "Hardware-in-the-loop test: generate and upload the self-test firmware, read its results over serial, and record each module's PASS/FAIL/MANUAL in the project's test log.";

    public JsonObject InputSchema => S.Obj(new string[2] { "project", "port" }, ("project", S.Str("Project name or id.")), ("port", S.Str("Serial port of the board.")));

    public RiskLevel Risk => RiskLevel.High;

    public bool IsReadOnly => false;

    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult($"Upload the self-test to {input.Required("port")} and run it for {input.Required("project")}.\n⚠ Motors will spin briefly: wheels off the ground.");
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        HilResult r = await firmware.HilAsync(ctx.UserId, input.Required("project"), input.Required("port"), ct);
        if (!r.Upload.Ok)
        {
            return new ToolResult(Success: false, $"Upload failed:\n{string.Join("\n", r.Upload.Errors)}\n```\n{r.Upload.OutputTail}\n```", Untrusted: false, "upload failed");
        }
        StringBuilder sb = new StringBuilder("## Self-test: " + (r.Ok ? "PASS" : "needs attention") + "\n\n| Test | Result | Detail |\n|---|---|---|\n");
        foreach (Firmware.TestLine l in r.Lines)
        {
            StringBuilder stringBuilder = sb;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(10, 3, stringBuilder);
            handler.AppendLiteral("| ");
            handler.AppendFormatted(l.Name);
            handler.AppendLiteral(" | ");
            handler.AppendFormatted(l.Status);
            handler.AppendLiteral(" | ");
            handler.AppendFormatted(l.Detail.Replace("|", "\\|"));
            handler.AppendLiteral(" |");
            stringBuilder.AppendLine(ref handler);
        }
        if (!r.Completed)
        {
            sb.AppendLine("\n⚠ The self-test did not finish (no SELFTEST DONE line): the board may have reset or hung — see the serial log.");
        }
        List<(string Line, string Meaning, string Fix)> explained = SerialDiagnostics.Explain(r.Serial);
        if (explained.Count > 0)
        {
            sb.AppendLine("\n" + string.Join("\n", explained.Select(((string Line, string Meaning, string Fix) e) => "- " + e.Meaning + " Fix: " + e.Fix)));
        }
        sb.AppendLine("\nResults were added to the project's test log. MANUAL lines need you to confirm what you saw.");
        return new ToolResult(r.Ok, sb.ToString(), Untrusted: true, r.Ok ? null : "some tests failed");
    }
}

public sealed class TroubleshootTool(HardwareService hardware) : ITool
{
    public string Name => "troubleshoot";

    public string Description => "Guided fault finding: rank likely causes for a hardware symptom (\"ESP32 resets when the motors start\"), using the project's design when given, and say which measurement to take next.";

    public JsonObject InputSchema => S.Obj(new string[1] { "symptom" }, ("symptom", S.Str("What happens, including any measurements so far.")), ("project", S.Str("Hardware project (optional).")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Troubleshoot: " + input.Str("symptom"));
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        string? p = input.Str("project");
        HwDesign? hwDesign = ((p == null || p.Length <= 0) ? null : (await hardware.DesignAsync(ctx.UserId, p, ct)));
        HwDesign? d = hwDesign;
        string symptom = input.Required("symptom");
        string md = Faults.Markdown(symptom, Faults.Rank(symptom, d));
        ReviewResult? review = default;
        int num;
        if (d != null)
        {
            review = DesignReview.Run(d);
            num = (((object)review != null && review.Errors > 0) ? 1 : 0);
        }
        else
        {
            num = 0;
        }
        if (num != 0)
        {
            md = md + "\n\n**The design check also found:**\n" + string.Join("\n", from f in review.Findings
                where f.Severity == Severity.Error
                select "- " + f.Message + " — " + f.Fix);
        }
        return ToolResult.Ok(md);
    }
}

public sealed class SpiceSimTool(SpiceRunner spice, HardwareService hardware) : ITool
{
    public string Name => "spice_sim";

    public string Description => "Simulate a circuit with ngspice (DC operating point by default; .tran/.ac lines allowed in a netlist), from a hardware project or a SPICE netlist, and compare node voltages with the calculated test-point values (flags > 5% differences). Falls back to the built-in DC solver without ngspice.";

    public JsonObject InputSchema => S.Obj(Array.Empty<string>(), ("project", S.Str("Hardware project.")), ("netlist", S.Str("SPICE netlist (instead of a project).")));

    public RiskLevel Risk => RiskLevel.Low;

    public bool IsReadOnly => true;

    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        return Task.FromResult("Simulate " + (input.Str("project") ?? "the netlist"));
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        HwDesign? d = null;
        List<string> notes = new List<string>();
        string? p = input.Str("project");
        string netlist;
        if (p != null && p.Length > 0)
        {
            d = await hardware.DesignAsync(ctx.UserId, p, ct);
            (string, List<string>) tuple = HwExports.SpiceNetlist(d);
            string n = tuple.Item1;
            List<string> skipped = tuple.Item2;
            netlist = n;
            if (skipped.Count > 0)
            {
                notes.Add("Not simulated (no SPICE model): " + string.Join(", ", skipped) + ".");
            }
        }
        else
        {
            netlist = input.Str("netlist") ?? throw new ToolException("Give a project or a netlist.");
        }
        SpiceRunner.SimResult r = await spice.RunAsync(netlist, ct);
        StringBuilder sb = new StringBuilder("## Simulation (" + r.Engine + ")\n\n| Node | Voltage |\n|---|---|\n");
        foreach (var (k, v) in r.Values.OrderBy((KeyValuePair<string, double> keyValuePair2) => keyValuePair2.Key))
        {
            StringBuilder stringBuilder = sb;
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(7, 2, stringBuilder);
            handler.AppendLiteral("| ");
            handler.AppendFormatted(k);
            handler.AppendLiteral(" | ");
            handler.AppendFormatted(Eng.Format(v, "V"));
            handler.AppendLiteral(" |");
            stringBuilder2.AppendLine(ref handler);
        }
        if (d != null)
        {
            List<(string Net, double Volts)> expected = TestPlan.DividerVoltages(d);
            if (expected.Count > 0)
            {
                sb.AppendLine("\n**Simulated vs calculated:**\n\n| Net | Calculated | Simulated | Difference |\n|---|---|---|---|");
                foreach (var item in expected)
                {
                    string net = item.Net;
                    double v2 = item.Volts;
                    string? key = r.Values.Keys.FirstOrDefault((string text2) => text2.Equals(net, StringComparison.OrdinalIgnoreCase) || text2.Equals(net.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase));
                    double? sim = ((key == null) ? ((double?)null) : new double?(r.Values[key]));
                    double? num2;
                    if (sim.HasValue)
                    {
                        double s = sim.GetValueOrDefault();
                        if (v2 != 0.0)
                        {
                            num2 = (s - v2) / v2 * 100.0;
                            goto IL_04cd;
                        }
                    }
                    num2 = null;
                    goto IL_04cd;
                    IL_04cd:
                    double? diff = num2;
                    StringBuilder stringBuilder = sb;
                    StringBuilder stringBuilder3 = stringBuilder;
                    StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(13, 4, stringBuilder);
                    handler.AppendLiteral("| ");
                    handler.AppendFormatted(net);
                    handler.AppendLiteral(" | ");
                    handler.AppendFormatted(Eng.Format(v2, "V"));
                    handler.AppendLiteral(" | ");
                    string value;
                    if (sim.HasValue)
                    {
                        double sv = sim.GetValueOrDefault();
                        value = Eng.Format(sv, "V");
                    }
                    else
                    {
                        value = "—";
                    }
                    handler.AppendFormatted(value);
                    handler.AppendLiteral(" | ");
                    string value2;
                    if (diff.HasValue)
                    {
                        double df = diff.GetValueOrDefault();
                        value2 = $"{df:+0.0;-0.0}%{((Math.Abs(df) > 5.0) ? " ⚠" : "")}";
                    }
                    else
                    {
                        value2 = "—";
                    }
                    handler.AppendFormatted(value2);
                    handler.AppendLiteral(" |");
                    stringBuilder3.AppendLine(ref handler);
                }
            }
        }
        foreach (string n2 in notes.Concat(r.Notes))
        {
            StringBuilder stringBuilder = sb;
            StringBuilder stringBuilder4 = stringBuilder;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(1, 1, stringBuilder);
            handler.AppendLiteral("\n");
            handler.AppendFormatted(n2);
            stringBuilder4.AppendLine(ref handler);
        }
        return ToolResult.Ok(sb.ToString());
    }
}
