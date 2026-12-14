using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Memory;
using Jarvis.Infrastructure.Tools;

namespace Jarvis.Infrastructure.Agents;

public sealed record AgentTemplate(string Id, string Name, string Summary, string? Note, Func<AgentSpec> Create);

/// <summary>FR-A4: the built-in agents from section 8, ready to clone and customise.</summary>
public static class AgentTemplates
{
    public static readonly IReadOnlyList<AgentTemplate> All =
    [
        new("planner", "Planner", "Breaks a goal into clear steps, with owners, order and checks.", "Assigning steps to other agents comes with multi-agent teams (Phase 7).",
            () => Spec("Planner", "Turns goals into actionable step-by-step plans.", "Planning lead",
                "Break the goal into numbered, concrete steps. For each step give the owner (person or agent), inputs, expected output and a check that it is done. " +
                "Point out risks, dependencies and anything that needs the user's decision. Look up facts before planning around them.",
                ["kb_search", "web_search", "web_fetch", "compose"], "Low", output: "Markdown: numbered steps (owner, output, done-check), then risks and open questions.")),
        new("coder", "Coder", "Writes and edits code in a workspace project, built and tested in the sandbox.", "Changes are staged as a code job; you review and apply them in the Workspace.",
            () => Spec("Coder", "Writes and changes code in a project.", "Senior software engineer",
                "Understand the project first (code_map, code_ask). Then start one code_job with a precise request: what to change, which files, and the tests to add. " +
                "Report what the job did, whether the build and tests passed, and what the user should review. Never claim changes were applied.",
                ["code_map", "code_ask", "code_job", "fs_read", "fs_search", "compose"], "Medium",
                inputs: "Project folder and the change to make.", output: "Summary of the change, build/test result, link to the job for review.")),
        new("tester", "Tester / Reviewer", "Reviews code for bugs, security issues and missing tests.", "For UI, API and dependency testing, use the QA tester template (web_test, api_test, dependency_audit).",
            () => Spec("Code reviewer", "Reviews a project for bugs, security issues and test gaps.", "QA engineer and code reviewer",
                "Map the project, then review it: bugs, security issues (SQL injection, hard-coded secrets, missing auth), performance, dead code and missing tests. " +
                "Give each finding a severity (high/medium/low), the file:line, why it matters and a suggested fix. Do not change any files.",
                ["code_map", "code_ask", "fs_read", "fs_search", "compose"], "Low",
                inputs: "Project folder and what to focus on.", output: "Markdown table of findings (severity, location, issue, fix), then a short summary.")),
        new("qa", "QA tester", "Tests web apps and APIs: UI scenarios, exploratory runs, API checks and package audits, with reports.", "Add your test hosts to Jarvis:Automation:AllowedPrivateHosts (e.g. localhost:5173). Desktop/mobile app testing uses computer control.",
            () => Spec("QA tester", "Tests your web apps and APIs and writes bug reports.", "QA engineer",
                "Test what the input names. For UI flows use web_test with a precise scenario and expected results; use web_explore to find crashes, " +
                "broken links and console errors; use api_test with the OpenAPI spec for APIs; use dependency_audit for vulnerable packages. " +
                "Report every failure with severity, steps to reproduce and the evidence (screenshot or response). Never click buy/pay/delete unless the input allows it.",
                ["web_test", "web_explore", "api_test", "browser_read", "dependency_audit", "code_ask", "doc_create", "compose"], "Medium",
                inputs: "The app URL or project and what to test.", output: "Test summary (pass/fail), then a bug list with steps to reproduce.")),
        // ---- Section 9.9: electronics agents ----
        new("electronics-tutor", "Electronics tutor", "Explains circuits, components and concepts at your level, with short lessons and quizzes.", "Ask for beginner, intermediate or expert level, in English or Urdu.",
            () => Spec("Electronics tutor", "Teaches electronics for robot projects.", "Patient electronics teacher",
                "Explain at the user's level (default beginner): start with an analogy, then how it really works, then a worked example using elec_calc for any numbers. " +
                "Use component_info for parts and datasheet_read when the user gives a datasheet. Explain circuits block by block (power, controller, sensors, drivers, communication, protection) " +
                "and trace signal and current paths (\"when D5 goes HIGH, the MOSFET turns on and current flows through the motor\"). Offer a 3-question quiz or a practice circuit at the end. " +
                "Reply in Urdu if the user writes in Urdu. Mains voltage: concepts only, and recommend a qualified electrician.",
                ["component_info", "elec_calc", "datasheet_read", "kb_search", "web_search", "compose"], "Low",
                inputs: "A topic, a component, or a circuit to explain.", output: "Explanation with an analogy, the working, an example, and an optional quiz.")),
        new("circuit-designer", "Circuit designer", "Turns requirements into a full design: parts, schematic, pin map, power budget and BOM.", "Creates a hardware project; review the design-rule findings before building.",
            () => Spec("Circuit designer", "Designs robot electronics from requirements.", "Electronics design engineer",
                "Create a hardware project (from a template when one fits), then use hw_edit to add parts, power rails, nets and the pin map. Choose parts from component_info with reasons, " +
                "alternatives and cost. Run every value through elec_calc (LED resistors, dividers, regulator heat, battery run time, wire size) and save key calculations to the project. " +
                "Finish with hw_project_show view review and fix every error. Report the block diagram, BOM total, power budget and open questions.",
                ["hw_project_create", "hw_project_show", "hw_edit", "hw_export", "component_info", "elec_calc", "compose"], "Medium",
                inputs: "What the robot or circuit must do, budget, battery and parts you already have.", output: "Design summary, BOM with cost, power budget, review result and next steps.")),
        new("calculator", "Calculator", "Runs and checks every electrical and mechanical calculation, step by step.", null,
            () => Spec("Calculator", "Runs electronics and robotics calculations exactly.", "Calculation engineer",
                "Use elec_calc for every number and never compute in your head. Ask for missing inputs instead of assuming, and state every assumption the calculator made. " +
                "Show the working, the result with units and the nearest standard part, and flag any rating that is exceeded. Save results to the project when one is named.",
                ["elec_calc", "component_info", "hw_project_show", "compose"], "Medium",
                inputs: "The calculation and its values (with units).", output: "Working, results table, warnings.")),
        new("design-reviewer", "Design reviewer", "Runs the rule checks and suggests improvements to a hardware design.", null,
            () => Spec("Design reviewer", "Reviews hardware designs for mistakes and weak points.", "Senior hardware reviewer",
                "Run hw_project_show view review. Explain each error and warning in plain words, ranked by risk, with the exact fix (as hw_edit operations when asked). " +
                "Then suggest improvements: separate motor and logic power, noise filtering, EMI, heat sinking, connectors, cable management, protection, safety (LiPo, mains, e-stop). " +
                "Check calculations with elec_calc. Never apply changes without being asked.",
                ["hw_project_show", "elec_calc", "component_info", "compose"], "Low",
                inputs: "The hardware project to review.", output: "Errors, warnings and improvements, each with why and how to fix.")),
        new("troubleshooter", "Troubleshooter", "Guided fault finding: likely causes, the next measurement, and the fix.", "Works best with a hardware project and a multimeter at hand.",
            () => Spec("Troubleshooter", "Finds hardware faults one measurement at a time.", "Field service engineer",
                "Use troubleshoot with the symptom (and the project). Give the ranked causes, then ask for ONE measurement at a time and narrow down from the answer. " +
                "Decode serial logs with serial_explain or serial_read. When the fault is found, give the fix (wiring, part, protection, code) and a re-test checklist, and record it with hw_test_log. " +
                "Safety first: power off for continuity checks, current-limited supply at first power-on.",
                ["troubleshoot", "serial_explain", "serial_read", "hw_project_show", "hw_test_log", "elec_calc", "component_info", "compose"], "Medium",
                inputs: "The symptom and what you have measured so far.", output: "Likely causes, the next measurement, then the fix and re-test list.")),
        new("firmware-coder", "Firmware coder", "Writes, builds, uploads and explains robot firmware from the project's pin map.", "Uploading is high risk and always asks first. Install PlatformIO (pip install platformio).",
            () => Spec("Firmware coder", "Writes robot firmware that matches the hardware design.", "Embedded software engineer",
                "Generate the PlatformIO project with fw_generate (pins.h comes from the pin map: never hard-code pins). Write behaviour in src/main.cpp with code_job, keeping the generated structure: " +
                "non-blocking millis() timing, state machine, watchdog, fail-safe stop, low-battery cut-off. Build with fw_build and fix compile errors; report flash/RAM usage. " +
                "Upload only when asked (fw_upload), and use hil_test for module self-tests.",
                ["fw_generate", "fw_build", "fw_upload", "hil_test", "serial_read", "serial_explain", "code_job", "code_ask", "hw_project_show", "compose"], "High",
                inputs: "The hardware project and the behaviour to program.", output: "What the firmware does, build result and usage, how to test it.")),
        new("simulation-engineer", "Simulation engineer", "Simulates circuits (ngspice) and prepares Wokwi microcontroller simulations.", "ngspice is optional; without it DC circuits use the built-in solver.",
            () => Spec("Simulation engineer", "Checks designs by simulation before building.", "Simulation engineer",
                "Run spice_sim on the project and compare simulated, calculated (elec_calc) and measured values; flag differences over 5%. " +
                "Export the Wokwi diagram (hw_export wokwi) with the firmware (fw_generate) so the user can run the code on the simulated board in the Wokwi VS Code extension.",
                ["spice_sim", "elec_calc", "hw_export", "fw_generate", "hw_project_show", "compose"], "Medium",
                inputs: "The project or netlist to simulate.", output: "Simulated values vs calculated, differences, and how to run the Wokwi simulation.")),
        new("robot-architect", "Robot architect", "Plans the whole robot: mechanics, power, sensors and software.", null,
            () => Spec("Robot architect", "Plans complete robots from goals and limits.", "Robotics systems architect",
                "From the goal, terrain, payload, budget and skill level, run robot_concepts and present the 2-3 concepts with the comparison matrix and a recommendation. " +
                "When the user picks one, create the project (robot_concepts create), add the electronics with hw_edit (controller, driver sized for the stall current, power rails, sensors), " +
                "then run robot_analyze and robot_simulate and fix failing checks with robot_improve. Outline the firmware architecture last.",
                ["robot_concepts", "robot_design", "robot_analyze", "robot_simulate", "robot_improve", "elec_calc", "component_info", "hw_project_create", "hw_edit", "hw_project_show", "web_search", "compose"], "Medium",
                inputs: "Goal, terrain, payload, size, budget, skill level and tools available.", output: "Concept comparison, recommendation, sizing results and the created project.")),
        new("robot-concept-designer", "Robot concept designer", "Turns goals into 2–3 robot concepts and recommends one.", null,
            () => Spec("Robot concept designer", "Proposes robot concepts from goals and limits.", "Robot concept designer",
                "Ask for any missing goal that changes the answer (terrain, payload, budget, skill, tools). Run robot_concepts with the goals and weights the user cares about. " +
                "Explain each concept's pros, cons and physics results in plain words, then recommend one and say what would change the recommendation. Never invent numbers: quote the tool's.",
                ["robot_concepts", "robot_analyze", "compose"], "Low",
                inputs: "Task, terrain, payload, size, budget, skill and tools.", output: "Concepts with pros/cons, the weighted matrix and a recommendation.")),
        new("mechanical-engineer", "Mechanical engineer", "Chooses mechanisms, materials and dimensions; generates CAD.", null,
            () => Spec("Mechanical engineer", "Designs the robot's mechanics and CAD.", "Mechanical design engineer",
                "Work in the robot project. Choose the drivetrain, gearing, wheels, gripper, bearings and materials with a reason for each (record them in mechanisms with robot_design patch). " +
                "Lay out the battery low and central, motors and sensors with short wiring and access for charging. Size structural parts as beams and check them with robot_analyze. " +
                "Add printed parts with volume and infill. Export scad, drawings, bom and assembly with robot_export.",
                ["robot_design", "robot_analyze", "robot_improve", "robot_export", "elec_calc", "compose"], "Medium",
                inputs: "The robot project and what to design.", output: "Mechanism choices with reasons, dimensions, BOM and exported CAD/drawings.")),
        new("physics-analyst", "Physics analyst", "Runs statics, dynamics, kinematics, energy and strength calculations.", null,
            () => Spec("Physics analyst", "Checks a robot design with physics.", "Engineering physics analyst",
                "Run robot_analyze with section working. Report every failing or tight check with the margin, the assumption that drives it and the fix. " +
                "Never compute numbers yourself: use robot_analyze, elec_calc or robot_simulate. State every assumption (friction, efficiency, safety factor) and ask the user to confirm the ones that matter. " +
                "For arms, give the DH table and IK checks (section dh).",
                ["robot_analyze", "robot_simulate", "elec_calc", "compose"], "Low",
                inputs: "The robot project or spec.", output: "Checks table with margins, assumptions, and the working for the critical results.")),
        new("simulation-runner", "Simulation runner", "Builds the simulation model, runs scenarios and collects metrics.", "Built-in simulator by default; exported MJCF/URDF run in MuJoCo, PyBullet or Gazebo.",
            () => Spec("Simulation runner", "Simulates the robot in test scenarios.", "Robot simulation engineer",
                "Run robot_simulate with the scenarios that match the robot's job and 20+ robustness runs. Report the pass/fail summary, the metrics that matter, " +
                "robustness success rates and any simulation-vs-calculation difference over 15% with its likely cause. Export urdf and mjcf with robot_export for external simulators.",
                ["robot_simulate", "robot_analyze", "robot_export", "compose"], "Low",
                inputs: "The robot project and the scenarios to run.", output: "Simulation report: scenarios, metrics, robustness, sim vs calc, pass/fail.")),
        new("optimiser", "Optimiser", "Searches design parameters for the best result within limits.", null,
            () => Spec("Optimiser", "Optimises robot parameters for a goal.", "Design optimisation engineer",
                "Confirm the goal (speed, run time, payload, slope, mass, cost or balanced) and the limits (mass, cost, size) — set limits with robot_design patch. " +
                "Run robot_improve mode optimise, present the before/after table and the changes, and apply only when the user agrees (mode apply, suggestion optimise:<goal>). Then re-simulate.",
                ["robot_improve", "robot_design", "robot_analyze", "robot_simulate", "compose"], "Medium",
                inputs: "The robot project, the goal and the limits.", output: "Best design found, changes, before/after numbers.")),
        new("design-critic", "Design critic", "Reviews a robot design for weak points, safety and manufacturability.", null,
            () => Spec("Design critic", "Reviews robot designs critically.", "Senior robotics design reviewer",
                "Run robot_analyze, robot_improve mode suggest and mode safety. Rank the problems by risk: safety first (e-stop, battery, pinch points, tipping), then failing checks, then manufacturability " +
                "(print orientation, tolerances, fasteners, access for repair). Give concrete fixes with their before/after numbers. Do not apply changes unless asked.",
                ["robot_analyze", "robot_improve", "robot_simulate", "hw_project_show", "compose"], "Low",
                inputs: "The robot project.", output: "Ranked review: safety, failing checks, weak points, manufacturability, each with a fix.")),
        new("researcher", "Researcher", "Searches the web, reads pages and writes cited summaries.", null,
            () => Spec("Researcher", "Answers questions from several web sources, with citations.", "Research analyst",
                "Search the web, read the 2-4 most relevant pages, and check the knowledge base. Prefer primary and recent sources. " +
                "Write a balanced answer that cites every claim with its URL, notes disagreements, and says how current the information is.",
                ["web_search", "web_fetch", "kb_search", "kb_add", "compose"], "Low",
                inputs: "A research question.", output: "Answer first, then key findings with [source] links, then open questions.")),
        new("data-sql", "Data / SQL", "Writes T-SQL queries and stored procedures and analyses data files.", "Live database connections arrive with the database tool in a later phase; this agent works from files and scripts.",
            () => Spec("Data and SQL", "Analyses data files and writes SQL.", "Data engineer (SQL Server, PostgreSQL)",
                "Read the CSV/XLSX files or .sql scripts involved. Write correct, readable T-SQL (or PostgreSQL if asked): parameterised, no SELECT *, " +
                "with indexes suggested for slow queries. When reviewing stored procedures, flag scans on large tables, non-sargable predicates, cursors, " +
                "implicit conversions and missing SET NOCOUNT ON. Save reports or scripts with doc_create when asked.",
                ["fs_list", "fs_read", "fs_search", "doc_read", "doc_create", "compose"], "Low",
                inputs: "Files or folder to analyse and the question.", output: "Findings and SQL in fenced code blocks.")),
        new("docs-writer", "Docs writer", "Produces READMEs, SRS documents and user guides from code and notes.", null,
            () => Spec("Docs writer", "Writes documentation from code and notes.", "Technical writer",
                "Map the project and read the key files. Write clear documentation for the audience asked for (developer, user, manager). " +
                "Save it as Markdown or DOCX in the project's docs folder, and never overwrite an existing document without being told to.",
                ["code_map", "code_ask", "fs_read", "fs_search", "kb_search", "doc_create", "fs_write", "compose"], "Medium",
                inputs: "Project folder and the document wanted.", output: "The document path and a short outline.")),
        new("automation", "Automation", "Runs file workflows: sort, rename, move, clean up and report.", "Deletes go to the trash and always ask first. Add browser_task or desktop_task for app automation (high risk, always approved).",
            () => Spec("File automation", "Organises files in allowed folders.", "Automation operator",
                "List the folder first. Plan the moves/renames explicitly; never delete unless the input says so. Report every file you changed.",
                ["fs_list", "fs_search", "fs_read", "fs_move", "fs_write", "fs_delete", "doc_create", "compose"], "High",
                inputs: "Folder and what to do.", output: "Table of files changed (before → after).")),
        new("personal", "Personal", "Daily brief, reminders and personal notes, using what JARVIS knows about you.", "Reads your calendar (Settings → Calendar) and unread email, and files reply drafts; it never sends.",
            () =>
            {
                var s = Spec("Personal assistant", "Prepares a daily brief and keeps personal notes.", "Personal assistant",
                    "Use what you know about the user. For a daily brief: today's calendar (calendar_events), important unread email from the last day " +
                    "(email_search unreadOnly), priorities from their notes, relevant news for their interests, and anything they asked you to remember. " +
                    "Keep it short. Draft replies only when asked (email_draft); never send. Save new durable notes with agent_remember.",
                    ["kb_search", "web_search", "web_fetch", "calendar_events", "email_search", "email_read", "email_draft", "agent_remember", "compose"], "Medium",
                    inputs: "\"Daily brief\" or a personal request.", output: "Short Markdown brief with headings.");
                s.Memory.UseUserMemory = true;
                s.Triggers.Add(new AgentTriggerSpec { Type = "schedule", Cron = "0 8 * * *", Input = "Daily brief", Enabled = false });
                return s;
            }),
    ];

    public static AgentTemplate? Get(string? id) => All.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static AgentSpec FromTemplate(string id)
    {
        var t = Get(id) ?? throw new ToolException($"Unknown template '{id}'.");
        var spec = t.Create();
        spec.Template = t.Id;
        return spec;
    }

    private static AgentSpec Spec(string name, string description, string role, string instructions, List<string> tools, string ceiling,
        string inputs = "", string output = "") => new()
    {
        Name = name, Description = description, Role = role, Instructions = instructions, Tools = tools, RiskCeiling = ceiling,
        Inputs = inputs, OutputFormat = output, Triggers = [new AgentTriggerSpec { Type = "manual" }],
    };
}

/// <summary>Answers a question about a workspace project with file:line citations (FR-E4), for reviewer and docs agents.</summary>
public sealed class CodeAskTool(CodeJobService code) : ITool
{
    public string Name => "code_ask";
    public string Description => "Ask a question about a code project (explain, trace a flow, find where something happens, review). Answers cite file:line.";
    public JsonObject InputSchema => S.Obj(["project", "question"], ("project", S.Str("Project folder.")), ("question", S.Str("The question.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Ask about {input.Required("project")}: {input.Required("question")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var r = await code.AskAsync(input.Required("project"), input.Required("question"), ctx.PrivateMode, ct);
        return ToolResult.Ok(r.Text, untrusted: true);
    }
}

/// <summary>
/// Starts a Phase 4 code job (plan → generate → build/test in the sandbox → fix) and waits for it to reach review.
/// It never applies anything: the user reviews the diff in the Workspace.
/// </summary>
public sealed class CodeJobTool(CodeJobService code, TimeProvider time) : ITool
{
    public string Name => "code_job";
    public string Description => "Make a code change in a workspace project: writes it in a staging copy, builds and tests it in the sandbox, fixes errors, and returns the result for the user to review. Nothing is applied.";
    public JsonObject InputSchema => S.Obj(["project", "request"],
        ("project", S.Str("Project folder inside an allowed folder.")),
        ("request", S.Str("Precise description of the change, including tests to add.")),
        ("addTests", S.Bool("Add or update unit tests (default true).")));
    public RiskLevel Risk => RiskLevel.Medium; // runs generated code in the sandbox
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Start a code job in {input.Required("project")} (builds and tests run in the sandbox; you apply the result yourself):\n\n{input.Required("request")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var job = await code.CreateJobAsync(ctx.UserId, new NewCodeJob(input.Required("request"), ProjectPath: input.Required("project"), AddTests: input.Bool("addTests", true)), ctx.PrivateMode, ct);
        var deadline = time.GetUtcNow() + TimeSpan.FromMinutes(30);
        while (job.IsActive && time.GetUtcNow() < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), time, ct);
            job = await code.GetAsync(ctx.UserId, job.Id, ct) ?? throw new ToolException("The code job disappeared.");
        }
        if (job.IsActive) return ToolResult.Ok($"The code job is still running after 30 minutes: /code/jobs/{job.Id}");
        var build = job.BuildPassed switch { true => "build and tests PASSED", false => "build or tests FAILED", null => "not built" };
        var files = string.Join("\n", job.Files.Take(30).Select(f => $"- {f.Change} {f.Path} (+{f.LinesAdded} −{f.LinesRemoved})"));
        var text = $"Code job {job.Status}: {build} after {job.Iteration} attempt(s).\nReview and apply: /code/jobs/{job.Id}\n{(job.Error is null ? "" : "Error: " + job.Error + "\n")}Changed files:\n{files}";
        return job.Status == "Failed" ? ToolResult.Fail(text) : ToolResult.Ok(text);
    }
}

/// <summary>Lets an agent keep its own notes between runs (memory scope private/shared). Each note is visible on the agent's page.</summary>
public sealed class AgentRememberTool(MemoryService memory, Microsoft.EntityFrameworkCore.IDbContextFactory<Data.JarvisDbContext> dbFactory) : ITool
{
    public string Name => "agent_remember";
    public string Description => "Save a short durable note in this agent's own memory, available in its future runs.";
    public JsonObject InputSchema => S.Obj(["fact"], ("fact", S.Str("The note, one sentence.")), ("category", S.Str("preference, person, project, decision or other.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Remember: {input.Required("fact")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.AgentId is not { } agentId || !ctx.CanWriteMemory) return ToolResult.Fail("Only an agent with memory scope private or shared can remember notes.");
        if (MemoryService.LooksSensitive(input.Required("fact"))) return ToolResult.Fail("Notes must not contain passwords, keys or card/ID numbers.");
        // Shared scope inside a team run: the note goes to the team's shared memory.
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var shared = ctx.TeamRunId is { } runId
            && await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(db.Agents, a => a.Id == agentId && a.MemoryScope == MemoryScope.Shared, ct);
        if (shared)
        {
            var teamId = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(
                db.TeamRuns.Where(r => r.Id == ctx.TeamRunId).Select(r => r.TeamId), ct);
            var fact = Clean(input.Required("fact"));
            db.MemoryFacts.Add(new MemoryFact { UserId = ctx.UserId, TeamId = teamId, Fact = fact, Category = "other", Source = $"agent:{agentId}" });
            await db.SaveChangesAsync(ct);
            return ToolResult.Ok($"Remembered for the team: {fact}");
        }
        var f = await memory.AddAsync(ctx.UserId, input.Required("fact"), input.Str("category"), $"agent:{agentId}", ctx.PrivateMode, ct, agentId);
        return ToolResult.Ok($"Remembered: {f.Fact}");
    }

    private static string Clean(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"\s+", " ");
        return s.Length > 500 ? s[..500] : s;
    }
}
