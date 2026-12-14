using System.Text.Json.Nodes;
using System.Xml.Linq;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;
using Jarvis.Infrastructure.Robotics;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

public class RobotPhysicsTests
{
    private const double G = 9.80665;

    /// <summary>A 1 kg two-wheeler with a simple motor, so every number can be checked by hand.</summary>
    private static RobotSpec Simple() => new()
    {
        Kind = "differential", LengthM = 0.3, WidthM = 0.2, HeightM = 0.05, CogHeightM = 0.05,
        Masses = [new() { Name = "everything", Kg = 1.0 }],
        Drive = new() { WheelDiameterM = 0.1, Wheels = 2, DrivenWheels = 2, GearRatio = 1, Efficiency = 0.85,
            Motor = new() { Name = "test", VoltageV = 6, FreeRpm = 300, StallTorqueNm = 0.5, StallCurrentA = 2, FreeCurrentA = 0.1 } },
        Terrain = new() { Crr = 0.02, Mu = 0.8, SlopeDeg = 10 },
        Targets = new() { SpeedMps = 1, AccelMps2 = 0.5, RunTimeMin = 30 },
    };

    [Fact]
    public void Drive_torque_top_speed_and_tipping_match_hand_calculations()
    {
        var a = RobotPhysics.Analyze(Simple());
        var f = 0.02 * G * Math.Cos(10 * Math.PI / 180) + G * Math.Sin(10 * Math.PI / 180) + 0.5;
        var tpeak = f * 0.05 / (2 * 0.85);
        var peak = a.Check("drive-peak")!;
        Assert.Equal(tpeak * 1.5, peak.Need, 6);
        Assert.Equal(0.35, peak.Have, 6);
        Assert.True(peak.Pass);

        var tflat = 0.02 * G * 0.05 / (2 * 0.85);
        var vtop = 300 * 2 * Math.PI / 60 * (1 - tflat / 0.5) * 0.05;
        Assert.Equal(vtop, a["topSpeed"]!.Value, 6);
        Assert.Equal(Math.Atan(0.1 / 0.05) * 180 / Math.PI, a["tipAngle"]!.Value, 6);
        Assert.Contains(a.Steps, s => s.Label == "Rolling resistance");
        Assert.Contains(a.Warnings, w => w.Contains("No battery"));
    }

    [Fact]
    public void Failing_checks_report_negative_margins_and_advice()
    {
        var s = Simple();
        s.Masses[0].Kg = 30; // far too heavy for the motor
        var a = RobotPhysics.Analyze(s);
        var c = a.Check("drive-continuous")!;
        Assert.False(c.Pass);
        Assert.True(c.MarginPct < 0);
        Assert.Contains("gear ratio", c.Advice);
        Assert.Contains("**FAIL**", a.ToMarkdown());
        Assert.Contains(RobotImprove.Bottlenecks(a), b => b.Failing && b.Problem.Contains("underpowered"));
    }

    [Fact]
    public void Run_time_comes_from_battery_energy_and_subsystem_power()
    {
        var s = Simple();
        s.Battery = new BatterySpec { Name = "b", VoltageV = 6, CapacityAh = 2, MassKg = 0, UsableFraction = 0.8 };
        var a = RobotPhysics.Analyze(s);
        var p = a.Power.Values.Sum();
        Assert.True(a.Power.ContainsKey("drive") && a.Power["electronics"] == 2);
        Assert.Equal(6 * 2 * 0.8 / p * 60, a["runTime"]!.Value, 6);
    }

    [Fact]
    public void Arm_holding_torque_is_the_sum_of_moments()
    {
        var s = new RobotSpec
        {
            Kind = "arm", PayloadKg = 0.1,
            Arm = new() { GripperKg = 0.05, Links = [new() { Name = "Shoulder", LengthM = 0.2, MassKg = 0.1, MinDeg = -90, MaxDeg = 90, Joint = RobotParts.Copy(RobotParts.Motor("MG996R")!) }] },
        };
        var a = RobotPhysics.Analyze(s);
        Assert.Equal(G * (0.1 * 0.1 + 0.15 * 0.2), a["shoulderTorque"]!.Value, 6);
        var check = a.Check("joint-0")!;
        Assert.Equal(G * 0.04 * 1.5, check.Need, 6);
        Assert.Equal(11 * 0.0980665 * 0.6, check.Have, 6);
    }

    [Fact]
    public void Inverse_kinematics_round_trips_through_forward_kinematics()
    {
        var arm = RobotPresets.For("arm").Arm!;
        foreach (var target in new[] { new Kinematics.Point3(0.15, 0.05, 0.10), new Kinematics.Point3(0.10, -0.10, 0.20), new Kinematics.Point3(0.22, 0, 0.12) })
        {
            var ik = Kinematics.Inverse(arm, target);
            Assert.NotNull(ik);
            Assert.True(Kinematics.WithinLimits(arm, ik.Value.AnglesDeg));
            Assert.True(Kinematics.Tip(arm, ik.Value.AnglesDeg).Distance(target) < 1e-6, $"IK miss for {target}");
        }
        Assert.Null(Kinematics.Inverse(arm, new Kinematics.Point3(1, 0, 0.1)));
        Assert.Equal(0, Kinematics.Manipulability(arm, Kinematics.Extended(arm)), 9);
        Assert.Contains("| 1 |", Kinematics.DhMarkdown(arm));
    }

    [Fact]
    public void Lqr_balances_the_inverted_pendulum()
    {
        var (k, _, _) = Kinematics.Lqr(0.5, 0.1, 0.1);
        Assert.True(k[2] < 0 || k[2] > 0);
        var (final, peak) = Kinematics.SimulateBalance(k, 0.5, 0.1, 0.1, 8, 3);
        Assert.True(final < 0.5 * Math.PI / 180, $"final tilt {final}");
        Assert.True(peak > 0);
        // With almost no motor force it must fall.
        var (fell, _) = Kinematics.SimulateBalance(k, 0.5, 0.1, 0.1, 8, 3, 0.001, 0.05);
        Assert.True(fell > 0.5);
    }

    [Fact]
    public void Beam_stress_deflection_and_frequency_follow_the_formulas()
    {
        var b = new BeamSpec { Name = "bar", Material = "pla", LengthM = 0.1, Section = "rect", WidthM = 0.02, HeightM = 0.005 };
        var r = RobotPhysics.Beam(b, 10, 1, 1.5);
        var i = 0.02 * Math.Pow(0.005, 3) / 12;
        Assert.Equal(10 * 0.1 * 0.0025 / i / 1e6, r.StressMPa, 6);
        Assert.Equal(10 * 0.001 / (3 * 3.5e9 * i), r.DeflectionM, 9);
        Assert.Equal(50 * 0.5 / 1.5, r.AllowMPa, 6);
        Assert.Equal(Math.Sqrt(3 * 3.5e9 * i / 0.001 / (1 + 0.24 * 1240 * 0.02 * 0.005 * 0.1)) / (2 * Math.PI), r.FreqHz, 6);
    }

    [Fact]
    public void Drone_and_rov_checks_use_momentum_theory_and_buoyancy()
    {
        var q = RobotPresets.For("quadcopter");
        var a = RobotPhysics.Analyze(q);
        Assert.Equal(4 * 8.3 / (q.TotalKg * G), a.Check("thrust-weight")!.Have, 6);
        Assert.True(a["runTime"] > 5 && a["runTime"] < 60);

        var rov = RobotPresets.For("rov");
        var ra = RobotPhysics.Analyze(rov);
        Assert.Equal(1000 * 3.45 / 1000 * G - rov.TotalKg * G, ra["netBuoyancy"]!.Value, 6);
    }

    [Fact]
    public void Every_preset_validates_analyses_draws_simulates_and_exports()
    {
        foreach (var kind in RobotSpec.Kinds)
        {
            var s = RobotPresets.For(kind);
            var a = RobotPhysics.Analyze(s);
            Assert.NotEmpty(a.Metrics);
            Assert.StartsWith("<svg", RobotDrawings.Views(s));
            Assert.StartsWith("<svg", RobotDrawings.Exploded(s));
            XDocument.Parse(RobotExports.Urdf(s, kind));
            XDocument.Parse(RobotExports.Mjcf(s, kind));
            Assert.Contains("module", RobotExports.OpenScad(s, kind));
            foreach (var scenario in RobotSim.For(s))
            {
                var run = RobotSim.RunOne(s, scenario.Id, SimVariation.Nominal);
                Assert.False(string.IsNullOrEmpty(run.Outcome), $"{kind}/{scenario.Id}");
            }
            Assert.NotEmpty(RobotImprove.Fmea(s, a));
            Assert.NotEmpty(RobotConcepts.Explain(s, a, "expert"));
        }
    }

    [Fact]
    public void Presets_for_the_hardware_templates_pass_their_main_checks()
    {
        foreach (var t in new[] { "line-follower", "obstacle-avoider", "robotic-arm", "self-balancing" })
        {
            var s = RobotPresets.ForHardwareTemplate(t)!;
            var a = RobotPhysics.Analyze(s);
            Assert.True(a.Checks.Where(c => c.Id.StartsWith("drive") || c.Id.StartsWith("joint")).All(c => c.Pass), $"{t}: {string.Join(", ", a.Checks.Where(c => !c.Pass).Select(c => c.Title))}");
        }
        Assert.Null(RobotPresets.ForHardwareTemplate("smart-home"));
    }

    [Fact]
    public void Merge_patch_resolves_catalogue_parts_and_rejects_bad_values()
    {
        var s = RobotPresets.For("differential");
        var patch = JsonNode.Parse("""{"drive":{"motor":"JGA25-370 12V 130rpm","gearRatio":2},"battery":"3S LiPo 2200mAh","payloadKg":0.3,"cogHeightM":null}""")!.AsObject();
        RobotService.ResolveCatalog(patch);
        var p = s.Patch(patch);
        Assert.Equal("JGA25-370 12V 130rpm", p.Drive!.Motor!.Name);
        Assert.Equal(2, p.Drive.GearRatio);
        Assert.Equal(0.065, p.Drive.WheelDiameterM);
        Assert.Equal(11.1, p.Battery!.VoltageV);
        Assert.Equal(0.3, p.PayloadKg);
        Assert.Throws<ToolException>(() => s.Patch(JsonNode.Parse("""{"drive":{"wheelDiameterM":-1}}""")!.AsObject()));
        Assert.Throws<ToolException>(() => s.Patch(JsonNode.Parse("""{"kind":"spaceship"}""")!.AsObject()));
        Assert.Throws<ToolException>(() => RobotService.ResolveCatalog(JsonNode.Parse("""{"battery":"nuclear"}""")!.AsObject()));
    }
}

public class RobotSimTests
{
    [Fact]
    public void Simulated_top_speed_and_run_time_agree_with_the_hand_calculations()
    {
        var s = RobotPresets.For("differential");
        var report = RobotSim.Run(s, null, 0);
        var speed = report.Comparisons.Single(c => c.Quantity.StartsWith("Top speed"));
        Assert.False(speed.Flagged, $"top speed sim {speed.Simulated} vs calc {speed.Calculated}");
        var rt = report.Comparisons.Single(c => c.Quantity == "Run time");
        Assert.False(rt.Flagged, $"run time sim {rt.Simulated} vs calc {rt.Calculated}");
        Assert.Contains("Simulation report", report.ToMarkdown());
    }

    [Fact]
    public void A_weak_robot_stalls_on_the_slope_and_a_strong_one_climbs()
    {
        var s = RobotPresets.For("differential");
        s.Terrain.SlopeDeg = 20;
        s.Masses.Add(new MassItem { Name = "ballast", Kg = 4 });
        var weak = RobotSim.RunOne(s, "slope", SimVariation.Nominal);
        Assert.False(weak.Success);
        s.Drive!.Motor = RobotParts.Copy(RobotParts.Motor("37D 12V 100:1")!);
        s.Battery = RobotParts.Copy(RobotParts.Battery("3S LiPo 2200mAh")!);
        var strong = RobotSim.RunOne(s, "slope", SimVariation.Nominal);
        Assert.True(strong.Success, strong.Outcome);
    }

    [Fact]
    public void Robustness_runs_are_reproducible_with_the_seed()
    {
        var s = RobotPresets.For("skid-steer");
        var a = RobotSim.Run(s, ["flat", "line"], 15, seed: 7);
        var b = RobotSim.Run(s, ["flat", "line"], 15, seed: 7);
        Assert.Equal(a.Robustness["flat"], b.Robustness["flat"]);
        Assert.Equal(15, a.Robustness["line"].Total);
        Assert.Throws<ToolException>(() => RobotSim.Run(s, ["teleport"], 0));
    }

    [Fact]
    public void Arm_payload_and_pick_and_place()
    {
        var s = RobotPresets.For("arm");
        var max = RobotSim.RunOne(s, "arm-payload", SimVariation.Nominal);
        Assert.True(max["maxPayloadKg"] >= 0.1, max.Outcome);
        var report = RobotSim.Run(s, ["arm-payload"], 0);
        var cmp = Assert.Single(report.Comparisons);
        Assert.False(cmp.Flagged, $"{cmp.Simulated} vs {cmp.Calculated}");
        Assert.True(RobotSim.RunOne(s, "pick-place", SimVariation.Nominal).Metrics.ContainsKey("cycleTimeS"));
    }

    [Fact]
    public void Self_balancer_recovers_from_a_push()
    {
        var run = RobotSim.RunOne(RobotPresets.For("self-balancing"), "push", SimVariation.Nominal);
        Assert.True(run.Success, run.Outcome);
    }
}

public class RobotImproveTests
{
    private static RobotSpec Struggling()
    {
        var s = RobotPresets.For("differential");
        s.Masses.Add(new MassItem { Name = "payload tray", Kg = 1.2, Z = 0.08 });
        s.Terrain.SlopeDeg = 15;
        return s;
    }

    [Fact]
    public void Suggestions_fix_failing_checks_and_show_before_after()
    {
        var s = Struggling();
        var before = RobotPhysics.Analyze(s);
        Assert.False(before.AllPass);
        var list = RobotImprove.Suggest(s);
        Assert.NotEmpty(list);
        var top = list[0];
        Assert.True(top.FixedChecks > 0 || top.Score > 0);
        Assert.True(RobotPhysics.Analyze(top.After).Failed <= before.Failed);
        Assert.NotEmpty(top.Table);
        Assert.Contains("Suggested changes", RobotImprove.SuggestionsMarkdown(before, list));
    }

    [Fact]
    public void Optimiser_finds_a_design_where_every_check_passes()
    {
        var s = Struggling();
        var r = RobotImprove.Optimise(s, "balanced");
        Assert.True(r.Feasible > 0);
        Assert.True(RobotPhysics.Analyze(r.Best).AllPass);
        Assert.NotEmpty(r.Changes);
        var speed = RobotImprove.Optimise(RobotPresets.For("differential"), "speed");
        Assert.True(speed.After >= speed.Before);
        Assert.Throws<ToolException>(() => RobotImprove.Optimise(s, "happiness"));
    }

    [Fact]
    public void Safety_review_requires_an_estop_on_an_arm_and_a_fuse()
    {
        var s = RobotPresets.For("arm");
        s.Safety = new SafetySpec();
        var items = RobotImprove.SafetyReview(s, RobotPhysics.Analyze(s));
        Assert.Contains(items, i => i.Area == "Emergency stop" && !i.Ok && i.Must);
        Assert.Contains(items, i => i.Area == "Electrical" && !i.Ok);
        s.Safety = new SafetySpec { EStop = true, Fused = true, Guards = true };
        Assert.DoesNotContain(RobotImprove.SafetyReview(s, RobotPhysics.Analyze(s)), i => i.Must && !i.Ok);
    }

    [Fact]
    public void Concepts_rank_two_or_three_options_for_the_goals()
    {
        var indoor = RobotConcepts.Propose(new RobotGoals { Task = "carry a parcel around the office", PayloadKg = 0.5, Budget = 150 });
        Assert.InRange(indoor.Count, 2, 3);
        Assert.True(indoor.Zip(indoor.Skip(1)).All(p => p.First.Total >= p.Second.Total));
        Assert.All(indoor, c => Assert.Equal(6, c.Scores.Count));
        var outdoor = RobotConcepts.Propose(new RobotGoals { Task = "patrol the garden", Terrain = "outdoor" });
        Assert.Contains(outdoor, c => c.Kind is "skid-steer" or "tracked");
        var arm = RobotConcepts.Propose(new RobotGoals { Task = "sort coloured blocks on my desk", Terrain = "table", Manipulate = true, PayloadKg = 0.05 });
        Assert.Contains(arm, c => c.Kind == "arm");
        Assert.Contains("Comparison matrix", RobotConcepts.Markdown(new RobotGoals { Task = "x" }, indoor));
    }

    [Fact]
    public void Uploaded_urdf_is_parsed_and_explained()
    {
        var urdf = RobotExports.Urdf(RobotPresets.For("mobile-manipulator"), "mm");
        var m = RobotExports.ParseUrdf(urdf);
        Assert.Equal(3, m.Joints.Count(j => j.Type == "revolute"));
        Assert.Equal(4, m.Joints.Count(j => j.Type == "continuous"));
        Assert.Contains("mobile manipulator", RobotExports.ExplainUrdf(m, "beginner"));
        Assert.Throws<ToolException>(() => RobotExports.ParseUrdf("<notarobot/>"));
    }

    [Fact]
    public void Charts_and_diagrams_render_with_labels_and_hover_titles()
    {
        var s = RobotPresets.For("mobile-manipulator");
        var a = RobotPhysics.Analyze(s);
        foreach (var svg in new[] { RobotDrawings.TorqueSpeedChart(s)!, RobotDrawings.RunTimeChart(s, a)!, RobotDrawings.JointTorqueChart(s)!, RobotDrawings.StabilityChart(s)!, RobotDrawings.SlopeFbd(s), RobotDrawings.ArmFbd(s), RobotDrawings.ArmDiagram(s.Arm!) })
        {
            var x = XDocument.Parse(svg);
            Assert.NotNull(x.Root!.Element(XName.Get("title", "http://www.w3.org/2000/svg")));
        }
        Assert.Contains("cruise", RobotDrawings.TorqueSpeedChart(s));
        Assert.Contains("<title>", RobotDrawings.JointTorqueChart(s));
    }
}

public class RobotIntegrationTests
{
    private static readonly ToolContext Ctx = new() { UserId = TaskHarness.User };
    private static ITool Tool(TaskHarness h, string name) => h.Services.GetServices<ITool>().Single(t => t.Name == name);

    [Fact]
    public async Task Robot_workspace_versions_simulates_applies_and_exports()
    {
        await using var h = await TaskHarness.CreateAsync();
        var hw = h.Services.GetRequiredService<HardwareService>();
        var p = await hw.CreateAsync(TaskHarness.User, "Racer", "line-follower", null);
        Assert.NotNull((await hw.DesignAsync(TaskHarness.User, "Racer")).Robot);

        var patch = await Tool(h, "robot_design").ExecuteAsync(new JsonObject
        {
            ["action"] = "patch", ["project"] = "Racer",
            ["patch"] = JsonNode.Parse("""{"payloadKg":0.4,"terrain":{"slopeDeg":15},"drive":{"motor":"N20 6V 100rpm"}}"""),
        }, Ctx, default);
        Assert.True(patch.Success, patch.Error);
        Assert.Contains("Saved version 2", patch.Output);
        Assert.Contains("~ robot:", await hw.DiffAsync(TaskHarness.User, p.Id, 1, 2));
        Assert.Equal(RiskLevel.Medium, Tool(h, "robot_design").AssessRisk(new JsonObject { ["action"] = "patch" }));

        var sim = await Tool(h, "robot_simulate").ExecuteAsync(new JsonObject { ["project"] = "Racer", ["scenarios"] = new JsonArray("flat", "slope"), ["monteCarlo"] = 5 }, Ctx, default);
        Assert.True(sim.Success, sim.Error);
        var log = await hw.TestLogAsync(TaskHarness.User, p.Id);
        Assert.Equal(2, log.Count(l => l.Kind == "simulation"));
        Assert.True(File.Exists(h.WorkspaceFile("hardware/racer/exports/robot/simulation-report.md")));

        var suggest = await Tool(h, "robot_improve").ExecuteAsync(new JsonObject { ["mode"] = "suggest", ["project"] = "Racer" }, Ctx, default);
        Assert.Contains("Suggested changes", suggest.Output);
        var robots = h.Services.GetRequiredService<RobotService>();
        var (_, d, spec) = await robots.GetAsync(TaskHarness.User, "Racer");
        var first = RobotImprove.Suggest(spec, d)[0];
        var applied = await Tool(h, "robot_improve").ExecuteAsync(new JsonObject { ["mode"] = "apply", ["project"] = "Racer", ["suggestion"] = first.Id }, Ctx, default);
        Assert.True(applied.Success, applied.Error);
        Assert.Contains("Applied as version 3", applied.Output);
        var cmp = await Tool(h, "robot_improve").ExecuteAsync(new JsonObject { ["mode"] = "compare", ["project"] = "Racer", ["from"] = 2, ["to"] = 3 }, Ctx, default);
        Assert.Contains("Version 2 → 3", cmp.Output);

        var export = await Tool(h, "robot_export").ExecuteAsync(new JsonObject { ["project"] = "Racer" }, Ctx, default);
        Assert.True(export.Success, export.Error);
        foreach (var f in new[] { "robot.urdf", "robot.xml", "robot.scad", "drawings.svg", "fbd-slope.svg", "chart-torque-speed.svg", "mech-bom.csv", "assembly.md", "mechanics-report.md" })
            Assert.True(new FileInfo(h.WorkspaceFile($"hardware/racer/exports/robot/{f}")).Length > 0, f);
        var report = await hw.ReportAsync(TaskHarness.User, await hw.GetAsync(TaskHarness.User, "Racer"), await hw.DesignAsync(TaskHarness.User, "Racer"));
        Assert.Contains("Mechanics: physics check", report);
        Assert.Contains("Design review checklist", report);

        var explain = await Tool(h, "robot_explain_file").ExecuteAsync(new JsonObject { ["path"] = "hardware/racer/exports/robot/robot.urdf", ["level"] = "expert" }, Ctx, default);
        Assert.True(explain.Untrusted);
        Assert.Contains("continuous", explain.Output);
    }

    [Fact]
    public async Task Concepts_tool_creates_a_project_from_the_recommendation()
    {
        await using var h = await TaskHarness.CreateAsync();
        var r = await Tool(h, "robot_concepts").ExecuteAsync(new JsonObject { ["task"] = "deliver snacks in the office", ["payloadKg"] = 0.3, ["create"] = "Snackbot" }, Ctx, default);
        Assert.True(r.Success, r.Error);
        Assert.Contains("Created project \"Snackbot\"", r.Output);
        var d = await h.Services.GetRequiredService<HardwareService>().DesignAsync(TaskHarness.User, "Snackbot");
        Assert.NotNull(d.Robot);
        Assert.Equal(0.3, d.Robot!.PayloadKg);
        var a = await Tool(h, "robot_analyze").ExecuteAsync(new JsonObject { ["project"] = "Snackbot", ["section"] = "explain", ["level"] = "expert" }, Ctx, default);
        Assert.Contains("How this robot works", a.Output);
    }

    [Fact]
    public async Task Inline_specs_work_without_a_project_and_projects_without_mechanics_say_how_to_start()
    {
        await using var h = await TaskHarness.CreateAsync();
        var r = await Tool(h, "robot_analyze").ExecuteAsync(new JsonObject
        {
            ["spec"] = JsonNode.Parse("""{"kind":"arm","arm":{"links":[{"name":"Shoulder","lengthM":0.15,"massKg":0.05,"joint":"MG996R"}]},"payloadKg":0.1}"""),
        }, Ctx, default);
        Assert.True(r.Success, r.Error);
        Assert.Contains("Shoulder holding torque", r.Output);
        await h.Services.GetRequiredService<HardwareService>().CreateAsync(TaskHarness.User, "Bare", null, null);
        var ex = await Assert.ThrowsAsync<ToolException>(() => Tool(h, "robot_analyze").ExecuteAsync(new JsonObject { ["project"] = "Bare" }, Ctx, default));
        Assert.Contains("robot_design action init", ex.Message);
    }
}
