using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;

namespace Jarvis.Infrastructure.Robotics;

/// <summary>
/// Section 9.12–9.15: the mechanical side of a robot project, stored in the hardware design (<see cref="HwDesign.Robot"/>)
/// so it is versioned with the electronics. Every quantity is SI: metres, kilograms, newton-metres, volts, amps, amp-hours.
/// Calculations are never stored here; they are re-run from this spec whenever it changes (FR-PH5).
/// </summary>
public sealed class RobotSpec
{
    /// <summary>differential, skid-steer, mecanum, omni, tracked, ackermann, self-balancing, arm, mobile-manipulator, quadcopter, rov, hexapod, quadruped.</summary>
    public string Kind { get; set; } = "differential";
    public string? Purpose { get; set; }

    /// <summary>Overall size of the chassis (m).</summary>
    public double LengthM { get; set; } = 0.20;
    public double WidthM { get; set; } = 0.15;
    public double HeightM { get; set; } = 0.08;
    /// <summary>Height of the centre of gravity above the ground (m). Null = estimated from the mass items.</summary>
    public double? CogHeightM { get; set; }

    /// <summary>Everything that has mass (frame, battery, motors, boards…). Positions are optional (m, from the chassis centre at ground level).</summary>
    public List<MassItem> Masses { get; set; } = [];
    public double PayloadKg { get; set; }

    public DriveSpec? Drive { get; set; }
    public BatterySpec? Battery { get; set; }
    /// <summary>Average power drawn by the controller, sensors and radios (W).</summary>
    public double ElectronicsW { get; set; } = 2;
    public TerrainSpec Terrain { get; set; } = new();
    public TargetSpec Targets { get; set; } = new();
    public ArmSpec? Arm { get; set; }
    public RotorSpec? Rotors { get; set; }
    public RovSpec? Rov { get; set; }
    public LegSpec? Legs { get; set; }
    public List<BeamSpec> Beams { get; set; } = [];
    public List<PrintedPart> Printed { get; set; } = [];
    /// <summary>Mechanical BOM items that are not in <see cref="Masses"/> (screws, bearings, tyres…).</summary>
    public List<MechItem> Hardware { get; set; } = [];
    /// <summary>FR-RD3: mechanisms chosen and why.</summary>
    public List<Mechanism> Mechanisms { get; set; } = [];
    public SafetySpec Safety { get; set; } = new();
    public LimitSpec Limits { get; set; } = new();
    /// <summary>Safety factor applied to every required torque/force/stress (FR-PH1, editable).</summary>
    public double SafetyFactor { get; set; } = 1.5;
    public string? Notes { get; set; }

    public static readonly string[] Kinds = ["differential", "skid-steer", "mecanum", "omni", "tracked", "ackermann", "self-balancing", "arm", "mobile-manipulator", "quadcopter", "rov", "hexapod", "quadruped"];
    public static readonly string[] Wheeled = ["differential", "skid-steer", "mecanum", "omni", "tracked", "ackermann", "self-balancing", "mobile-manipulator"];

    public bool IsWheeled => Wheeled.Contains(Kind);
    public bool HasArm => Arm is { Links.Count: > 0 };

    /// <summary>Frame, boards, wheels… (<see cref="Masses"/>). Drive motors, arm joints, rotors, leg servos and the battery are added from their own specs: do not list them twice.</summary>
    public double StructureKg => Masses.Sum(m => m.Kg * m.Qty);
    public double ArmKg => Arm?.Links.Sum(l => l.MassKg + (l.Joint?.MassKg ?? 0)) + (Arm?.GripperKg ?? 0) ?? 0;
    public double ActuatorKg =>
        (Drive?.Motor?.MassKg ?? 0) * (Drive?.DrivenWheels ?? 0)
        + (Rotors is { } r ? r.MotorKg * r.Count : 0)
        + (Legs is { } l ? (l.Servo?.MassKg ?? 0) * l.Count * l.ServosPerLeg : 0);
    /// <summary>Robot mass without payload (arm links count only for mobile robots; a fixed arm's own mass sits on its base).</summary>
    public double EmptyKg => StructureKg + ActuatorKg + (Kind == "arm" ? 0 : ArmKg) + (Battery?.MassKg ?? 0);
    public double TotalKg => EmptyKg + PayloadKg;

    /// <summary>Centre-of-gravity height: given, else from positioned mass items, else 40% of the body height.</summary>
    public double CogM
    {
        get
        {
            if (CogHeightM is { } h) return h;
            var placed = Masses.Where(m => m.Z is not null).ToList();
            if (placed.Count > 0 && placed.Sum(m => m.Kg * m.Qty) > 0.5 * StructureKg)
            {
                var mass = placed.Sum(m => m.Kg * m.Qty);
                var batt = Battery?.MassKg ?? 0;
                return (placed.Sum(m => m.Kg * m.Qty * m.Z!.Value) + batt * (Battery?.Z ?? HeightM * 0.3) + PayloadKg * HeightM) / (mass + batt + PayloadKg);
            }
            return HeightM * 0.4 + (Drive?.WheelDiameterM ?? 0) * 0.25;
        }
    }

    public static readonly JsonSerializerOptions Json = HwDesign.Json;
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public RobotSpec Clone() => JsonSerializer.Deserialize<RobotSpec>(ToJson(), Json)!;

    public static RobotSpec Parse(string json)
    {
        try { return JsonSerializer.Deserialize<RobotSpec>(json, Json) ?? new RobotSpec(); }
        catch (JsonException ex) { throw new ToolException("The robot spec is not valid JSON: " + ex.Message); }
    }

    /// <summary>JSON merge patch (RFC 7386): objects merge, arrays and values replace, null removes.</summary>
    public RobotSpec Patch(JsonObject patch)
    {
        var node = JsonNode.Parse(ToJson())!.AsObject();
        Merge(node, patch);
        RobotSpec result;
        try { result = node.Deserialize<RobotSpec>(Json) ?? new RobotSpec(); }
        catch (JsonException ex) { throw new ToolException("The patch does not fit the robot spec: " + ex.Message); }
        result.Validate();
        return result;
    }

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch.ToList())
        {
            // Accept either case for keys (the model writes camelCase, people sometimes PascalCase).
            var existing = target.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Key ?? JsonNamingPolicy.CamelCase.ConvertName(key);
            if (value is null) { target.Remove(existing); continue; }
            if (value is JsonObject po && target[existing] is JsonObject to) Merge(to, po);
            else target[existing] = value.DeepClone();
        }
    }

    /// <summary>Rejects specs the physics cannot work with, with a message the model can act on.</summary>
    public void Validate()
    {
        var errors = new List<string>();
        if (!Kinds.Contains(Kind)) errors.Add($"kind must be one of: {string.Join(", ", Kinds)}");
        if (LengthM <= 0 || WidthM <= 0 || HeightM <= 0 || LengthM > 10 || WidthM > 10 || HeightM > 10) errors.Add("lengthM, widthM and heightM must be between 0 and 10 m");
        if (Masses.Any(m => m.Kg < 0 || m.Qty < 1)) errors.Add("masses need kg ≥ 0 and qty ≥ 1");
        if (PayloadKg < 0) errors.Add("payloadKg must be ≥ 0");
        if (SafetyFactor is < 1 or > 5) errors.Add("safetyFactor must be between 1 and 5");
        if (Drive is { } d)
        {
            if (d.WheelDiameterM is <= 0 or > 2) errors.Add("drive.wheelDiameterM must be between 0 and 2 m");
            if (d.DrivenWheels < 1 || d.Wheels < d.DrivenWheels) errors.Add("drive.drivenWheels must be ≥ 1 and ≤ drive.wheels");
            if (d.GearRatio <= 0 || d.Efficiency is <= 0 or > 1) errors.Add("drive.gearRatio must be > 0 and drive.efficiency between 0 and 1");
            if (d.Motor is null) errors.Add("drive.motor is required (pick one from the motor catalogue or give voltageV, freeRpm, stallTorqueNm and stallCurrentA)");
            else ValidateMotor(d.Motor, "drive.motor", errors);
        }
        if (Battery is { } b && (b.VoltageV <= 0 || b.CapacityAh <= 0)) errors.Add("battery.voltageV and battery.capacityAh must be > 0");
        if (Arm is { } a)
            for (var i = 0; i < a.Links.Count; i++)
            {
                if (a.Links[i].LengthM is <= 0 or > 5) errors.Add($"arm.links[{i}].lengthM must be between 0 and 5 m");
                if (a.Links[i].Joint is { } j) ValidateMotor(j, $"arm.links[{i}].joint", errors);
            }
        if (Terrain.Mu <= 0 || Terrain.Crr < 0) errors.Add("terrain.mu must be > 0 and terrain.crr ≥ 0");
        foreach (var beam in Beams)
            if (Materials.Get(beam.Material) is null) errors.Add($"beam '{beam.Name}': unknown material '{beam.Material}' (use {string.Join(", ", Materials.All.Select(m => m.Key))})");
        foreach (var p in Printed)
            if (Materials.Get(p.Material) is null) errors.Add($"printed part '{p.Name}': unknown material '{p.Material}'");
        if (errors.Count > 0) throw new ToolException("Robot spec: " + string.Join("; ", errors) + ".");
    }

    private static void ValidateMotor(MotorSpec m, string at, List<string> errors)
    {
        if (m.VoltageV <= 0 || m.StallTorqueNm <= 0) errors.Add($"{at} needs voltageV and stallTorqueNm > 0");
        if (m.Type != "servo" && m.FreeRpm <= 0) errors.Add($"{at} needs freeRpm > 0");
    }
}

public sealed class MassItem
{
    public string Name { get; set; } = "";
    public double Kg { get; set; }
    public int Qty { get; set; } = 1;
    /// <summary>Optional position (m) from the chassis centre: x forward, z up from the ground.</summary>
    public double? X { get; set; }
    public double? Z { get; set; }
}

public sealed class DriveSpec
{
    public double WheelDiameterM { get; set; } = 0.065;
    public int Wheels { get; set; } = 2;
    public int DrivenWheels { get; set; } = 2;
    /// <summary>Distance between left and right wheel centres (m). Null = body width.</summary>
    public double? TrackM { get; set; }
    /// <summary>Distance between front and rear axles or wheel/caster contacts (m). Null = 70% of the body length.</summary>
    public double? WheelbaseM { get; set; }
    public MotorSpec? Motor { get; set; }
    /// <summary>Extra gearing after the motor's own gearbox (belts, gears). 1 = direct.</summary>
    public double GearRatio { get; set; } = 1;
    /// <summary>Drivetrain efficiency after the motor output (0–1).</summary>
    public double Efficiency { get; set; } = 0.85;
    /// <summary>Ackermann: maximum steering angle (degrees).</summary>
    public double? MaxSteerDeg { get; set; }
    /// <summary>Rubber, foam, plastic, track…: informs the friction defaults.</summary>
    public string? Tyre { get; set; }
}

/// <summary>A DC gear motor, servo or brushless motor described by its datasheet (at the output shaft, after its own gearbox).</summary>
public sealed class MotorSpec
{
    public string Name { get; set; } = "";
    /// <summary>dc, servo, stepper or bldc.</summary>
    public string Type { get; set; } = "dc";
    public double VoltageV { get; set; }
    public double FreeRpm { get; set; }
    public double StallTorqueNm { get; set; }
    /// <summary>Continuous (rated) torque; null = 40% of stall (assumption shown in the working).</summary>
    public double? RatedTorqueNm { get; set; }
    public double StallCurrentA { get; set; }
    public double FreeCurrentA { get; set; }
    public double MassKg { get; set; }
    public double? Price { get; set; }
    /// <summary>Thermal resistance winding → air (K/W); null = estimated from the motor mass.</summary>
    public double? ThermalKPerW { get; set; }
    /// <summary>Servo: maximum speed (s per 60°).</summary>
    public double? SecPer60 { get; set; }

    /// <summary>Continuous torque: given, else 60% of stall for servos and 40% for DC/brushless gear motors.</summary>
    public double Rated => RatedTorqueNm ?? StallTorqueNm * RatedFraction;
    public double RatedFraction => Type == "servo" ? 0.6 : 0.4;
    public double ResistanceOhm => StallCurrentA > 0 ? VoltageV / StallCurrentA : 0;
    public double FreeRadS => Type == "servo" && SecPer60 is { } s ? Math.PI / 3 / s : FreeRpm * 2 * Math.PI / 60;
}

public sealed class BatterySpec
{
    public string Name { get; set; } = "";
    public double VoltageV { get; set; } = 7.4;
    public double CapacityAh { get; set; } = 1.0;
    /// <summary>lipo, li-ion, nimh, lifepo4, lead-acid, alkaline.</summary>
    public string Chemistry { get; set; } = "lipo";
    public double MassKg { get; set; } = 0.06;
    /// <summary>Maximum continuous discharge current (A).</summary>
    public double? MaxCurrentA { get; set; }
    /// <summary>Usable fraction of the capacity (protects the cells).</summary>
    public double UsableFraction { get; set; } = 0.8;
    public double? Z { get; set; }
    public double? Price { get; set; }
}

public sealed class TerrainSpec
{
    /// <summary>indoor, outdoor, grass, gravel, sand, stairs, water, air.</summary>
    public string Surface { get; set; } = "indoor";
    /// <summary>Rolling-resistance coefficient.</summary>
    public double Crr { get; set; } = 0.02;
    /// <summary>Tyre–ground friction coefficient.</summary>
    public double Mu { get; set; } = 0.8;
    public double SlopeDeg { get; set; } = 10;
    /// <summary>Highest step/obstacle the robot must climb (m).</summary>
    public double StepM { get; set; }
}

public sealed class TargetSpec
{
    public double SpeedMps { get; set; } = 0.5;
    public double AccelMps2 { get; set; } = 0.5;
    public double RunTimeMin { get; set; } = 30;
    /// <summary>Fraction of the mission time the drive motors are working (0–1).</summary>
    public double Duty { get; set; } = 0.6;
    public double? ReachM { get; set; }
    public double? PayloadKg { get; set; }
    public double? TurnRadiusM { get; set; }
}

public sealed class ArmSpec
{
    /// <summary>Links from the base out. Joints are pitch (lift against gravity) unless axis = "yaw".</summary>
    public List<ArmLink> Links { get; set; } = [];
    public double GripperKg { get; set; } = 0.05;
    /// <summary>parallel, claw, vacuum, soft, magnet.</summary>
    public string Gripper { get; set; } = "claw";
    /// <summary>Base footprint radius (m) for the arm-tipping check.</summary>
    public double? BaseRadiusM { get; set; }
    public double? BaseKg { get; set; }
    /// <summary>Height of the shoulder joint above the ground/table (m).</summary>
    public double BaseHeightM { get; set; } = 0.08;
}

public sealed class ArmLink
{
    public string Name { get; set; } = "";
    public double LengthM { get; set; }
    public double MassKg { get; set; }
    /// <summary>pitch, yaw or roll.</summary>
    public string Axis { get; set; } = "pitch";
    public double MinDeg { get; set; } = -90;
    public double MaxDeg { get; set; } = 90;
    /// <summary>The actuator that drives this link (at its inner end).</summary>
    public MotorSpec? Joint { get; set; }
    /// <summary>Gear ratio between the actuator and the joint.</summary>
    public double GearRatio { get; set; } = 1;
}

public sealed class RotorSpec
{
    public int Count { get; set; } = 4;
    public double PropDiameterM { get; set; } = 0.254;
    /// <summary>Static thrust per rotor at full throttle (N), from the motor/prop test table.</summary>
    public double MaxThrustN { get; set; } = 8;
    /// <summary>Propeller figure of merit (0.5–0.75).</summary>
    public double FigureOfMerit { get; set; } = 0.6;
    public double MotorEfficiency { get; set; } = 0.8;
    public double MotorKg { get; set; } = 0.05;
}

public sealed class RovSpec
{
    /// <summary>Displaced volume of the hull and buoyant parts (litres).</summary>
    public double VolumeL { get; set; } = 3;
    public bool SaltWater { get; set; }
    public double FrontalAreaM2 { get; set; } = 0.03;
    public double DragCoefficient { get; set; } = 1.0;
    public int Thrusters { get; set; } = 2;
    public double ThrustPerThrusterN { get; set; } = 10;
    public double ThrusterW { get; set; } = 60;
}

public sealed class LegSpec
{
    public int Count { get; set; } = 6;
    /// <summary>Legs on the ground at once (3 for a tripod or crawl gait).</summary>
    public int Stance { get; set; } = 3;
    public double FemurM { get; set; } = 0.08;
    public double TibiaM { get; set; } = 0.12;
    /// <summary>Horizontal distance from the body centre to a foot (m).</summary>
    public double FootRadiusM { get; set; } = 0.18;
    public MotorSpec? Servo { get; set; }
    public int ServosPerLeg { get; set; } = 3;
}

/// <summary>A structural member checked for bending stress, deflection and vibration (cantilever with an end load).</summary>
public sealed class BeamSpec
{
    public string Name { get; set; } = "";
    public string Material { get; set; } = "pla";
    public double LengthM { get; set; } = 0.1;
    /// <summary>rect, tube (round), square-tube, rod.</summary>
    public string Section { get; set; } = "rect";
    /// <summary>Width (or outer diameter) of the section (m).</summary>
    public double WidthM { get; set; } = 0.02;
    /// <summary>Height of a rectangular section (m).</summary>
    public double HeightM { get; set; } = 0.005;
    /// <summary>Wall thickness of tubes (m).</summary>
    public double WallM { get; set; } = 0.002;
    /// <summary>End load (N). Null = taken from the robot (arm payload or wheel load) by the analysis.</summary>
    public double? LoadN { get; set; }
    /// <summary>Mass carried at the free end (kg) for the vibration check.</summary>
    public double? TipKg { get; set; }
}

public sealed class PrintedPart
{
    public string Name { get; set; } = "";
    public double VolumeCm3 { get; set; }
    public string Material { get; set; } = "pla";
    public double InfillPct { get; set; } = 25;
    public int Qty { get; set; } = 1;
}

public sealed class MechItem
{
    public string Name { get; set; } = "";
    public int Qty { get; set; } = 1;
    public double? Price { get; set; }
    public string? Notes { get; set; }
}

public sealed class Mechanism
{
    /// <summary>drivetrain, gearing, belt, lead-screw, linkage, bearing, suspension, gripper, chassis.</summary>
    public string Area { get; set; } = "";
    public string Choice { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class SafetySpec
{
    public bool EStop { get; set; }
    public bool BatteryStrapped { get; set; }
    public bool Fused { get; set; }
    /// <summary>Gears, belts, props and grippers are covered.</summary>
    public bool Guards { get; set; }
    /// <summary>Software speed limit (m/s), if any.</summary>
    public double? SpeedLimitMps { get; set; }
    public bool EdgesDeburred { get; set; }
}

public sealed class LimitSpec
{
    public double? MaxMassKg { get; set; }
    public double? MaxCost { get; set; }
    public double? MaxLengthM { get; set; }
    public double? MaxWidthM { get; set; }
}

/// <summary>Material properties for strength, stiffness and mass (typical values; printed parts are derated for layer adhesion).</summary>
public sealed record Material(string Key, string Name, double DensityKgM3, double YoungsGPa, double YieldMPa, bool Printed, double PricePerKg, string Note);

public static class Materials
{
    public static IReadOnlyList<Material> All { get; } =
    [
        new("pla", "PLA (3D printed)", 1240, 3.5, 50, true, 20, "stiff, easy to print, creeps above ~50 °C; layers are the weak direction"),
        new("petg", "PETG (3D printed)", 1270, 2.1, 45, true, 22, "tougher than PLA, better for snap fits and outdoor parts"),
        new("abs", "ABS (3D printed)", 1040, 2.2, 40, true, 22, "heat resistant, needs an enclosure to print"),
        new("nylon", "Nylon / PA (3D printed)", 1140, 1.8, 50, true, 45, "tough and wear-resistant for gears; absorbs moisture"),
        new("tpu", "TPU (3D printed)", 1210, 0.03, 8, true, 35, "flexible: tyres, bumpers, soft grippers"),
        new("acrylic", "Acrylic (laser cut)", 1180, 3.2, 70, false, 12, "brittle: avoid small radii and screw clamping stress"),
        new("plywood", "Plywood (laser cut)", 600, 8, 30, false, 8, "light and cheap; seal against moisture"),
        new("aluminium", "Aluminium 6061-T6", 2700, 69, 276, false, 10, "extrusions and plates; deburr cut edges"),
        new("steel", "Mild steel", 7850, 200, 250, false, 3, "heavy; use for shafts and small brackets"),
        new("carbon", "Carbon-fibre plate", 1550, 70, 600, false, 120, "very stiff and light; conductive (insulate wiring)"),
    ];

    public static Material? Get(string? key) => key is null ? null : All.FirstOrDefault(m => m.Key.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase));
    /// <summary>Strength knock-down for printed parts (layer adhesion, voids): stress limits use yield × this.</summary>
    public const double PrintDerate = 0.5;
}

/// <summary>Typical catalogue motors, servos and batteries (datasheet values; verify against the exact part you buy).</summary>
public static class RobotParts
{
    private const double KgCm = 0.0980665;

    public static IReadOnlyList<MotorSpec> Motors { get; } =
    [
        new() { Name = "N20 6V 300rpm gear motor", Type = "dc", VoltageV = 6, FreeRpm = 300, StallTorqueNm = 0.9 * KgCm * 1.0, StallCurrentA = 0.75, FreeCurrentA = 0.06, MassKg = 0.010, Price = 4 },
        new() { Name = "N20 6V 100rpm gear motor", Type = "dc", VoltageV = 6, FreeRpm = 100, StallTorqueNm = 2.4 * KgCm, StallCurrentA = 0.75, FreeCurrentA = 0.06, MassKg = 0.010, Price = 4 },
        new() { Name = "TT yellow gear motor 1:48", Type = "dc", VoltageV = 6, FreeRpm = 200, StallTorqueNm = 0.8 * KgCm, StallCurrentA = 1.5, FreeCurrentA = 0.15, MassKg = 0.030, Price = 2 },
        new() { Name = "JGA25-370 12V 280rpm", Type = "dc", VoltageV = 12, FreeRpm = 280, StallTorqueNm = 4.4 * KgCm, StallCurrentA = 2.1, FreeCurrentA = 0.1, MassKg = 0.095, Price = 9 },
        new() { Name = "JGA25-370 12V 130rpm", Type = "dc", VoltageV = 12, FreeRpm = 130, StallTorqueNm = 9.5 * KgCm, StallCurrentA = 2.1, FreeCurrentA = 0.1, MassKg = 0.095, Price = 9 },
        new() { Name = "Pololu 37D 12V 50:1 (200rpm)", Type = "dc", VoltageV = 12, FreeRpm = 200, StallTorqueNm = 21 * KgCm, StallCurrentA = 5.5, FreeCurrentA = 0.2, MassKg = 0.190, Price = 40 },
        new() { Name = "Pololu 37D 12V 100:1 (100rpm)", Type = "dc", VoltageV = 12, FreeRpm = 100, StallTorqueNm = 40 * KgCm, StallCurrentA = 5.5, FreeCurrentA = 0.2, MassKg = 0.205, Price = 40 },
        new() { Name = "GM25 12V 60rpm worm", Type = "dc", VoltageV = 12, FreeRpm = 60, StallTorqueNm = 30 * KgCm, StallCurrentA = 1.8, FreeCurrentA = 0.1, MassKg = 0.150, Price = 12 },
        new() { Name = "775 24V + 1:20 gearbox (~600rpm)", Type = "dc", VoltageV = 24, FreeRpm = 600, StallTorqueNm = 6.0, StallCurrentA = 30, FreeCurrentA = 1.0, MassKg = 0.75, Price = 35 },
        new() { Name = "SG90 micro servo", Type = "servo", VoltageV = 5, StallTorqueNm = 1.8 * KgCm, StallCurrentA = 0.65, FreeCurrentA = 0.01, MassKg = 0.009, SecPer60 = 0.1, Price = 2 },
        new() { Name = "MG90S metal-gear micro servo", Type = "servo", VoltageV = 5, StallTorqueNm = 2.2 * KgCm, StallCurrentA = 0.7, FreeCurrentA = 0.01, MassKg = 0.0136, SecPer60 = 0.1, Price = 4 },
        new() { Name = "MG996R servo", Type = "servo", VoltageV = 6, StallTorqueNm = 11 * KgCm, StallCurrentA = 2.5, FreeCurrentA = 0.01, MassKg = 0.055, SecPer60 = 0.17, Price = 6 },
        new() { Name = "DS3218 20kg servo", Type = "servo", VoltageV = 6.8, StallTorqueNm = 21.5 * KgCm, StallCurrentA = 3.0, FreeCurrentA = 0.01, MassKg = 0.060, SecPer60 = 0.14, Price = 15 },
        new() { Name = "DS5160 60kg servo", Type = "servo", VoltageV = 8.4, StallTorqueNm = 65 * KgCm, StallCurrentA = 6.0, FreeCurrentA = 0.02, MassKg = 0.150, SecPer60 = 0.15, Price = 40 },
    ];

    public static IReadOnlyList<BatterySpec> Batteries { get; } =
    [
        new() { Name = "4×AA NiMH 2000mAh", VoltageV = 4.8, CapacityAh = 2.0, Chemistry = "nimh", MassKg = 0.12, MaxCurrentA = 4, Price = 10 },
        new() { Name = "2S LiPo 1000mAh 20C", VoltageV = 7.4, CapacityAh = 1.0, Chemistry = "lipo", MassKg = 0.06, MaxCurrentA = 20, Price = 12 },
        new() { Name = "2S LiPo 2200mAh 25C", VoltageV = 7.4, CapacityAh = 2.2, Chemistry = "lipo", MassKg = 0.12, MaxCurrentA = 55, Price = 18 },
        new() { Name = "2S 18650 Li-ion 3000mAh", VoltageV = 7.2, CapacityAh = 3.0, Chemistry = "li-ion", MassKg = 0.095, MaxCurrentA = 10, Price = 14 },
        new() { Name = "3S LiPo 2200mAh 25C", VoltageV = 11.1, CapacityAh = 2.2, Chemistry = "lipo", MassKg = 0.18, MaxCurrentA = 55, Price = 22 },
        new() { Name = "3S LiPo 5000mAh 30C", VoltageV = 11.1, CapacityAh = 5.0, Chemistry = "lipo", MassKg = 0.40, MaxCurrentA = 150, Price = 45 },
        new() { Name = "3S 18650 Li-ion 6000mAh (3S2P)", VoltageV = 10.8, CapacityAh = 6.0, Chemistry = "li-ion", MassKg = 0.29, MaxCurrentA = 20, Price = 35 },
        new() { Name = "4S LiPo 5000mAh 30C", VoltageV = 14.8, CapacityAh = 5.0, Chemistry = "lipo", MassKg = 0.55, MaxCurrentA = 150, Price = 60 },
        new() { Name = "6S LiFePO4 10Ah", VoltageV = 19.2, CapacityAh = 10, Chemistry = "lifepo4", MassKg = 1.6, MaxCurrentA = 30, Price = 110 },
    ];

    public static MotorSpec? Motor(string? name) => Find(Motors, name, m => m.Name);
    public static BatterySpec? Battery(string? name) => Find(Batteries, name, b => b.Name);

    private static T? Find<T>(IEnumerable<T> items, string? name, Func<T, string> key) where T : class
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim();
        return items.FirstOrDefault(i => key(i).Equals(n, StringComparison.OrdinalIgnoreCase))
            ?? items.FirstOrDefault(i => key(i).Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Copies a catalogue entry so a spec can change it without touching the catalogue.</summary>
    public static MotorSpec Copy(MotorSpec m) => JsonSerializer.Deserialize<MotorSpec>(JsonSerializer.Serialize(m, RobotSpec.Json), RobotSpec.Json)!;
    public static BatterySpec Copy(BatterySpec b) => JsonSerializer.Deserialize<BatterySpec>(JsonSerializer.Serialize(b, RobotSpec.Json), RobotSpec.Json)!;

    public static string CatalogMarkdown()
    {
        var sb = new System.Text.StringBuilder("| Motor | Type | V | Free rpm | Stall torque | Stall A | Mass |\n|---|---|---|---|---|---|---|\n");
        foreach (var m in Motors)
            sb.AppendLine($"| {m.Name} | {m.Type} | {m.VoltageV:0.#} | {(m.Type == "servo" ? $"{60 / ((m.SecPer60 ?? 0.2) * 6):0} (no load)" : m.FreeRpm.ToString("0"))} | {m.StallTorqueNm / KgCm:0.#} kg·cm | {m.StallCurrentA:0.##} | {m.MassKg * 1000:0} g |");
        sb.AppendLine("\n| Battery | V | Ah | Max A | Mass |\n|---|---|---|---|---|");
        foreach (var b in Batteries) sb.AppendLine($"| {b.Name} | {b.VoltageV:0.#} | {b.CapacityAh:0.##} | {b.MaxCurrentA:0} | {b.MassKg * 1000:0} g |");
        return sb.ToString();
    }
}
