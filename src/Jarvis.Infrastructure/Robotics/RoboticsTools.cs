using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;
using Jarvis.Infrastructure.Tools;

namespace Jarvis.Infrastructure.Robotics;

// Phase 10 (sections 9.12–9.16): the robot design tools for the assistant and the robot design agents.

internal static class RobotInput
{
    public static List<string> List(JsonNode? n) => n switch
    {
        JsonArray a => a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
        JsonValue v when v.TryGetValue<string>(out var s) => s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        _ => [],
    };

    /// <summary>The spec of a project, or an inline spec (for questions about a design that is not saved).</summary>
    public static async Task<(RobotSpec Spec, HwDesign? Design, string Label)> Resolve(RobotService robots, JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        if (input["spec"] is JsonObject inline)
        {
            RobotService.ResolveCatalog(inline);
            var spec = new RobotSpec().Patch(inline);
            return (spec, null, "inline spec");
        }
        var project = input.Str("project") is { Length: > 0 } p ? p : throw new ToolException("Give 'project' (a hardware project with robot mechanics) or an inline 'spec'.");
        var (proj, d, s) = await robots.GetAsync(ctx.UserId, project, ct);
        return (s, d, $"{proj.Name} v{proj.Version}");
    }

    public static JsonObject ProjectOrSpec => new() { ["type"] = "object", ["description"] = "Inline robot spec (same fields as robot_design) when there is no saved project.", ["additionalProperties"] = true };
}

public sealed class RobotDesignTool(RobotService robots) : ITool
{
    public string Name => "robot_design";
    public string Description =>
        "Create or change a robot's mechanics in a hardware project (one workspace per robot, versioned with the electronics). " +
        "action init: start from a preset kind (" + string.Join(", ", RobotSpec.Kinds) + "). action patch: JSON merge patch of the spec (objects merge, arrays replace, null deletes), e.g. " +
        "{\"drive\":{\"gearRatio\":1.5,\"motor\":\"JGA25-370 12V 130rpm\"},\"battery\":\"3S LiPo 2200mAh\",\"payloadKg\":0.5,\"terrain\":{\"slopeDeg\":15},\"targets\":{\"speedMps\":0.8,\"runTimeMin\":45}}. " +
        "Motor/battery names from action catalog expand to full specs. Spec fields (SI units): kind, purpose, lengthM, widthM, heightM, cogHeightM, masses[{name,kg,qty,z}] (frame, wheels, boards — not motors or battery), payloadKg, " +
        "drive{wheelDiameterM,wheels,drivenWheels,trackM,wheelbaseM,motor,gearRatio,efficiency,maxSteerDeg,tyre}, battery{name,voltageV,capacityAh,chemistry,massKg,maxCurrentA,usableFraction}, electronicsW, " +
        "terrain{surface,crr,mu,slopeDeg,stepM}, targets{speedMps,accelMps2,runTimeMin,duty,reachM,payloadKg,turnRadiusM}, arm{links[{name,lengthM,massKg,axis pitch|yaw|roll,minDeg,maxDeg,joint,gearRatio}],gripperKg,gripper,baseRadiusM,baseKg,baseHeightM}, " +
        "rotors{count,propDiameterM,maxThrustN,motorKg}, rov{volumeL,thrusters,thrustPerThrusterN}, legs{count,stance,femurM,tibiaM,footRadiusM,servo}, beams[{name,material,lengthM,section rect|tube|square-tube|rod,widthM,heightM,wallM,loadN}], " +
        "printed[{name,volumeCm3,material,infillPct,qty}], hardware[{name,qty,price}], mechanisms[{area,choice,reason}], safety{eStop,batteryStrapped,fused,guards,speedLimitMps,edgesDeburred}, limits{maxMassKg,maxCost,maxLengthM,maxWidthM}, safetyFactor. " +
        "action show: the spec as JSON. action catalog: motors, servos, batteries and materials. Every change re-runs the physics.";
    public JsonObject InputSchema => S.Obj(["action"],
        ("action", S.Enum("What to do.", "init", "patch", "show", "catalog")),
        ("project", S.Str("Hardware project name or id.")),
        ("kind", S.Enum("Robot kind for init.", RobotSpec.Kinds)),
        ("patch", new JsonObject { ["type"] = "object", ["description"] = "JSON merge patch for the robot spec (action patch).", ["additionalProperties"] = true }),
        ("note", S.Str("Why (saved with the version).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;
    public RiskLevel AssessRisk(JsonObject input) => input.Str("action") is "init" or "patch" ? RiskLevel.Medium : RiskLevel.Low;

    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult(input.Str("action") switch
    {
        "init" => $"Start the {input.Str("kind")} robot mechanics in project {input.Str("project")} (new version)",
        "patch" => $"Change the robot spec of {input.Str("project")}: {Truncate(input["patch"]?.ToJsonString() ?? "", 300)}",
        _ => $"Show the robot {(input.Str("action") == "catalog" ? "parts catalogue" : $"spec of {input.Str("project")}")}",
    });

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        switch (input.Required("action"))
        {
            case "catalog":
                return ToolResult.Ok("## Catalogue\n\n" + RobotParts.CatalogMarkdown() + "\n| Material | Density | E | Yield | Note |\n|---|---|---|---|---|\n" +
                    string.Join("\n", Materials.All.Select(m => $"| {m.Key} ({m.Name}) | {m.DensityKgM3} kg/m³ | {m.YoungsGPa} GPa | {m.YieldMPa} MPa{(m.Printed ? " (×0.5 printed)" : "")} | {m.Note} |")));
            case "init":
            {
                var project = input.Required("project");
                var kind = input.Required("kind");
                var v = await robots.InitAsync(ctx.UserId, project, kind, ct);
                var a = await robots.AnalyzeAsync(ctx.UserId, project, ct);
                return ToolResult.Ok($"Started {kind} mechanics in {project} (version {v}).\n\n{a.ToMarkdown(working: false)}");
            }
            case "patch":
            {
                var project = input.Required("project");
                if (input["patch"] is not JsonObject patch) throw new ToolException("'patch' must be a JSON object.");
                var (v, diff) = await robots.PatchAsync(ctx.UserId, project, (JsonObject)patch.DeepClone(), input.Str("note"), ct);
                var a = await robots.AnalyzeAsync(ctx.UserId, project, ct);
                return ToolResult.Ok($"Saved version {v}.\n{diff}\n\n{a.ToMarkdown(working: false)}");
            }
            case "show":
            {
                var (p, _, s) = await robots.GetAsync(ctx.UserId, input.Required("project"), ct);
                return ToolResult.Ok($"Robot spec of {p.Name} (version {p.Version}):\n```json\n{s.ToJson()}\n```");
            }
            default: throw new ToolException("action must be init, patch, show or catalog.");
        }
    }
}

public sealed class RobotAnalyzeTool(RobotService robots) : ITool
{
    public string Name => "robot_analyze";
    public string Description =>
        "Run the robot physics in deterministic code: mass properties, drive torque (peak and continuous), traction, top speed, tipping on slopes/acceleration/turns, braking, step climbing, motor heat, " +
        "arm joint torques/reach/base tipping, self-balancing (LQR gains), drone thrust and hover power, ROV buoyancy and drag, legged stability, beam stress/deflection/vibration, energy and run time, mass and cost limits. " +
        "Returns pass/fail checks with margins, key numbers, assumptions and the step-by-step working. section: checks (default), working, explain (part-by-part explanation, level beginner|expert), dh (arm DH table and IK for a target).";
    public JsonObject InputSchema => S.Obj([],
        ("project", S.Str("Hardware project with robot mechanics.")),
        ("spec", RobotInput.ProjectOrSpec),
        ("section", S.Enum("What to return.", "checks", "working", "explain", "dh")),
        ("level", S.Enum("Explanation level.", "beginner", "expert")),
        ("target", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["description"] = "Arm IK target [x, y, z] in metres (section dh)." }));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => false;
    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult($"Analyse the robot {input.Str("project") ?? "spec"}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var (s, d, label) = await RobotInput.Resolve(robots, input, ctx, ct);
        var a = RobotPhysics.Analyze(s, d);
        switch (input.Str("section") ?? "checks")
        {
            case "explain": return ToolResult.Ok(RobotConcepts.Explain(s, a, input.Str("level") ?? "beginner"));
            case "working": return ToolResult.Ok($"_{label}_\n\n" + a.ToMarkdown(working: true));
            case "dh":
            {
                if (!s.HasArm) throw new ToolException("This robot has no arm.");
                var sb = new StringBuilder("## DH parameters\n\n" + Kinematics.DhMarkdown(s.Arm!));
                var (rmin, rmax) = Kinematics.Reach(s.Arm!);
                sb.AppendLine($"\nWorkspace: {rmin * 1000:0}–{rmax * 1000:0} mm from the shoulder.");
                if (input["target"] is JsonArray t && t.Count == 3)
                {
                    var target = new Kinematics.Point3(t[0]!.GetValue<double>(), t[1]!.GetValue<double>(), t[2]!.GetValue<double>());
                    var ik = Kinematics.Inverse(s.Arm!, target);
                    if (ik is null) sb.AppendLine($"\nTarget {target} is out of reach or outside the joint limits.");
                    else
                    {
                        var tip = Kinematics.Tip(s.Arm!, ik.Value.AnglesDeg);
                        sb.AppendLine($"\nIK for {target} ({ik.Value.Note}): " + string.Join(", ", ik.Value.AnglesDeg.Select((q, i) => $"{(s.Arm!.Links[i].Name.Length > 0 ? s.Arm.Links[i].Name : $"J{i + 1}")} {q:0.#}°")) +
                            $". Check by forward kinematics: tip at {tip} (error {tip.Distance(target) * 1000:0.##} mm). Manipulability {Kinematics.Manipulability(s.Arm!, ik.Value.AnglesDeg):0.####} (0 = singular).");
                        var tq = Kinematics.GravityTorques(s.Arm!, ik.Value.AnglesDeg, s.Targets.PayloadKg ?? s.PayloadKg);
                        sb.AppendLine("Holding torques in that pose: " + string.Join(", ", tq.Select((v, i) => $"{v:0.###} N·m")) + ".");
                    }
                }
                return ToolResult.Ok(sb.ToString());
            }
            default: return ToolResult.Ok($"_{label}_\n\n" + a.ToMarkdown(working: false));
        }
    }
}

public sealed class RobotSimulateTool(RobotService robots) : ITool
{
    public string Name => "robot_simulate";
    public string Description =>
        "Run the robot through test scenarios in the built-in physics simulator (DC motor torque–speed model, battery sag, traction, tipping) and report metrics per run: time, speed, energy, peak current, " +
        "controller saturation, slip, tipping, tracking error, joint loads, success. Scenarios: " + string.Join("; ", RobotSim.Scenarios.Select(s => $"{s.Id} ({s.Title})")) +
        ". monteCarlo: repeat each with varied mass, friction, motor strength, battery and sensor noise and report the success rate. Compares simulated with hand-calculated numbers and flags differences over 15%. " +
        "For a project, the results are saved in its test log and exports/robot/simulation-report.md. For MuJoCo/PyBullet/Gazebo, export the model with robot_export.";
    public JsonObject InputSchema => S.Obj([],
        ("project", S.Str("Hardware project with robot mechanics.")),
        ("spec", RobotInput.ProjectOrSpec),
        ("scenarios", S.Array("Scenario ids (default: every scenario that applies).", S.Str("Scenario id."))),
        ("monteCarlo", S.Int("Robustness runs per scenario (0–200, default 20).")),
        ("seed", S.Int("Random seed (default 42).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;
    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult($"Simulate {input.Str("project") ?? "the robot spec"} ({(string.Join(", ", RobotInput.List(input["scenarios"])) is { Length: > 0 } s ? s : "all scenarios")})");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var scen = RobotInput.List(input["scenarios"]);
        var mc = input.Int("monteCarlo", 20, 0, 200);
        var seed = input.Int("seed", 42);
        if (input.Str("project") is { Length: > 0 } project && input["spec"] is null)
            return ToolResult.Ok((await robots.SimulateAsync(ctx.UserId, project, scen, mc, seed, ct)).ToMarkdown() + "\n\n_Saved to the project's test log._");
        var (s, _, _) = await RobotInput.Resolve(robots, input, ctx, ct);
        return ToolResult.Ok(await Task.Run(() => RobotSim.Run(s, scen, mc, seed).ToMarkdown(), ct));
    }
}

public sealed class RobotImproveTool(RobotService robots, HardwareService hardware) : ITool
{
    public string Name => "robot_improve";
    public string Description =>
        "Find a robot design's weak points and improve it. mode suggest: bottlenecks plus ranked changes (gearing, wheels, motor, battery, tyres, track/wheelbase, centre of gravity, weight, servos, beam sections, materials), " +
        "each with its effect, cost, effort, side effects and a before/after table; area narrows them (weight, cost, stability, efficiency, speed, torque, reliability). " +
        "mode optimise: exhaustive search over motor, battery, gear ratio and wheel size (or arm servos and link scale) for a goal (" + string.Join(", ", RobotImprove.Goals) + ") keeping every check passing within the limits. " +
        "mode apply: apply a suggestion id (or \"optimise:<goal>\") as a new version, then re-run the calculations and simulation and compare. mode safety: mechanical safety review, failure modes (FMEA) and the design review checklist. " +
        "mode compare: key numbers between two versions (from, to).";
    public JsonObject InputSchema => S.Obj(["mode"],
        ("mode", S.Enum("What to do.", "suggest", "optimise", "apply", "safety", "compare")),
        ("project", S.Str("Hardware project with robot mechanics.")),
        ("spec", RobotInput.ProjectOrSpec),
        ("area", S.Enum("Improvement area for suggest.", "weight", "cost", "stability", "efficiency", "speed", "torque", "reliability")),
        ("goal", S.Enum("Goal for optimise.", RobotImprove.Goals)),
        ("suggestion", S.Str("Suggestion id or optimise:<goal> for apply.")),
        ("from", S.Int("Version to compare from.")),
        ("to", S.Int("Version to compare to.")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;
    public RiskLevel AssessRisk(JsonObject input) => input.Str("mode") == "apply" ? RiskLevel.Medium : RiskLevel.Low;
    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult(input.Str("mode") == "apply"
        ? $"Apply \"{input.Str("suggestion")}\" to {input.Str("project")} as a new version and re-run the checks"
        : $"{input.Str("mode")} for {input.Str("project") ?? "the robot spec"}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var mode = input.Required("mode");
        if (mode == "apply")
        {
            var project = input.Required("project");
            var r = await robots.ApplyAsync(ctx.UserId, project, input.Required("suggestion"), true, ct);
            var sb = new StringBuilder($"Applied as version {r.Version}: {r.Change}.\nFailing checks: {r.FailedBefore} → {r.FailedAfter}.\n");
            if (r.Table.Count > 0)
            {
                sb.AppendLine("\n| | Before | After | Change |\n|---|---|---|---|");
                foreach (var t in r.Table) sb.AppendLine($"| {t.Quantity} | {(t.Unit == "%" ? $"{t.Before:+0;-0}%" : Eng.Format(t.Before, t.Unit))} | {(t.Unit == "%" ? $"{t.After:+0;-0}%" : Eng.Format(t.After, t.Unit))} | {(t.Unit == "%" ? $"{t.After - t.Before:+0;-0} pts" : $"{t.ChangePct:+0;-0}%")} |");
            }
            if (r.Simulation is { } sim) sb.AppendLine($"\nSimulation after the change: {sim.Summary}.");
            return ToolResult.Ok(sb.ToString());
        }
        if (mode == "compare")
        {
            var project = input.Required("project");
            var p = await hardware.GetAsync(ctx.UserId, project, ct);
            var to = input.Int("to", p.Version, 1);
            var from = input.Int("from", Math.Max(1, to - 1), 1);
            var (table, diff) = await robots.CompareVersionsAsync(ctx.UserId, p.Id, from, to, ct);
            var sb = new StringBuilder($"## Version {from} → {to}\n\n{diff}\n\n| | v{from} | v{to} | Change |\n|---|---|---|---|\n");
            foreach (var t in table) sb.AppendLine($"| {t.Quantity} | {(t.Unit == "%" ? $"{t.Before:+0;-0}%" : Eng.Format(t.Before, t.Unit))} | {(t.Unit == "%" ? $"{t.After:+0;-0}%" : Eng.Format(t.After, t.Unit))} | {(t.Unit == "%" ? $"{t.After - t.Before:+0;-0} pts" : $"{t.ChangePct:+0;-0}%")} |");
            return ToolResult.Ok(sb.ToString());
        }
        var (s, d, _) = await RobotInput.Resolve(robots, input, ctx, ct);
        return mode switch
        {
            "suggest" => ToolResult.Ok(RobotImprove.SuggestionsMarkdown(RobotPhysics.Analyze(s, d), RobotImprove.Suggest(s, d, 6, input.Str("area")))),
            "optimise" => ToolResult.Ok(RobotImprove.OptimiseMarkdown(await Task.Run(() => RobotImprove.Optimise(s, input.Str("goal") ?? "balanced", d), ct))),
            "safety" => ToolResult.Ok(SafetyAll(s, d)),
            _ => throw new ToolException("mode must be suggest, optimise, apply, safety or compare."),
        };
    }

    private static string SafetyAll(RobotSpec s, HwDesign? d)
    {
        var a = RobotPhysics.Analyze(s, d);
        return RobotImprove.SafetyMarkdown(RobotImprove.SafetyReview(s, a, d), RobotImprove.Fmea(s, a)) + "\n" + RobotImprove.ChecklistMarkdown(s, a, d);
    }
}

public sealed class RobotConceptsTool(HardwareService hardware) : ITool
{
    public string Name => "robot_concepts";
    public string Description =>
        "Propose 2–3 robot concepts from goals and limits (task, terrain indoor|outdoor|rough|stairs|water|air|table, payload, size, budget, skill, tools, speed, run time, manipulation), each sized by the optimiser and checked by the physics, " +
        "with pros, cons and a weighted comparison matrix (cost, speed, stability, payload, difficulty, reliability) and a recommendation. Set create to a project name to save the chosen concept (choice = its kind, default the recommendation) as a new hardware project.";
    public JsonObject InputSchema => S.Obj(["task"],
        ("task", S.Str("What the robot must do.")),
        ("terrain", S.Enum("Where it works.", "indoor", "outdoor", "rough", "stairs", "water", "air", "table")),
        ("payloadKg", new JsonObject { ["type"] = "number", ["description"] = "Payload to carry or lift (kg)." }),
        ("maxSizeM", new JsonObject { ["type"] = "number", ["description"] = "Largest allowed length/width (m)." }),
        ("budget", new JsonObject { ["type"] = "number", ["description"] = "Budget for priced parts." }),
        ("skill", S.Enum("Builder's skill.", "beginner", "intermediate", "expert")),
        ("tools", S.Array("Tools available.", S.Enum("Tool.", "3d-printer", "laser-cutter", "hand-tools", "cnc", "welding"))),
        ("speedMps", new JsonObject { ["type"] = "number", ["description"] = "Target speed (m/s)." }),
        ("runTimeMin", new JsonObject { ["type"] = "number", ["description"] = "Target run time (minutes)." }),
        ("slopeDeg", new JsonObject { ["type"] = "number", ["description"] = "Steepest slope (degrees)." }),
        ("manipulate", S.Bool("It must pick things up.")),
        ("weights", new JsonObject { ["type"] = "object", ["description"] = "Weights 0–5 per criterion (cost, speed, stability, payload, difficulty, reliability).", ["additionalProperties"] = new JsonObject { ["type"] = "number" } }),
        ("create", S.Str("Create a hardware project with this name from the chosen concept.")),
        ("choice", S.Str("Kind of the concept to create (default: the recommended one).")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;
    public RiskLevel AssessRisk(JsonObject input) => input.Str("create") is { Length: > 0 } ? RiskLevel.Medium : RiskLevel.Low;
    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Propose robot concepts for \"{input.Str("task")}\"" + (input.Str("create") is { Length: > 0 } c ? $" and create project \"{c}\"" : ""));

    public static RobotGoals Goals(JsonObject input)
    {
        double? Num(string n) => input[n] is JsonValue v && v.TryGetValue<double>(out var d) ? d : input[n] is JsonValue s && double.TryParse(s.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : null;
        return new RobotGoals
        {
            Task = input.Required("task"), Terrain = input.Str("terrain") ?? "indoor", PayloadKg = Num("payloadKg") ?? 0, MaxSizeM = Num("maxSizeM"), Budget = Num("budget"),
            Skill = input.Str("skill") ?? "beginner", Tools = RobotInput.List(input["tools"]) is { Count: > 0 } t ? t : ["hand-tools"], SpeedMps = Num("speedMps"), RunTimeMin = Num("runTimeMin"),
            SlopeDeg = Num("slopeDeg"), Manipulate = input.Bool("manipulate"),
            Weights = input["weights"] is JsonObject w ? w.Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<double>()) : [],
        };
    }

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var g = Goals(input);
        var concepts = await Task.Run(() => RobotConcepts.Propose(g), ct);
        var md = RobotConcepts.Markdown(g, concepts);
        if (input.Str("create") is { Length: > 0 } name)
        {
            var choice = input.Str("choice") is { Length: > 0 } k ? concepts.FirstOrDefault(c => c.Kind == k) ?? throw new ToolException($"No concept of kind '{k}'. Concepts: {string.Join(", ", concepts.Select(c => c.Kind))}.") : concepts[0];
            var p = await hardware.CreateAsync(ctx.UserId, name, null, g.Task, ct);
            var d = HwDesign.Parse(p.DesignJson);
            d.Robot = choice.Spec;
            d.Requirements.Add(g.Task);
            var v = await hardware.ReplaceAsync(ctx.UserId, p.Id, d, $"robot concept: {choice.Title}", ct);
            md += $"\n\nCreated project \"{p.Name}\" (version {v}) from the {choice.Title} concept. Next: add the electronics (hw_edit), then robot_simulate and robot_export.";
        }
        return ToolResult.Ok(md);
    }
}

public sealed class RobotExportTool(RobotService robots) : ITool
{
    public string Name => "robot_export";
    public string Description =>
        "Write the robot's files into the project folder (exports/robot/): urdf (ROS 2, Gazebo, PyBullet), mjcf (MuJoCo), scad (parametric OpenSCAD chassis and arm links → STL), drawings (top/side/front views, exploded view, arm kinematic diagram, free-body diagrams, SVG), " +
        "charts (torque–speed with operating points, run time vs battery, joint torque across the range, stability vs slope), bom (mechanical BOM with print time and filament), assembly (step-by-step guide), report (mechanics report with suggestions, safety review and checklist), or all.";
    public JsonObject InputSchema => S.Obj(["project"],
        ("project", S.Str("Hardware project with robot mechanics.")),
        ("kinds", S.Array("What to export (default all).", S.Enum("Export.", RobotService.ExportKinds))));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => false;
    public bool ProducesUntrustedOutput => false;
    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult($"Write robot exports ({(string.Join(", ", RobotInput.List(input["kinds"])) is { Length: > 0 } k ? k : "all")}) for {input.Str("project")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var files = await robots.ExportAsync(ctx.UserId, input.Required("project"), RobotInput.List(input["kinds"]), ct);
        return ToolResult.Ok($"Wrote {files.Count} file(s):\n" + string.Join("\n", files.Select(f => "- workspace/" + f)) +
            "\n\nOpen robot.xml in MuJoCo (`python -m mujoco.viewer --mjcf robot.xml`), load robot.urdf in Gazebo/PyBullet, render robot.scad to STL with OpenSCAD.");
    }
}

public sealed class RobotExplainTool(WorkspaceGuard guard) : ITool
{
    public string Name => "robot_explain_file";
    public string Description => "Explain an uploaded robot description (URDF file in the workspace): links, joints and their types, degrees of freedom, joint limits and effort, total mass, structure from the base, and modelling problems (massless links, missing limits). level beginner|expert.";
    public JsonObject InputSchema => S.Obj(["path"], ("path", S.Str("Workspace path of the .urdf file.")), ("level", S.Enum("Explanation level.", "beginner", "expert")));
    public RiskLevel Risk => RiskLevel.Low;
    public bool IsReadOnly => true;
    public bool ProducesUntrustedOutput => true;
    public Task<string> PreviewAsync(JsonObject input, ToolContext ctx, CancellationToken ct) => Task.FromResult($"Read and explain {input.Str("path")}");

    public async Task<ToolResult> ExecuteAsync(JsonObject input, ToolContext ctx, CancellationToken ct)
    {
        var path = guard.Resolve(input.Required("path"));
        if (!File.Exists(path)) throw new ToolException("File not found.");
        if (new FileInfo(path).Length > 5_000_000) throw new ToolException("The file is over 5 MB.");
        var model = RobotExports.ParseUrdf(await File.ReadAllTextAsync(path, ct));
        return ToolResult.Ok(RobotExports.ExplainUrdf(model, input.Str("level") ?? "beginner"), untrusted: true);
    }
}
