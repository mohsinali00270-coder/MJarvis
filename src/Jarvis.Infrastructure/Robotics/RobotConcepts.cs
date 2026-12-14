using System.Text;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;

namespace Jarvis.Infrastructure.Robotics;

/// <summary>Starting robot specs for every robot type (FR-RD2), sized for a typical hobby build. Each passes validation.</summary>
public static class RobotPresets
{
    private static MotorSpec M(string name) => RobotParts.Copy(RobotParts.Motor(name) ?? throw new InvalidOperationException(name));
    private static BatterySpec B(string name) => RobotParts.Copy(RobotParts.Battery(name) ?? throw new InvalidOperationException(name));

    public static RobotSpec For(string kind)
    {
        var s = kind switch
        {
            "differential" => new RobotSpec
            {
                Kind = kind, LengthM = 0.18, WidthM = 0.15, HeightM = 0.06,
                Masses = [new() { Name = "Chassis plate (printed)", Kg = 0.08, Z = 0.03 }, new() { Name = "Wheels", Kg = 0.015, Qty = 2, Z = 0.03 }, new() { Name = "Controller + driver + sensors", Kg = 0.06, Z = 0.06 }],
                Drive = new() { WheelDiameterM = 0.065, Wheels = 2, DrivenWheels = 2, Motor = M("N20 6V 300rpm"), Tyre = "rubber" },
                Battery = B("2S LiPo 1000mAh"),
                Mechanisms = [new() { Area = "drivetrain", Choice = "two driven wheels + ball caster", Reason = "simplest steering (spin in place), cheapest, easy to control" }],
            },
            "skid-steer" => new RobotSpec
            {
                Kind = kind, LengthM = 0.26, WidthM = 0.20, HeightM = 0.08,
                Masses = [new() { Name = "Aluminium chassis", Kg = 0.35, Z = 0.04 }, new() { Name = "Wheels", Kg = 0.05, Qty = 4, Z = 0.045 }, new() { Name = "Electronics", Kg = 0.10, Z = 0.08 }],
                Drive = new() { WheelDiameterM = 0.090, Wheels = 4, DrivenWheels = 4, Motor = M("JGA25-370 12V 280rpm"), Tyre = "rubber" },
                Battery = B("3S LiPo 2200mAh"), Terrain = new() { Surface = "outdoor", Crr = 0.05, Mu = 0.7, SlopeDeg = 15 },
                Mechanisms = [new() { Area = "drivetrain", Choice = "4WD skid steering", Reason = "all-wheel grip outdoors, rugged, no steering linkage" }],
            },
            "mecanum" => new RobotSpec
            {
                Kind = kind, LengthM = 0.24, WidthM = 0.22, HeightM = 0.07,
                Masses = [new() { Name = "Chassis", Kg = 0.30, Z = 0.04 }, new() { Name = "Mecanum wheels", Kg = 0.09, Qty = 4, Z = 0.04 }, new() { Name = "Electronics", Kg = 0.10, Z = 0.08 }],
                Drive = new() { WheelDiameterM = 0.080, Wheels = 4, DrivenWheels = 4, Motor = M("JGA25-370 12V 280rpm"), Tyre = "mecanum rollers" },
                Battery = B("3S LiPo 2200mAh"), Terrain = new() { Surface = "indoor", Crr = 0.03, Mu = 0.5, SlopeDeg = 5 },
                Mechanisms = [new() { Area = "drivetrain", Choice = "mecanum wheels, X layout", Reason = "moves sideways and diagonally without turning: ideal on smooth floors" }],
            },
            "omni" => new RobotSpec
            {
                Kind = kind, LengthM = 0.22, WidthM = 0.22, HeightM = 0.07,
                Masses = [new() { Name = "Round chassis", Kg = 0.25, Z = 0.04 }, new() { Name = "Omni wheels", Kg = 0.05, Qty = 3, Z = 0.03 }, new() { Name = "Electronics", Kg = 0.10, Z = 0.08 }],
                Drive = new() { WheelDiameterM = 0.060, Wheels = 3, DrivenWheels = 3, Motor = M("JGA25-370 12V 280rpm"), Tyre = "omni rollers" },
                Battery = B("3S LiPo 2200mAh"), Terrain = new() { Surface = "indoor", Crr = 0.03, Mu = 0.5, SlopeDeg = 5 },
            },
            "tracked" => new RobotSpec
            {
                Kind = kind, LengthM = 0.28, WidthM = 0.20, HeightM = 0.09,
                Masses = [new() { Name = "Chassis", Kg = 0.40, Z = 0.04 }, new() { Name = "Tracks and sprockets", Kg = 0.30, Z = 0.03 }, new() { Name = "Electronics", Kg = 0.10, Z = 0.08 }],
                Drive = new() { WheelDiameterM = 0.050, Wheels = 4, DrivenWheels = 2, Motor = M("JGA25-370 12V 130rpm"), Efficiency = 0.7, WheelbaseM = 0.20, Tyre = "rubber track" },
                Battery = B("3S LiPo 2200mAh"), Terrain = new() { Surface = "rough", Crr = 0.08, Mu = 0.9, SlopeDeg = 25, StepM = 0.02 },
                Mechanisms = [new() { Area = "drivetrain", Choice = "rubber tracks", Reason = "spreads the weight, climbs steps and rubble, grips loose ground" }],
            },
            "ackermann" => new RobotSpec
            {
                Kind = kind, LengthM = 0.30, WidthM = 0.18, HeightM = 0.08,
                Masses = [new() { Name = "Chassis", Kg = 0.40, Z = 0.04 }, new() { Name = "Wheels", Kg = 0.04, Qty = 4, Z = 0.04 }, new() { Name = "Steering servo + linkage", Kg = 0.07, Z = 0.05 }, new() { Name = "Electronics", Kg = 0.10, Z = 0.08 }],
                Drive = new() { WheelDiameterM = 0.085, Wheels = 4, DrivenWheels = 2, Motor = M("JGA25-370 12V 280rpm"), MaxSteerDeg = 30 },
                Battery = B("3S LiPo 2200mAh"), Targets = new() { SpeedMps = 1.2, TurnRadiusM = 0.6 },
                Mechanisms = [new() { Area = "drivetrain", Choice = "rear drive + Ackermann front steering", Reason = "efficient and fast in straight lines, car-like handling" }],
            },
            "self-balancing" => new RobotSpec
            {
                Kind = kind, LengthM = 0.10, WidthM = 0.16, HeightM = 0.20, CogHeightM = 0.11,
                Masses = [new() { Name = "Frame (two decks)", Kg = 0.12, Z = 0.10 }, new() { Name = "Wheels", Kg = 0.02, Qty = 2, Z = 0.03 }, new() { Name = "Electronics + IMU", Kg = 0.06, Z = 0.14 }],
                Drive = new() { WheelDiameterM = 0.065, Wheels = 2, DrivenWheels = 2, Motor = M("JGA25-370 12V 280rpm") },
                Battery = B("3S LiPo 2200mAh"), Terrain = new() { SlopeDeg = 5 }, Targets = new() { SpeedMps = 0.5, AccelMps2 = 0.5, RunTimeMin = 30 },
                Mechanisms = [new() { Area = "drivetrain", Choice = "two coaxial wheels, inverted pendulum", Reason = "small footprint, a classic control-theory project" }],
            },
            "arm" => new RobotSpec
            {
                Kind = kind, LengthM = 0.12, WidthM = 0.12, HeightM = 0.08, PayloadKg = 0.1,
                Masses = [new() { Name = "Base (printed, weighted)", Kg = 0.6, Z = 0.03 }],
                Arm = new()
                {
                    BaseHeightM = 0.08, BaseRadiusM = 0.08, BaseKg = 0.8, GripperKg = 0.06, Gripper = "claw",
                    Links =
                    [
                        new() { Name = "Base", Axis = "yaw", LengthM = 0.04, MassKg = 0.03, MinDeg = -90, MaxDeg = 90, Joint = M("MG996R") },
                        new() { Name = "Shoulder", LengthM = 0.12, MassKg = 0.05, MinDeg = 0, MaxDeg = 150, Joint = M("DS3218") },
                        new() { Name = "Elbow", LengthM = 0.12, MassKg = 0.045, MinDeg = -150, MaxDeg = 0, Joint = M("MG996R") },
                        new() { Name = "Wrist", LengthM = 0.05, MassKg = 0.02, MinDeg = -90, MaxDeg = 90, Joint = M("MG90S") },
                    ],
                },
                Battery = null, ElectronicsW = 1, Targets = new() { ReachM = 0.25, PayloadKg = 0.1, Duty = 0.5, RunTimeMin = 0 },
                Mechanisms = [new() { Area = "linkage", Choice = "serial arm, yaw base + 3 pitch joints", Reason = "simple to build with hobby servos and easy inverse kinematics" }],
            },
            "mobile-manipulator" => new RobotSpec
            {
                Kind = kind, LengthM = 0.30, WidthM = 0.24, HeightM = 0.09, PayloadKg = 0.05,
                Masses = [new() { Name = "Chassis", Kg = 0.45, Z = 0.04 }, new() { Name = "Wheels", Kg = 0.05, Qty = 4, Z = 0.045 }, new() { Name = "Electronics", Kg = 0.12, Z = 0.09 }],
                Drive = new() { WheelDiameterM = 0.090, Wheels = 4, DrivenWheels = 4, Motor = M("JGA25-370 12V 130rpm") },
                Battery = B("3S LiPo 2200mAh"),
                Arm = new()
                {
                    BaseHeightM = 0.12, GripperKg = 0.05,
                    Links =
                    [
                        new() { Name = "Base", Axis = "yaw", LengthM = 0.03, MassKg = 0.03, Joint = M("MG996R") },
                        new() { Name = "Shoulder", LengthM = 0.10, MassKg = 0.04, MinDeg = 0, MaxDeg = 150, Joint = M("DS3218") },
                        new() { Name = "Elbow", LengthM = 0.10, MassKg = 0.035, MinDeg = -150, MaxDeg = 0, Joint = M("MG996R") },
                    ],
                },
                Targets = new() { PayloadKg = 0.05, ReachM = 0.18 },
            },
            "quadcopter" => new RobotSpec
            {
                Kind = kind, LengthM = 0.25, WidthM = 0.25, HeightM = 0.06,
                Masses = [new() { Name = "Frame (450 class)", Kg = 0.28, Z = 0.03 }, new() { Name = "ESCs", Kg = 0.025, Qty = 4 }, new() { Name = "Flight controller + receiver", Kg = 0.04 }],
                Rotors = new() { Count = 4, PropDiameterM = 0.254, MaxThrustN = 8.3, MotorKg = 0.055 },
                Battery = B("3S LiPo 5000mAh"), ElectronicsW = 3, Terrain = new() { Surface = "air" }, Targets = new() { RunTimeMin = 12, Duty = 1 },
            },
            "rov" => new RobotSpec
            {
                Kind = kind, LengthM = 0.35, WidthM = 0.25, HeightM = 0.18,
                Masses = [new() { Name = "Frame (HDPE)", Kg = 1.2, Z = 0.05 }, new() { Name = "Electronics tube", Kg = 0.9, Z = 0.12 }, new() { Name = "Thrusters", Kg = 0.12, Qty = 4, Z = 0.08 }, new() { Name = "Ballast", Kg = 0.4, Z = 0.01 }],
                Rov = new() { VolumeL = 3.45, Thrusters = 4, ThrustPerThrusterN = 12, ThrusterW = 50, FrontalAreaM2 = 0.04 },
                Battery = B("4S LiPo 5000mAh"), ElectronicsW = 6, Terrain = new() { Surface = "water" }, Targets = new() { SpeedMps = 0.5, RunTimeMin = 30, Duty = 0.5 },
            },
            "hexapod" or "quadruped" => new RobotSpec
            {
                Kind = kind, LengthM = 0.22, WidthM = 0.16, HeightM = 0.06, CogHeightM = 0.10,
                Masses = [new() { Name = "Body plates", Kg = 0.25, Z = 0.10 }, new() { Name = "Legs (printed)", Kg = 0.02, Qty = kind == "hexapod" ? 6 : 4, Z = 0.06 }, new() { Name = "Electronics", Kg = 0.08, Z = 0.11 }],
                Legs = new() { Count = kind == "hexapod" ? 6 : 4, Stance = 3, FemurM = 0.07, TibiaM = 0.11, FootRadiusM = 0.18, Servo = M("MG90S"), ServosPerLeg = kind == "hexapod" ? 3 : 3 },
                Battery = B("2S LiPo 2200mAh"), Terrain = new() { SlopeDeg = 10 }, Targets = new() { SpeedMps = 0.1, RunTimeMin = 20, Duty = 0.7 },
            },
            _ => throw new ToolException($"Unknown robot kind '{kind}'. Kinds: {string.Join(", ", RobotSpec.Kinds)}."),
        };
        s.Safety = new SafetySpec { Fused = true, BatteryStrapped = true };
        s.Validate();
        return s;
    }

    /// <summary>Robot specs that match the Phase 9 electronics templates, so a project from a template has its mechanics too.</summary>
    public static RobotSpec? ForHardwareTemplate(string? template) => template switch
    {
        "line-follower" => Tune(For("differential"), s => { s.Drive!.WheelDiameterM = 0.042; s.Drive.Motor = M("N20 6V 300rpm"); s.Targets.SpeedMps = 0.4; s.Purpose = "line following"; }),
        "obstacle-avoider" or "bluetooth-car" => Tune(For("differential"), s => { s.Drive!.Motor = M("TT yellow gear motor"); s.Drive.WheelDiameterM = 0.065; s.LengthM = 0.20; s.Purpose = template == "bluetooth-car" ? "remote control" : "obstacle avoidance"; }),
        "robotic-arm" => Tune(For("arm"), s => { foreach (var l in s.Arm!.Links) l.Joint = M("MG996R"); s.Arm.Links.RemoveAt(3); s.Arm.Links[2].LengthM = 0.10; s.PayloadKg = 0.05; s.Targets.PayloadKg = 0.05; s.Targets.ReachM = 0.22; s.Purpose = "pick and place (light parts, up to 50 g)"; }),
        "self-balancing" => Tune(For("self-balancing"), s => { s.Drive!.Motor = M("N20 6V 300rpm"); s.Battery = B("2S LiPo 1000mAh"); s.Drive.WheelDiameterM = 0.042; }),
        _ => null,
    };

    private static RobotSpec Tune(RobotSpec s, Action<RobotSpec> f) { f(s); s.Validate(); return s; }
}

/// <summary>FR-RD1: the user's goals and limits.</summary>
public sealed class RobotGoals
{
    public string Task { get; set; } = "";
    /// <summary>indoor, outdoor, rough, stairs, water, air, table.</summary>
    public string Terrain { get; set; } = "indoor";
    public double PayloadKg { get; set; }
    public double? MaxSizeM { get; set; }
    public double? Budget { get; set; }
    /// <summary>beginner, intermediate, expert.</summary>
    public string Skill { get; set; } = "beginner";
    /// <summary>3d-printer, laser-cutter, hand-tools, cnc, welding.</summary>
    public List<string> Tools { get; set; } = ["hand-tools"];
    public double? SpeedMps { get; set; }
    public double? RunTimeMin { get; set; }
    public bool Manipulate { get; set; }
    public double? SlopeDeg { get; set; }
    /// <summary>Weights for the comparison matrix (0–5); missing = defaults.</summary>
    public Dictionary<string, double> Weights { get; set; } = [];
}

public sealed record ConceptScore(string Criterion, double Score, double Weight, string Why);

public sealed record RobotConcept(string Kind, string Title, string Summary, RobotSpec Spec, RobotAnalysis Analysis, IReadOnlyList<string> Pros, IReadOnlyList<string> Cons,
    IReadOnlyList<ConceptScore> Scores, double Total, string Difficulty);

/// <summary>
/// FR-RD1/RD10: proposes 2–3 robot concepts for the goals, sizes each with the optimiser so it passes the physics checks,
/// and ranks them in a weighted comparison matrix. Deterministic: the narrative is added by the model from these numbers.
/// </summary>
public static class RobotConcepts
{
    public static readonly string[] Criteria = ["cost", "speed", "stability", "payload", "difficulty", "reliability"];
    private static readonly Dictionary<string, double> DefaultWeights = new() { ["cost"] = 3, ["speed"] = 2, ["stability"] = 3, ["payload"] = 2, ["difficulty"] = 3, ["reliability"] = 3 };

    public static List<string> Candidates(RobotGoals g)
    {
        var t = (g.Task + " " + g.Terrain).ToLowerInvariant();
        bool Has(params string[] w) => w.Any(t.Contains);
        if (g.Terrain is "air" || Has("fly", "drone", "aerial", "quadcopter")) return ["quadcopter"];
        if (g.Terrain is "water" || Has("underwater", "pool", "rov", "submarine")) return ["rov"];
        if (Has("balanc", "pendulum")) return ["self-balancing", "differential"];
        if (g.Terrain is "table" || (g.Manipulate && Has("desk", "table", "pick", "sort", "fixed")) && !Has("deliver", "move around", "patrol")) return g.Manipulate || Has("pick", "sort", "arm") ? ["arm", "mobile-manipulator"] : ["arm"];
        if (g.Manipulate || Has("pick up", "fetch", "grab", "collect")) return ["mobile-manipulator", "arm", "skid-steer"];
        if (g.Terrain is "stairs" || Has("stairs", "rubble", "rocks")) return ["tracked", "hexapod", "skid-steer"];
        if (g.Terrain is "rough" or "outdoor" || Has("grass", "garden", "outdoor", "gravel", "sand")) return ["skid-steer", "tracked", "ackermann"];
        if (Has("line", "maze", "sumo", "competition", "race")) return ["differential", "skid-steer", "mecanum"];
        if (Has("warehouse", "sideways", "omni", "holonomic")) return ["mecanum", "differential", "omni"];
        if (Has("walk", "legged", "spider", "hexapod")) return ["hexapod", "quadruped", "tracked"];
        return ["differential", "mecanum", "skid-steer"];
    }

    public static List<RobotConcept> Propose(RobotGoals g, int max = 3)
    {
        var kinds = Candidates(g).Take(Math.Clamp(max, 1, 3)).ToList();
        if (kinds.Count < 2 && max >= 2)
        {
            // Offer a contrasting second option where one exists.
            var alt = kinds[0] switch { "quadcopter" => null, "rov" => null, _ => "differential" };
            if (alt is not null && !kinds.Contains(alt)) kinds.Add(alt);
        }
        var concepts = new List<RobotConcept>();
        foreach (var kind in kinds)
        {
            var spec = Apply(RobotPresets.For(kind), g);
            // Size it: optimise for the goal that matters most, keep the original if nothing passes.
            var goal = g.Manipulate && spec.HasArm && spec.Drive is null ? "payload" : g.RunTimeMin is not null ? "runtime" : g.SpeedMps is not null ? "speed" : "balanced";
            try
            {
                var opt = RobotImprove.Optimise(spec, goal);
                if (opt.Feasible > 0) spec = opt.Best;
            }
            catch (ToolException) { }
            var a = RobotPhysics.Analyze(spec);
            concepts.Add(Score(kind, spec, a, g));
        }
        return concepts.OrderByDescending(c => c.Total).ToList();
    }

    private static RobotSpec Apply(RobotSpec s, RobotGoals g)
    {
        s.Purpose = g.Task;
        if (g.PayloadKg > 0) { s.PayloadKg = g.PayloadKg; s.Targets.PayloadKg = g.PayloadKg; }
        if (g.SpeedMps is { } v) s.Targets.SpeedMps = v;
        if (g.RunTimeMin is { } rt) s.Targets.RunTimeMin = rt;
        if (g.SlopeDeg is { } sl) s.Terrain.SlopeDeg = sl;
        switch (g.Terrain)
        {
            case "outdoor": s.Terrain.Surface = "outdoor"; s.Terrain.Crr = Math.Max(s.Terrain.Crr, 0.05); s.Terrain.Mu = Math.Min(s.Terrain.Mu, 0.7); s.Terrain.SlopeDeg = g.SlopeDeg ?? Math.Max(s.Terrain.SlopeDeg, 15); break;
            case "rough": s.Terrain.Surface = "rough"; s.Terrain.Crr = Math.Max(s.Terrain.Crr, 0.08); s.Terrain.StepM = Math.Max(s.Terrain.StepM, 0.02); s.Terrain.SlopeDeg = g.SlopeDeg ?? Math.Max(s.Terrain.SlopeDeg, 20); break;
            case "stairs": s.Terrain.StepM = 0.15; break;
        }
        if (g.MaxSizeM is { } size)
        {
            var k = Math.Min(1, size / Math.Max(s.LengthM, s.WidthM));
            s.LengthM *= k; s.WidthM *= k;
            if (s.Drive is { } d) { if (d.TrackM is { } tr) d.TrackM = tr * k; if (d.WheelbaseM is { } wb) d.WheelbaseM = wb * k; }
            s.Limits.MaxLengthM = size; s.Limits.MaxWidthM = size;
        }
        if (g.Budget is { } b) s.Limits.MaxCost = b;
        if (g.Tools.Contains("3d-printer") && s.Printed.Count == 0 && s.Kind is not ("quadcopter" or "rov"))
            s.Printed.Add(new PrintedPart { Name = s.HasArm && s.Drive is null ? "Arm links and base" : "Chassis plate and mounts", VolumeCm3 = s.LengthM * s.WidthM * 0.004 * 1e6 * 1.5, Material = "pla", InfillPct = 25 });
        s.Validate();
        return s;
    }

    private static RobotConcept Score(string kind, RobotSpec s, RobotAnalysis a, RobotGoals g)
    {
        double W(string c) => g.Weights.TryGetValue(c, out var w) ? Math.Clamp(w, 0, 5) : DefaultWeights[c];
        var cost = RobotPhysics.Cost(s, null);
        var scores = new List<ConceptScore>();
        var budget = g.Budget ?? 150;
        scores.Add(new("cost", Math.Clamp(10 * (1 - cost / (budget * 1.5)), 0, 10), W("cost"), $"≈{cost:0} in priced parts"));
        var speed = a["topSpeed"] ?? 0;
        var wantSpeed = g.SpeedMps ?? 0.5;
        scores.Add(new("speed", s.Kind is "arm" or "hexapod" or "quadruped" ? 3 : Math.Clamp(10 * speed / Math.Max(0.1, wantSpeed * 1.5), 0, 10), W("speed"), speed > 0 ? $"top speed {speed:0.##} m/s" : "not a fast robot"));
        var tip = a["tipAngle"] ?? (s.Kind == "arm" ? 60 : s.Kind is "quadcopter" or "self-balancing" ? 10 : 30);
        scores.Add(new("stability", Math.Clamp(tip / 6, 0, 10), W("stability"), a["tipAngle"] is { } t ? $"tips at {t:0}°" : s.Kind == "self-balancing" ? "needs active balance" : s.Kind == "quadcopter" ? "needs active control" : "statically stable"));
        var payloadOk = a.Checks.Where(c => c.Id is "drive-continuous" or "traction" || c.Id.StartsWith("joint-") || c.Id == "thrust-weight").Select(c => c.MarginPct).DefaultIfEmpty(0).Min();
        scores.Add(new("payload", Math.Clamp(5 + payloadOk / 20, 0, 10) * (g.Manipulate && !s.HasArm ? 0.3 : 1), W("payload"), g.Manipulate && !s.HasArm ? "cannot pick things up" : $"{payloadOk:+0;-0}% margin on the weakest drive/joint check"));
        var difficulty = kind switch { "differential" => 9, "skid-steer" => 8, "tracked" => 6, "ackermann" => 6, "mecanum" => 6, "omni" => 5, "arm" => 6, "mobile-manipulator" => 4, "self-balancing" => 4, "hexapod" => 3, "quadruped" => 2, "quadcopter" => 3, "rov" => 3, _ => 5 };
        var skillBonus = g.Skill switch { "expert" => 2, "intermediate" => 1, _ => 0 };
        var toolPenalty = (kind is "tracked" or "mecanum" or "hexapod" or "quadruped" && !g.Tools.Contains("3d-printer")) ? 2 : 0;
        scores.Add(new("difficulty", Math.Clamp(difficulty + skillBonus - toolPenalty, 0, 10), W("difficulty"), DifficultyText(kind)));
        var reliability = 10 - a.Failed * 2.5 - a.Checks.Count(c => c.Tight) - (kind is "hexapod" or "quadruped" ? 3 : kind is "mecanum" or "quadcopter" ? 1 : 0);
        scores.Add(new("reliability", Math.Clamp(reliability, 0, 10), W("reliability"), a.Failed == 0 ? $"all {a.Checks.Count} checks pass" : $"{a.Failed} check(s) fail"));
        var total = scores.Sum(x => x.Score * x.Weight) / Math.Max(1e-9, scores.Sum(x => x.Weight));
        var (pros, cons) = ProsCons(kind);
        return new RobotConcept(kind, Title(kind), Summary(s), s, a, pros, cons, scores, total, DifficultyText(kind));
    }

    private static string Title(string kind) => kind switch
    {
        "differential" => "2-wheel differential drive", "skid-steer" => "4WD skid-steer", "mecanum" => "Mecanum omnidirectional", "omni" => "3-wheel omni (kiwi) drive",
        "tracked" => "Tracked crawler", "ackermann" => "Car-like (Ackermann steering)", "self-balancing" => "Self-balancing two-wheeler", "arm" => "Desktop robotic arm",
        "mobile-manipulator" => "Mobile manipulator (4WD + arm)", "quadcopter" => "Quadcopter", "rov" => "Underwater ROV", "hexapod" => "Hexapod walker", "quadruped" => "Quadruped walker", _ => kind,
    };

    private static string DifficultyText(string kind) => kind switch
    {
        "differential" => "beginner: few parts, simple code", "skid-steer" => "beginner–intermediate", "tracked" => "intermediate: track tension and sprockets",
        "mecanum" => "intermediate: wheel alignment and kinematics", "omni" => "intermediate", "ackermann" => "intermediate: steering linkage",
        "self-balancing" => "intermediate–advanced: IMU filtering and control tuning", "arm" => "intermediate: inverse kinematics", "mobile-manipulator" => "advanced: two systems together",
        "hexapod" => "advanced: 18 servos, gait code", "quadruped" => "expert: dynamic balance", "quadcopter" => "advanced: flight controller tuning, safety", "rov" => "advanced: waterproofing", _ => "",
    };

    private static (string[] Pros, string[] Cons) ProsCons(string kind) => kind switch
    {
        "differential" => (["cheapest and simplest", "turns on the spot", "easy firmware"], ["caster struggles on rough ground", "only two wheels grip"]),
        "skid-steer" => (["all four wheels grip", "rugged and simple", "good outdoors"], ["tyres scrub when turning (needs torque)", "imprecise odometry"]),
        "mecanum" => (["moves sideways and diagonally", "precise positioning indoors"], ["poor on rough or soft ground", "expensive wheels", "less push"]),
        "omni" => (["holonomic with only three motors"], ["low grip", "indoor only"]),
        "tracked" => (["climbs steps and rubble", "spreads weight on soft ground"], ["slow and power-hungry when turning", "tracks can derail"]),
        "ackermann" => (["efficient and fast", "stable at speed"], ["cannot turn on the spot", "steering linkage to build"]),
        "self-balancing" => (["tiny footprint", "great control-theory project"], ["falls when the power or code fails", "hard to carry payload"]),
        "arm" => (["precise pick-and-place", "fixed base is stable"], ["cannot move around", "servo torque limits payload"]),
        "mobile-manipulator" => (["moves and manipulates"], ["heavy and complex", "arm shifts the centre of gravity"]),
        "quadcopter" => (["goes anywhere, fast"], ["short flight time", "dangerous props", "strict rules in many places"]),
        "rov" => (["explores underwater"], ["waterproofing is hard", "tethered usually"]),
        "hexapod" => (["walks over obstacles", "statically stable gait"], ["18 servos: cost and current", "slow"]),
        "quadruped" => (["agile walking"], ["hard to balance", "expensive"]),
        _ => ([], []),
    };

    private static string Summary(RobotSpec s)
    {
        var parts = new List<string> { $"{s.LengthM * 1000:0}×{s.WidthM * 1000:0} mm, {s.TotalKg:0.##} kg" };
        if (s.Drive is { } d) parts.Add($"{d.DrivenWheels}× {d.Motor?.Name} on Ø{d.WheelDiameterM * 1000:0} mm wheels" + (d.GearRatio != 1 ? $" with {d.GearRatio:0.##}:1 gearing" : ""));
        if (s.Arm is { } arm) parts.Add($"{arm.Links.Count}-DOF arm ({string.Join(", ", arm.Links.Select(l => l.Joint?.Name).Where(n => n is not null).Distinct())})");
        if (s.Rotors is { } r) parts.Add($"{r.Count} rotors, {r.PropDiameterM / 0.0254:0}\" props");
        if (s.Battery is { } b) parts.Add(b.Name);
        return string.Join("; ", parts);
    }

    public static string Markdown(RobotGoals g, IReadOnlyList<RobotConcept> concepts)
    {
        var sb = new StringBuilder($"## Robot concepts for: {g.Task}\n\nTerrain {g.Terrain}, payload {g.PayloadKg * 1000:0} g, skill {g.Skill}, tools {string.Join(", ", g.Tools)}{(g.Budget is { } b ? $", budget {b:0}" : "")}.\n");
        var i = 1;
        foreach (var c in concepts)
        {
            sb.AppendLine($"\n### {i++}. {c.Title} — score {c.Total:0.0}/10{(i == 2 ? " (recommended)" : "")}");
            sb.AppendLine($"{c.Summary}. Difficulty: {c.Difficulty}.");
            sb.AppendLine($"\n- **Pros:** {string.Join("; ", c.Pros)}\n- **Cons:** {string.Join("; ", c.Cons)}");
            sb.AppendLine($"- **Physics:** {(c.Analysis.AllPass ? $"all {c.Analysis.Checks.Count} checks pass" : $"{c.Analysis.Failed} check(s) fail: {string.Join("; ", c.Analysis.Checks.Where(x => !x.Pass).Select(x => x.Title))}")}" +
                (c.Analysis["topSpeed"] is { } v ? $"; top speed {v:0.##} m/s" : "") + (c.Analysis["runTime"] is { } rt ? $"; run time {rt:0} min" : "") + (c.Analysis["reach"] is { } r ? $"; reach {r * 1000:0} mm" : ""));
        }
        sb.AppendLine("\n### Comparison matrix (0–10, weighted)\n");
        sb.AppendLine("| Criterion (weight) | " + string.Join(" | ", concepts.Select(c => c.Title)) + " |");
        sb.AppendLine("|---|" + string.Concat(concepts.Select(_ => "---|")));
        foreach (var crit in Criteria)
        {
            var w = concepts[0].Scores.First(s => s.Criterion == crit).Weight;
            sb.AppendLine($"| {crit} ({w:0.#}) | " + string.Join(" | ", concepts.Select(c => { var s = c.Scores.First(x => x.Criterion == crit); return $"{s.Score:0.#} — {s.Why}"; })) + " |");
        }
        sb.AppendLine("| **Total** | " + string.Join(" | ", concepts.Select(c => $"**{c.Total:0.0}**")) + " |");
        sb.AppendLine($"\n**Recommendation:** {concepts[0].Title}. Each concept is already sized so its checks pass where the catalogue allows; create a project from one with robot_concepts (create) or the Robots page.");
        return sb.ToString();
    }

    /// <summary>FR-RD8: explains a design part by part at beginner or expert level, from the spec and the physics (no model needed).</summary>
    public static string Explain(RobotSpec s, RobotAnalysis a, string level)
    {
        var expert = level.Equals("expert", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder($"## How this robot works ({(expert ? "expert" : "beginner")} level)\n");
        sb.AppendLine($"\n**What it is:** {Title(s.Kind).ToLowerInvariant()}{(s.Purpose is { Length: > 0 } p ? $" for {p}" : "")}, {s.TotalKg:0.##} kg.");
        var dof = (s.Drive is not null ? (s.Kind is "mecanum" or "omni" ? 3 : s.Kind == "ackermann" ? 2 : 2) : 0) + (s.Arm?.Links.Count ?? 0) + (s.Kind == "quadcopter" ? 4 : 0) + (s.Legs is { } lg ? lg.Count * lg.ServosPerLeg : 0);
        sb.AppendLine($"\n**Degrees of freedom:** {dof}" + (s.Drive is not null ? (s.Kind is "mecanum" or "omni" ? " (drives forward, sideways and turns independently)" : " (forward/back and turning; it cannot slide sideways)") : "") + (s.Arm is { } arm ? $"; the arm adds {arm.Links.Count} joints" : "") + ".");
        sb.AppendLine("\n**Parts and why they are there:**");
        if (s.Drive is { } d)
        {
            sb.AppendLine($"- **Drive motors ({d.DrivenWheels}× {d.Motor?.Name}):** turn the wheels. " + (expert
                ? $"Stall {d.Motor?.StallTorqueNm:0.###} N·m, free {d.Motor?.FreeRpm:0} rpm; at the wheel {d.Motor!.StallTorqueNm * d.GearRatio * d.Efficiency:0.###} N·m stall, operating on the linear T–ω line."
                : "Their gearbox trades speed for strength so the robot can climb and carry weight."));
            sb.AppendLine($"- **Wheels (Ø{d.WheelDiameterM * 1000:0} mm):** " + (expert ? $"r = {d.WheelDiameterM / 2 * 1000:0} mm sets force = torque / r and speed = ω·r." : "bigger wheels go faster and roll over bumps, smaller wheels push harder."));
            if (d.Wheels == 2 && s.Kind != "self-balancing") sb.AppendLine("- **Caster:** a free-rolling third contact that holds the body up without steering.");
        }
        if (s.Battery is { } b) sb.AppendLine($"- **Battery ({b.Name}):** stores {b.VoltageV * b.CapacityAh:0.#} Wh. " + (expert ? $"Usable {b.UsableFraction * 100:0}% to protect the cells; peak current {(b.MaxCurrentA is { } mx ? $"{mx:0} A" : "unknown")}." : "It is the heaviest part, so it sits low to keep the robot from tipping."));
        if (s.Arm is { } am)
            foreach (var l in am.Links)
                sb.AppendLine($"- **{(l.Name.Length > 0 ? l.Name : "Arm link")}** ({l.Axis}, {l.LengthM * 1000:0} mm, {l.Joint?.Name}): " + (l.Axis == "yaw" ? "swings the arm left and right." : expert ? $"pitch joint, range {l.MinDeg:0}°…{l.MaxDeg:0}°." : "lifts everything beyond it, so it needs the most torque nearer the base."));
        foreach (var m in s.Mechanisms) sb.AppendLine($"- **{m.Choice}** ({m.Area}): {m.Reason}");
        sb.AppendLine("\n**Load paths:** " + (s.Kind == "arm"
            ? "the payload's weight pulls down at the gripper; each joint resists it as a torque, largest at the shoulder; the base carries it all into the table."
            : "the weight goes from the battery and boards into the chassis plate, through the motor mounts and axles into the wheels and the ground. Drive thrust goes the other way: motor → wheel → tyre grip."));
        var weak = RobotImprove.Bottlenecks(a);
        sb.AppendLine("\n**Trade-offs and weak points:** " + (weak.Count == 0 ? "no check is tight; the design has margin everywhere it was checked." : string.Join("; ", weak.Take(4).Select(w => w.Problem)) + "."));
        if (!expert) sb.AppendLine("\n_Ask for the expert level for the equations and numbers behind each part._");
        else sb.AppendLine("\n_The full working is in robot_analyze; each number above comes from the same deterministic code._");
        return sb.ToString();
    }
}
