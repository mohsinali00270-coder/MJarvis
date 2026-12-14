using System.Text;
using Jarvis.Infrastructure.Electronics;

namespace Jarvis.Infrastructure.Robotics;

public enum CheckRule { AtLeast, AtMost }

/// <summary>One line of working: formula, values substituted, result (FR-PH1).</summary>
public sealed record PhysStep(string Area, string Label, string Formula, string Substituted, string Result);

/// <summary>FR-PH3: a requirement against what the chosen parts provide, with the margin in percent.</summary>
public sealed record RobotCheck(string Id, string Area, string Title, double Need, double Have, string Unit, CheckRule Rule, string Advice)
{
    /// <summary>Positive = spare capacity, negative = short by that much.</summary>
    public double MarginPct => Rule == CheckRule.AtLeast
        ? (Need <= 0 ? 100 : (Have / Need - 1) * 100)
        : (Have <= 0 ? 100 : (Need / Have - 1) * 100);
    public bool Pass => Rule == CheckRule.AtLeast ? Have >= Need - 1e-12 : Have <= Need + 1e-12;
    /// <summary>Passes with less than 15% spare: worth watching.</summary>
    public bool Tight => Pass && MarginPct < 15;
}

public sealed record RobotMetric(string Id, string Label, double Value, string Unit);

/// <summary>Everything the physics knows about a design: working, checks, key numbers, warnings and assumptions.</summary>
public sealed class RobotAnalysis
{
    public required RobotSpec Spec { get; init; }
    public List<PhysStep> Steps { get; } = [];
    public List<RobotCheck> Checks { get; } = [];
    public List<RobotMetric> Metrics { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Assumptions { get; } = [];
    /// <summary>Power per subsystem (W, average over the mission).</summary>
    public Dictionary<string, double> Power { get; } = [];

    public int Failed => Checks.Count(c => !c.Pass);
    public bool AllPass => Failed == 0;
    public double? this[string id] => Metrics.FirstOrDefault(m => m.Id == id)?.Value;
    public RobotCheck? Check(string id) => Checks.FirstOrDefault(c => c.Id == id);

    public string ToMarkdown(bool working = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Physics check — {Spec.Kind}, {Spec.TotalKg:0.###} kg with payload");
        sb.AppendLine(Failed == 0 ? $"\n**All {Checks.Count} checks pass.**" : $"\n**{Failed} of {Checks.Count} checks fail.**");
        sb.AppendLine("\n| Check | Needed | Available | Margin | Result |\n|---|---|---|---|---|");
        foreach (var c in Checks.OrderBy(c => c.Pass).ThenBy(c => c.MarginPct))
            sb.AppendLine($"| {c.Title} | {(c.Rule == CheckRule.AtMost ? "≤ " : "")}{Eng.Format(c.Need, c.Unit)} | {Eng.Format(c.Have, c.Unit)} | {c.MarginPct:+0;-0}% | {(c.Pass ? c.Tight ? "PASS (tight)" : "PASS" : "**FAIL**")} |");
        foreach (var c in Checks.Where(c => !c.Pass || c.Tight)) sb.AppendLine($"\n- **{c.Title}:** {c.Advice}");
        if (Metrics.Count > 0)
        {
            sb.AppendLine("\n| Key number | Value |\n|---|---|");
            foreach (var m in Metrics) sb.AppendLine($"| {m.Label} | {Eng.Format(m.Value, m.Unit)} |");
        }
        if (Power.Count > 0)
        {
            sb.AppendLine("\n**Average power per subsystem:** " + string.Join(", ", Power.Select(p => $"{p.Key} {p.Value:0.##} W")) + $" (total {Power.Values.Sum():0.##} W)");
        }
        foreach (var w in Warnings) sb.AppendLine($"\n⚠ {w}");
        if (Assumptions.Count > 0) { sb.AppendLine("\n**Assumptions** (edit the robot spec if they do not match your build):"); foreach (var a in Assumptions.Distinct()) sb.AppendLine($"- {a}"); }
        if (working && Steps.Count > 0)
        {
            sb.AppendLine("\n**Working:**");
            foreach (var area in Steps.GroupBy(s => s.Area))
            {
                sb.AppendLine($"\n_{area.Key}_");
                var i = 1;
                foreach (var s in area) sb.AppendLine($"{i++}. {s.Label}: {s.Formula}{(s.Substituted.Length > 0 ? " = " + s.Substituted : "")} = **{s.Result}**");
            }
        }
        sb.AppendLine($"\n_All numbers come from deterministic code. Check motor and battery values against the datasheets of the exact parts you buy._");
        return sb.ToString();
    }
}

/// <summary>
/// Section 9.13: statics, mobile dynamics, arm torques, drivetrain, energy, structure, mass properties, thermal,
/// legged, self-balancing, drone and underwater calculations, all in deterministic code with the working shown.
/// </summary>
public static class RobotPhysics
{
    public const double G = 9.80665;
    private static string N(double v) => Eng.N(v);
    private static double Deg(double rad) => rad * 180 / Math.PI;
    private static double Rad(double deg) => deg * Math.PI / 180;

    private sealed class Ctx(RobotAnalysis a, string area)
    {
        public RobotAnalysis A { get; } = a;
        public string Area { get; set; } = area;
        public double Step(string label, string formula, string substituted, double value, string unit)
        {
            A.Steps.Add(new PhysStep(Area, label, formula, substituted, Eng.Format(value, unit)));
            return value;
        }
        public void Check(string id, string title, double need, double have, string unit, CheckRule rule, string advice) =>
            A.Checks.Add(new RobotCheck(id, Area, title, need, have, unit, rule, advice));
        public void Metric(string id, string label, double value, string unit) => A.Metrics.Add(new RobotMetric(id, label, value, unit));
        public void Assume(string s) => A.Assumptions.Add(s);
        public void Warn(string s) => A.Warnings.Add(s);
    }

    /// <summary>Runs every calculation that applies to the robot. Never throws for a valid spec.</summary>
    public static RobotAnalysis Analyze(RobotSpec spec, HwDesign? design = null)
    {
        spec.Validate();
        var a = new RobotAnalysis { Spec = spec };
        var c = new Ctx(a, "Mass properties");
        MassProperties(c, spec);
        if (spec.IsWheeled && spec.Drive is { Motor: not null }) { Mobile(c, spec); }
        else if (spec.IsWheeled) c.Warn("No drive motor in the spec: add drive (wheel size, motor, gear ratio) to size the drivetrain.");
        if (spec.Kind == "self-balancing" && spec.Drive is { Motor: not null }) Balancing(c, spec);
        if (spec.HasArm) Arm(c, spec);
        if (spec.Kind == "quadcopter") Drone(c, spec);
        if (spec.Kind == "rov") Underwater(c, spec);
        if (spec.Kind is "hexapod" or "quadruped") Legged(c, spec);
        Structure(c, spec);
        Energy(c, spec);
        Limits(c, spec, design);
        return a;
    }

    private static void MassProperties(Ctx c, RobotSpec s)
    {
        c.Area = "Mass properties";
        var parts = new List<string>();
        if (s.StructureKg > 0) parts.Add($"structure {N(s.StructureKg)}");
        if (s.ActuatorKg > 0) parts.Add($"actuators {N(s.ActuatorKg)}");
        if (s.Kind != "arm" && s.ArmKg > 0) parts.Add($"arm {N(s.ArmKg)}");
        if (s.Battery is { } b) parts.Add($"battery {N(b.MassKg)}");
        if (s.PayloadKg > 0) parts.Add($"payload {N(s.PayloadKg)}");
        var m = c.Step("Total mass", "Σ masses", string.Join(" + ", parts), s.TotalKg, "kg");
        c.Metric("mass", "Total mass (with payload)", m, "kg");
        if (s.Masses.Count == 0 && s.Kind != "arm") c.Warn("No structure masses listed (frame, wheels, boards): the total mass is probably too low. Add them under masses.");
        if (s.CogHeightM is null) c.Assume($"Centre of gravity {s.CogM * 1000:0} mm above the ground (estimated; set cogHeightM once you can measure it)");
        c.Metric("cog", "Centre of gravity height", s.CogM, "m");
        if (s.Kind != "arm")
        {
            var izz = c.Step("Yaw moment of inertia (box)", "m × (L² + W²) / 12", $"{N(m)} × ({N(s.LengthM)}² + {N(s.WidthM)}²) / 12", m * (s.LengthM * s.LengthM + s.WidthM * s.WidthM) / 12, "kg·m²");
            c.Metric("izz", "Yaw inertia", izz, "kg·m²");
        }
    }

    /// <summary>Supply voltage actually available to a motor: the battery, capped at the motor's rating by the driver.</summary>
    private static (double V, double K) DriveVoltage(Ctx c, RobotSpec s, MotorSpec motor)
    {
        var vb = s.Battery?.VoltageV ?? motor.VoltageV;
        if (s.Battery is null) c.Assume($"Motors run at their rated {N(motor.VoltageV)} V (no battery in the spec)");
        if (vb > motor.VoltageV * 1.25) c.Warn($"The battery ({N(vb)} V) is well above the motor's {N(motor.VoltageV)} V rating: limit the PWM duty to {motor.VoltageV / vb * 100:0}% or the motor will overheat. The physics assumes the driver caps it at {N(motor.VoltageV)} V.");
        var v = Math.Min(vb, motor.VoltageV);
        return (v, v / motor.VoltageV);
    }

    private static void Mobile(Ctx c, RobotSpec s)
    {
        c.Area = "Drivetrain";
        var d = s.Drive!; var mot = d.Motor!;
        var m = s.TotalKg; var r = d.WheelDiameterM / 2; var n = d.DrivenWheels; var gr = d.GearRatio; var eta = d.Efficiency;
        var t = s.Terrain; var theta = Rad(t.SlopeDeg); var sf = s.SafetyFactor;
        var (v, k) = DriveVoltage(c, s, mot);
        var ts = mot.StallTorqueNm * k; var w0 = mot.FreeRadS * k; var istall = mot.StallCurrentA * k;
        if (mot.RatedTorqueNm is null) c.Assume($"Continuous motor torque = {mot.RatedFraction * 100:0}% of stall ({Eng.Format(mot.Rated, "N·m")}); give ratedTorqueNm from the datasheet if known");
        c.Assume($"Rolling resistance Crr = {N(t.Crr)}, tyre grip μ = {N(t.Mu)} ({t.Surface}), drivetrain efficiency {eta * 100:0}%, safety factor {N(sf)}");

        var froll = c.Step("Rolling resistance", "Crr × m × g × cos θ", $"{N(t.Crr)} × {N(m)} × 9.81 × cos {N(t.SlopeDeg)}°", t.Crr * m * G * Math.Cos(theta), "N");
        var fslope = c.Step("Slope force", "m × g × sin θ", $"{N(m)} × 9.81 × sin {N(t.SlopeDeg)}°", m * G * Math.Sin(theta), "N");
        var facc = c.Step("Acceleration force", "m × a", $"{N(m)} × {N(s.Targets.AccelMps2)}", m * s.Targets.AccelMps2, "N");
        var fpeak = c.Step("Peak tractive force (slope + acceleration)", "F_roll + F_slope + F_acc", $"{N(froll)} + {N(fslope)} + {N(facc)}", froll + fslope + facc, "N");
        var tpeak = c.Step("Peak torque per motor (motor shaft)", "F × r / (n × G × η)", $"{N(fpeak)} × {N(r)} / ({n} × {N(gr)} × {N(eta)})", fpeak * r / (n * gr * eta), "N·m");
        var tclimb = c.Step("Continuous climbing torque per motor", "(F_roll + F_slope) × r / (n × G × η)", $"({N(froll)} + {N(fslope)}) × {N(r)} / ({n} × {N(gr)} × {N(eta)})", (froll + fslope) * r / (n * gr * eta), "N·m");
        c.Check("drive-peak", "Peak drive torque (slope + acceleration)", tpeak * sf, ts * 0.7, "N·m", CheckRule.AtLeast,
            "Raise the gear ratio, use smaller wheels, a stronger motor or more driven wheels, or reduce the acceleration target.");
        c.Check("drive-continuous", $"Continuous torque on a {N(t.SlopeDeg)}° slope", tclimb * sf, mot.Rated * k, "N·m", CheckRule.AtLeast,
            "The motors would run hot climbing this slope: raise the gear ratio, use smaller wheels or a stronger motor.");
        c.Assume("Peak torque may use up to 70% of the stall torque for short bursts");

        // Traction: driven wheels carry their share of the weight.
        var share = (double)n / d.Wheels;
        if (n < d.Wheels) c.Assume($"Driven wheels carry {share * 100:0}% of the weight ({n} of {d.Wheels} wheels/contacts)");
        var grip = c.Step("Available grip on the driven wheels", "μ × m × g × cos θ × share", $"{N(t.Mu)} × {N(m)} × 9.81 × cos {N(t.SlopeDeg)}° × {N(share)}", t.Mu * m * G * Math.Cos(theta) * share, "N");
        c.Check("traction", "Traction (grip vs thrust needed)", fslope + facc, grip, "N", CheckRule.AtLeast,
            "The wheels will slip: use grippier tyres (rubber/TPU), put more weight on the driven wheels, drive all wheels or lower the acceleration.");

        // Top speed on the flat: motor torque–speed line T = Ts (1 − ω/ω0).
        var tflat = c.Step("Torque per motor on the flat at constant speed", "Crr × m × g × r / (n × G × η)", $"{N(t.Crr)} × {N(m)} × 9.81 × {N(r)} / ({n} × {N(gr)} × {N(eta)})", t.Crr * m * G * r / (n * gr * eta), "N·m");
        var wop = c.Step("Motor speed at that load", "ω0 × (1 − T / Ts)", $"{N(w0)} × (1 − {N(tflat)} / {N(ts)})", Math.Max(0, w0 * (1 - tflat / ts)), "rad/s");
        var vtop = c.Step("Top speed on the flat", "ω / G × r", $"{N(wop)} / {N(gr)} × {N(r)}", wop / gr * r, "m/s");
        c.Metric("topSpeed", "Top speed (flat)", vtop, "m/s");
        c.Metric("wheelRpm", "Wheel speed at the target speed", s.Targets.SpeedMps / r * 60 / (2 * Math.PI), "rpm");
        c.Check("speed", "Top speed vs target", s.Targets.SpeedMps, vtop, "m/s", CheckRule.AtLeast,
            "Too slow: lower the gear ratio, use bigger wheels or a faster motor (this costs torque — re-check the slope).");
        var iflat = mot.FreeCurrentA * k + (istall - mot.FreeCurrentA * k) * tflat / ts;
        var iclimb = mot.FreeCurrentA * k + (istall - mot.FreeCurrentA * k) * Math.Min(1, tclimb / ts);
        c.Step("Current per motor cruising", "I0 + (Is − I0) × T / Ts", $"{N(mot.FreeCurrentA * k)} + ({N(istall)} − {N(mot.FreeCurrentA * k)}) × {N(tflat)} / {N(ts)}", iflat, "A");
        c.Step("Current per motor climbing", "I0 + (Is − I0) × T / Ts", $"{N(mot.FreeCurrentA * k)} + ({N(istall)} − {N(mot.FreeCurrentA * k)}) × {N(tclimb)} / {N(ts)}", iclimb, "A");
        c.Metric("cruiseCurrent", "Current per motor cruising", iflat, "A");
        c.Metric("stallCurrent", "Stall current, all drive motors", istall * n, "A");
        if (s.Battery?.MaxCurrentA is { } bmax)
            c.Check("battery-current", "Battery current with every drive motor stalled", istall * n, bmax, "A", CheckRule.AtLeast,
                "A stall (blocked wheel, sumo push) draws more than the battery is rated for: use a higher-C battery, add current limiting in the driver, or fuse the motor supply.");
        // Battery power while driving at the target speed: the PWM duty scales the battery current (I_batt = d × I_motor).
        var vcruise = Math.Min(s.Targets.SpeedMps, vtop);
        var duty = Math.Clamp(vcruise / r * gr / w0 + tflat / ts, 0, 1);
        var pdrive = c.Step($"Drive power at {N(vcruise)} m/s", "n × V × d × I_motor, d = ω/ω0 + T/Ts", $"{n} × {N(v)} × {N(duty)} × {N(iflat)}", n * v * duty * iflat, "W");
        c.A.Power["drive"] = pdrive * s.Targets.Duty;

        // Maximum slope, from torque and from grip.
        var q = mot.Rated * k * n * gr * eta / (r * m * G);
        var phi = Math.Atan(t.Crr);
        var slopeTorque = q >= Math.Sqrt(1 + t.Crr * t.Crr) ? 90 : Deg(Math.Asin(q / Math.Sqrt(1 + t.Crr * t.Crr)) - phi);
        var slopeGrip = Deg(Math.Atan(Math.Max(0, t.Mu * share - t.Crr)));
        c.Step("Steepest slope the motors can climb continuously", "asin(T·n·G·η / (r·m·g) / √(1+Crr²)) − atan Crr", $"q = {N(q)}", Math.Max(0, slopeTorque), "°");
        c.Step("Steepest slope before the wheels slip", "atan(μ × share − Crr)", $"atan({N(t.Mu)} × {N(share)} − {N(t.Crr)})", slopeGrip, "°");

        // Stability: tipping on slopes, under acceleration and in turns.
        c.Area = "Stability";
        var track = d.TrackM ?? s.WidthM; var wb = d.WheelbaseM ?? s.LengthM * 0.7; var h = s.CogM;
        if (d.TrackM is null) c.Assume($"Track width = body width ({track * 1000:0} mm)");
        if (d.WheelbaseM is null) c.Assume($"Wheelbase / contact length = 70% of the body length ({wb * 1000:0} mm)");
        var tipSide = c.Step("Sideways tipping angle", "atan((track/2) / h)", $"atan({N(track / 2)} / {N(h)})", Deg(Math.Atan(track / 2 / h)), "°");
        var tipFore = c.Step("Fore/aft tipping angle", "atan((wheelbase/2) / h)", $"atan({N(wb / 2)} / {N(h)})", Deg(Math.Atan(wb / 2 / h)), "°");
        var tip = Math.Min(tipSide, tipFore);
        c.Metric("tipAngle", "Tipping angle (worst direction)", tip, "°");
        c.Metric("maxSlope", "Steepest usable slope (torque, grip, tipping)", Math.Min(Math.Min(Math.Max(0, slopeTorque), slopeGrip), tip), "°");
        var needAngle = Deg(Math.Atan(Math.Tan(theta) * sf));
        if (s.Kind != "self-balancing")
            c.Check("tip-slope", $"Tipping margin on a {N(t.SlopeDeg)}° slope", needAngle, tip, "°", CheckRule.AtLeast,
                "Lower the centre of gravity (battery at the bottom), widen the track or lengthen the wheelbase.");
        var atip = c.Step("Acceleration before the front lifts", "g × (wheelbase/2) / h", $"9.81 × {N(wb / 2)} / {N(h)}", G * wb / 2 / h, "m/s²");
        if (s.Kind != "self-balancing")
            c.Check("tip-accel", "Acceleration before tipping/wheelie", s.Targets.AccelMps2 * sf, atip, "m/s²", CheckRule.AtLeast,
                "Ramp the motor PWM more gently, lower the centre of gravity or lengthen the wheelbase.");
        var alat = G * track / 2 / h;
        var turnR = s.Targets.TurnRadiusM ?? 0.5;
        var vturn = c.Step($"Fastest speed in a {N(turnR)} m turn before tipping", "√(g × (track/2) / h × R)", $"√(9.81 × {N(track / 2)} / {N(h)} × {N(turnR)})", Math.Sqrt(alat * turnR), "m/s");
        var vslip = Math.Sqrt(t.Mu * G * turnR);
        c.Metric("turnSpeed", $"Turn speed limit (R = {turnR:0.##} m)", Math.Min(vturn, vslip), "m/s");
        if (t.Mu > track / 2 / h) c.Warn($"In a fast turn this robot tips over before it slides (μ {N(t.Mu)} > track/2h {N(track / 2 / h)}). Keep turns gentle or lower the centre of gravity.");
        var decel = Math.Min(t.Mu * G * share, atip);
        var brake = c.Step("Braking distance from top speed", "v² / (2 × a_brake)", $"{N(vtop)}² / (2 × {N(decel)})", vtop * vtop / (2 * decel), "m");
        c.Metric("brakeDistance", "Braking distance from top speed", brake, "m");

        // Turning.
        c.Area = "Kinematics";
        switch (s.Kind)
        {
            case "ackermann":
                var steer = d.MaxSteerDeg ?? 30;
                if (d.MaxSteerDeg is null) c.Assume("Maximum steering angle 30°");
                var rmin = c.Step("Minimum turning radius", "wheelbase / tan(δ)", $"{N(wb)} / tan {N(steer)}°", wb / Math.Tan(Rad(steer)), "m");
                c.Metric("turnRadius", "Minimum turning radius", rmin, "m");
                if (s.Targets.TurnRadiusM is { } want) c.Check("turn-radius", "Turning radius vs target", want, rmin, "m", CheckRule.AtMost, "Increase the steering angle or shorten the wheelbase.");
                break;
            case "mecanum" or "omni":
                c.Metric("turnRadius", "Minimum turning radius (moves sideways, spins in place)", 0, "m");
                c.A.Steps.Add(new PhysStep(c.Area, "Wheel speeds (X layout)", "ω_FL,RR = (vx − vy ∓ (a+b)·ωz)/r, ω_FR,RL = (vx + vy ± (a+b)·ωz)/r", "", "holonomic"));
                c.Assume("Mecanum rollers lose about 30% of sideways grip and push compared with forward driving");
                break;
            default:
                c.Metric("turnRadius", "Minimum turning radius (spins in place)", 0, "m");
                var spin = c.Step("Fastest spin in place", "2 × v_top / track", $"2 × {N(vtop)} / {N(track)}", 2 * vtop / track, "rad/s");
                c.Metric("spinRate", "Spin rate in place", spin * 180 / Math.PI, "°/s");
                break;
        }
        if (s.Kind is "skid-steer" or "tracked")
        {
            c.Area = "Drivetrain";
            var mturn = c.Step("Skid-steer turning resistance moment", "μ × m × g × L / 4", $"{N(t.Mu)} × {N(m)} × 9.81 × {N(wb)} / 4", t.Mu * m * G * wb / 4, "N·m");
            var fside = c.Step("Thrust each side needs to turn in place", "M / track", $"{N(mturn)} / {N(track)}", mturn / track, "N");
            var tturn = c.Step("Torque per motor to turn in place", "F_side × r / (n/2 × G × η)", $"{N(fside)} × {N(r)} / ({n / 2.0:0.#} × {N(gr)} × {N(eta)})", fside * r / (Math.Max(1, n / 2.0) * gr * eta), "N·m");
            c.Check("turn-torque", "Torque to turn in place (skid steering)", tturn * sf, ts * 0.7, "N·m", CheckRule.AtLeast,
                "Skid steering scrubs the tyres sideways: raise the gear ratio, shorten the wheelbase or use omni/mecanum wheels at one end.");
        }

        // Step climbing: a wheel meets a step of height h.
        if (t.StepM > 0)
        {
            c.Area = "Obstacles";
            var hstep = t.StepM;
            if (hstep >= r) c.Check("step", "Step height vs wheel radius", hstep, r * 0.9, "m", CheckRule.AtLeast, "A wheel cannot climb a step taller than its radius: use bigger wheels, tracks or a rocker-bogie.");
            else
            {
                var wheelLoad = m * G / d.Wheels;
                var fstep = c.Step("Push needed for a wheel to climb the step", "W × √(h(2r − h)) / (r − h)", $"{N(wheelLoad)} × √({N(hstep)} × (2×{N(r)} − {N(hstep)})) / ({N(r)} − {N(hstep)})", wheelLoad * Math.Sqrt(hstep * (2 * r - hstep)) / (r - hstep), "N");
                var tstep = c.Step("Torque per motor to climb the step", "F × r / (n × G × η) (other wheels push)", $"{N(fstep)} × {N(r)} / ({n} × {N(gr)} × {N(eta)})", fstep * r / (n * gr * eta), "N·m");
                c.Check("step", $"Climb a {hstep * 1000:0} mm step", tstep * sf, ts * 0.7, "N·m", CheckRule.AtLeast, "Use bigger wheels (step < r/2 is easy), more torque, or approach the step with all wheels driven.");
            }
        }

        // Thermal: motor winding temperature rise when climbing continuously.
        c.Area = "Thermal";
        var rth = mot.ThermalKPerW ?? Math.Clamp(9 / Math.Sqrt(Math.Max(0.005, mot.MassKg)), 8, 120);
        if (mot.ThermalKPerW is null) c.Assume($"Motor thermal resistance ≈ {rth:0} K/W (estimated from its {mot.MassKg * 1000:0} g mass)");
        var rw = mot.ResistanceOhm;
        var dT = c.Step("Motor temperature rise climbing continuously", "I² × R × Rth", $"{N(iclimb)}² × {N(rw)} × {N(rth)}", iclimb * iclimb * rw * rth, "K");
        c.Check("motor-heat", "Motor temperature rise (continuous climb)", 60, dT, "K", CheckRule.AtMost, "The motor will overheat on long climbs: raise the gear ratio or use a bigger motor.");
    }

    private static void Balancing(Ctx c, RobotSpec s)
    {
        c.Area = "Self-balancing";
        var d = s.Drive!; var mot = d.Motor!; var h = s.CogM; var r = d.WheelDiameterM / 2; var m = s.TotalKg;
        var (_, k) = DriveVoltage(c, s, mot);
        var wn = c.Step("Fall rate of the inverted pendulum", "√(g / h)", $"√(9.81 / {N(h)})", Math.Sqrt(G / h), "rad/s");
        var loop = c.Step("Minimum control-loop rate", "20 × ω_n / 2π", $"20 × {N(wn)} / 2π", 20 * wn / (2 * Math.PI), "Hz");
        c.Metric("loopHz", "Minimum control-loop rate", Math.Max(100, loop), "Hz");
        c.Assume("Recover from a 10° tilt with the wheels alone; IMU read and control loop at least 100 Hz");
        var f = c.Step("Wheel force to recover from 10°", "m × g × tan 10°", $"{N(m)} × 9.81 × tan 10°", m * G * Math.Tan(Rad(10)), "N");
        var trec = c.Step("Torque per motor to recover", "F × r / (n × G × η)", $"{N(f)} × {N(r)} / ({d.DrivenWheels} × {N(d.GearRatio)} × {N(d.Efficiency)})", f * r / (d.DrivenWheels * d.GearRatio * d.Efficiency), "N·m");
        c.Check("balance-torque", "Torque to recover from a 10° tilt", trec * s.SafetyFactor, mot.StallTorqueNm * k * 0.7, "N·m", CheckRule.AtLeast,
            "Use a stronger motor or lower gear ratio for faster response, or raise the centre of gravity slightly (a taller robot falls more slowly).");
        var wheelKg = Math.Max(0.02, (mot.MassKg + 0.03) * d.DrivenWheels);
        var (kk, _, _) = Kinematics.Lqr(Math.Max(0.05, m - wheelKg), wheelKg, h);
        c.A.Steps.Add(new PhysStep(c.Area, "LQR gains (u = −K·[x, ẋ, θ, θ̇], u = wheel force N)", "discrete Riccati, Q = diag(1, 1, 50, 1), R = 0.05, dt = 10 ms", "",
            $"K = [{string.Join(", ", kk.Select(v => v.ToString("0.##")))}]"));
        var maxF = mot.StallTorqueNm * k * d.DrivenWheels * d.GearRatio * d.Efficiency / r;
        var (final, peak) = Kinematics.SimulateBalance(kk, Math.Max(0.05, m - wheelKg), wheelKg, h, 10, 3, 0.001, maxF);
        c.Metric("lqrPeakForce", "Peak wheel force recovering from 10° (LQR)", peak, "N");
        c.Check("balance-recover", "LQR recovers from a 10° push (simulated, motor-limited)", 1, final < Rad(2) ? 1 : 0, "", CheckRule.AtLeast,
            "The motors saturate before the robot is upright again: stronger motors, smaller wheels or a lower top mass.");
        c.A.Steps.Add(new PhysStep(c.Area, "PID starting values (angle loop)", "Kp ≈ K_θ × r / (n × G), Kd ≈ K_θ̇ × r / (n × G)", "",
            $"Kp ≈ {kk[2] * r / (d.DrivenWheels * d.GearRatio):0.###} N·m/rad, Kd ≈ {kk[3] * r / (d.DrivenWheels * d.GearRatio):0.####} N·m·s/rad, Ki start at 0"));
    }

    private static void Arm(Ctx c, RobotSpec s)
    {
        c.Area = "Arm";
        var arm = s.Arm!;
        var payload = s.Targets.PayloadKg ?? s.PayloadKg;
        var (rmin, rmax) = Kinematics.Reach(arm);
        c.A.Steps.Add(new PhysStep(c.Area, "DH table", "", "", $"{Kinematics.Dh(arm).Count} joints"));
        c.Metric("reach", "Reach from the shoulder", rmax, "m");
        if (rmin > 0) c.Metric("innerReach", "Inner limit of the workspace", rmin, "m");
        if (s.Targets.ReachM is { } want) c.Check("reach", "Reach vs target", want, rmax, "m", CheckRule.AtLeast, "Lengthen the links (this raises the joint torques) or move the base closer.");
        var torques = Kinematics.GravityTorques(arm, Kinematics.Extended(arm), payload);
        var off = Kinematics.HasYawBase(arm) ? 1 : 0;
        if (off == 1)
        {
            var yaw = arm.Links[0];
            if (yaw.Joint is { } yj)
            {
                // Base yaw only fights inertia: accelerate the extended arm at 180°/s².
                var inertia = Kinematics.Planar(arm).Select((l, i) => (l, i)).Sum(x => x.l.MassKg * Math.Pow(Kinematics.Planar(arm).Take(x.i).Sum(p => p.LengthM) + x.l.LengthM / 2, 2))
                    + (arm.GripperKg + payload) * rmax * rmax;
                var tyaw = c.Step("Base yaw torque (extended arm, 180°/s²)", "I × α", $"{N(inertia)} × {N(Math.PI)}", inertia * Math.PI, "N·m");
                c.Check("joint-0", $"{(yaw.Name.Length > 0 ? yaw.Name : "Base yaw")} torque", tyaw * s.SafetyFactor / yaw.GearRatio, yj.Rated, "N·m", CheckRule.AtLeast, "Use a stronger base servo or a turntable bearing with gearing.");
            }
        }
        var links = arm.Links.Skip(off).ToList();
        for (var i = 0; i < links.Count; i++)
        {
            var l = links[i];
            if (l.Axis != "pitch") continue;
            var tq = c.Step($"Holding torque at {(l.Name.Length > 0 ? l.Name : $"joint {i + 1 + off}")} (arm horizontal, {payload * 1000:0} g payload)",
                "g × Σ mᵢ × dᵢ", $"9.81 × moments of the links, joints, gripper and payload beyond it", torques[i], "N·m");
            if (l.Joint is { } j)
            {
                c.Check($"joint-{i + off}", $"{(l.Name.Length > 0 ? l.Name : $"Joint {i + 1 + off}")} holding torque", tq * s.SafetyFactor / l.GearRatio, j.Rated, "N·m", CheckRule.AtLeast,
                    $"Use a stronger servo than {j.Name}, add gearing or a counterbalance spring, shorten the links beyond it or make them lighter.");
                if (j.MassKg > 0 && j.Type == "servo")
                {
                    var loaded = Math.Clamp(tq / l.GearRatio / j.StallTorqueNm, 0, 0.95);
                    var t90 = (j.SecPer60 ?? 0.2) * 1.5 * l.GearRatio / (1 - loaded);
                    c.Metric($"joint{i + off}Time", $"{(l.Name.Length > 0 ? l.Name : $"Joint {i + 1 + off}")}: time for 90° under load", t90, "s");
                }
                var ihold = j.FreeCurrentA + (j.StallCurrentA - j.FreeCurrentA) * Math.Min(1, tq / l.GearRatio / j.StallTorqueNm);
                c.A.Power[$"arm joint {i + 1 + off}"] = ihold * j.VoltageV * s.Targets.Duty;
            }
            else c.Warn($"Link {l.Name} has no joint actuator in the spec: its torque cannot be checked.");
        }
        c.Metric("shoulderTorque", "Shoulder torque, arm horizontal", torques.FirstOrDefault(), "N·m");

        // Arm base tipping.
        if (s.Kind == "arm" && arm.BaseRadiusM is { } rb)
        {
            var baseKg = arm.BaseKg ?? s.StructureKg;
            var pts = Kinematics.Forward(arm, Kinematics.Extended(arm));
            double H(Kinematics.Point3 p) => Math.Sqrt(p.X * p.X + p.Y * p.Y);
            var overturn = links.Select((l, i) => l.MassKg * Math.Max(0, (H(pts[i]) + H(pts[i + 1])) / 2 - rb)).Sum() + (arm.GripperKg + payload) * Math.Max(0, H(pts[^1]) - rb);
            var mo = c.Step("Overturning moment about the base edge", "g × Σ m × (d − R_base)", "", overturn * G, "N·m");
            var mr = c.Step("Restoring moment of the base", "g × m_base × R_base", $"9.81 × {N(baseKg)} × {N(rb)}", G * baseKg * rb, "N·m");
            c.Check("arm-base", "Base stays down with the arm fully out", mo * s.SafetyFactor, mr, "N·m", CheckRule.AtLeast, "Clamp or screw the base down, add ballast or widen the base.");
        }
        else if (s.Kind == "mobile-manipulator" && s.Drive is { } d)
        {
            var wb = d.WheelbaseM ?? s.LengthM * 0.7;
            var armMoment = (s.ArmKg + payload) * (rmax / 2 + s.LengthM / 2);
            var shift = c.Step("Centre-of-gravity shift with the arm out", "m_arm × x_arm / m_total", $"{N(armMoment)} / {N(s.TotalKg + payload)}", armMoment / (s.TotalKg + payload), "m");
            c.Check("arm-tip", "Robot stays on its wheels with the arm fully out", shift * s.SafetyFactor, wb / 2, "m", CheckRule.AtLeast, "Put the battery at the back as a counterweight, lengthen the wheelbase or lower the payload.");
        }
        if (Kinematics.Planar(arm).Count >= 2 && Kinematics.Manipulability(arm, Kinematics.Extended(arm)) < 1e-6)
            c.A.Steps.Add(new PhysStep(c.Area, "Singularity", "√det(J·Jᵀ) = 0", "", "with the arm straight; avoid planning moves through full extension"));
    }

    private static void Drone(Ctx c, RobotSpec s)
    {
        c.Area = "Flight";
        var rot = s.Rotors ?? new RotorSpec();
        if (s.Rotors is null) c.Assume("Default quad rotors (10-inch props, 8 N thrust each)");
        var w = s.TotalKg * G;
        var thrust = rot.Count * rot.MaxThrustN;
        c.Step("Weight", "m × g", $"{N(s.TotalKg)} × 9.81", w, "N");
        var tw = c.Step("Thrust-to-weight ratio", "n × T_max / W", $"{rot.Count} × {N(rot.MaxThrustN)} / {N(w)}", thrust / w, "");
        c.Check("thrust-weight", "Thrust-to-weight ratio (≥ 2 for control)", 2.0, tw, "", CheckRule.AtLeast, "Bigger props or motors, fewer grams, or a higher-voltage battery.");
        var area = Math.PI * rot.PropDiameterM * rot.PropDiameterM / 4;
        var th = w / rot.Count;
        var pideal = c.Step("Ideal hover power per rotor (momentum theory)", "T^1.5 / √(2ρA)", $"{N(th)}^1.5 / √(2 × 1.225 × {N(area)})", Math.Pow(th, 1.5) / Math.Sqrt(2 * 1.225 * area), "W");
        var p = c.Step("Electrical hover power", "n × P_ideal / (FoM × η_motor)", $"{rot.Count} × {N(pideal)} / ({N(rot.FigureOfMerit)} × {N(rot.MotorEfficiency)})", rot.Count * pideal / (rot.FigureOfMerit * rot.MotorEfficiency), "W");
        c.A.Power["rotors"] = p;
        c.Metric("hoverThrottle", "Hover throttle (approx.)", Math.Sqrt(th / rot.MaxThrustN) * 100, "%");
        if (th / rot.MaxThrustN > 0.6) c.Warn("Hover needs more than 60% of full thrust: there is little left for wind and manoeuvres.");
    }

    private static void Underwater(Ctx c, RobotSpec s)
    {
        c.Area = "Underwater";
        var rov = s.Rov ?? new RovSpec();
        var rho = rov.SaltWater ? 1025 : 1000;
        var b = c.Step("Buoyancy", "ρ × V × g", $"{rho} × {N(rov.VolumeL / 1000)} × 9.81", rho * rov.VolumeL / 1000 * G, "N");
        var w = c.Step("Weight", "m × g", $"{N(s.TotalKg)} × 9.81", s.TotalKg * G, "N");
        var net = c.Step("Net buoyancy (+ floats up)", "B − W", $"{N(b)} − {N(w)}", b - w, "N");
        c.Metric("netBuoyancy", "Net buoyancy", net, "N");
        c.Check("buoyancy-positive", "Slightly positive buoyancy (floats up if power is lost)", 0, net, "N", CheckRule.AtLeast, "Add foam/float volume or remove weight so a dead ROV comes back up.");
        c.Check("buoyancy-trim", "Net buoyancy small enough to dive (≤ 5% of weight)", 0.05 * w, net, "N", CheckRule.AtMost, "Add ballast low down so the vertical thrusters do not fight a big upward force.");
        var v = s.Targets.SpeedMps;
        var drag = c.Step("Drag at the target speed", "½ × ρ × Cd × A × v²", $"0.5 × {rho} × {N(rov.DragCoefficient)} × {N(rov.FrontalAreaM2)} × {N(v)}²", 0.5 * rho * rov.DragCoefficient * rov.FrontalAreaM2 * v * v, "N");
        var fwd = Math.Max(1, rov.Thrusters / 2) * rov.ThrustPerThrusterN;
        c.Assume("Half the thrusters push forward");
        c.Check("rov-thrust", "Forward thrust vs drag at the target speed", drag * s.SafetyFactor, fwd, "N", CheckRule.AtLeast, "Use stronger thrusters or reduce the frontal area / drag coefficient (fairings).");
        c.Metric("topSpeed", "Top speed in water", Math.Sqrt(2 * fwd / (rho * rov.DragCoefficient * rov.FrontalAreaM2)), "m/s");
        c.A.Power["thrusters"] = rov.Thrusters * rov.ThrusterW * s.Targets.Duty * 0.5;
        c.Assume("Thrusters average 50% power while working");
    }

    private static void Legged(Ctx c, RobotSpec s)
    {
        c.Area = "Legs";
        var legs = s.Legs ?? new LegSpec { Count = s.Kind == "quadruped" ? 4 : 6 };
        var w = s.TotalKg * G;
        var foot = c.Step("Load per foot in stance", "W / legs on the ground × 1.5 (dynamic)", $"{N(w)} / {legs.Stance} × 1.5", w / legs.Stance * 1.5, "N");
        var tq = c.Step("Femur (hip-lift) torque, femur horizontal", "F × femur length", $"{N(foot)} × {N(legs.FemurM)}", foot * legs.FemurM, "N·m");
        if (legs.Servo is { } sv)
        {
            c.Check("leg-torque", "Leg servo torque", tq * s.SafetyFactor, sv.Rated, "N·m", CheckRule.AtLeast, "Use stronger servos, shorter femurs, or keep the knees lower (feet closer to the body).");
            var ihold = sv.FreeCurrentA + (sv.StallCurrentA - sv.FreeCurrentA) * Math.Min(1, tq / sv.StallTorqueNm);
            c.A.Power["leg servos"] = ihold * sv.VoltageV * legs.Stance * 2 * s.Targets.Duty;
            c.Metric("servoCurrent", "Peak servo current (all legs)", sv.StallCurrentA * legs.Count * 0.5, "A");
        }
        var margin = c.Step("Static stability margin (tripod/crawl gait)", "R_foot / 2 (in-circle of the support triangle)", $"{N(legs.FootRadiusM)} / 2", legs.FootRadiusM / 2, "m");
        var h = s.CogM;
        c.Metric("stabilityMargin", "Static stability margin", margin, "m");
        var tip = Deg(Math.Atan(margin / h));
        c.Check("leg-slope", $"Stability on a {N(s.Terrain.SlopeDeg)}° slope (support triangle)", s.Terrain.SlopeDeg * s.SafetyFactor, tip, "°", CheckRule.AtLeast, "Spread the feet wider or lower the body while walking on slopes.");
        var amax = c.Step("Body acceleration before the ZMP leaves the support triangle", "g × margin / h", $"9.81 × {N(margin)} / {N(h)}", G * margin / h, "m/s²");
        c.Metric("zmpAccel", "Max body acceleration (ZMP)", amax, "m/s²");
    }

    public sealed record BeamResult(string Name, double StressMPa, double AllowMPa, double DeflectionM, double FreqHz, double MassKg);

    public static BeamResult Beam(BeamSpec b, double loadN, double tipKg, double sf)
    {
        var mat = Materials.Get(b.Material)!;
        double i, cdist, area;
        switch (b.Section)
        {
            case "tube":
                var di = Math.Max(0, b.WidthM - 2 * b.WallM);
                i = Math.PI * (Math.Pow(b.WidthM, 4) - Math.Pow(di, 4)) / 64; cdist = b.WidthM / 2; area = Math.PI * (b.WidthM * b.WidthM - di * di) / 4; break;
            case "square-tube":
                var bi = Math.Max(0, b.WidthM - 2 * b.WallM);
                i = (Math.Pow(b.WidthM, 4) - Math.Pow(bi, 4)) / 12; cdist = b.WidthM / 2; area = b.WidthM * b.WidthM - bi * bi; break;
            case "rod":
                i = Math.PI * Math.Pow(b.WidthM, 4) / 64; cdist = b.WidthM / 2; area = Math.PI * b.WidthM * b.WidthM / 4; break;
            default:
                i = b.WidthM * Math.Pow(b.HeightM, 3) / 12; cdist = b.HeightM / 2; area = b.WidthM * b.HeightM; break;
        }
        var e = mat.YoungsGPa * 1e9;
        var stress = loadN * b.LengthM * cdist / i / 1e6;
        var allow = mat.YieldMPa * (mat.Printed ? Materials.PrintDerate : 1) / sf;
        var defl = loadN * Math.Pow(b.LengthM, 3) / (3 * e * i);
        var mass = mat.DensityKgM3 * area * b.LengthM;
        var k = 3 * e * i / Math.Pow(b.LengthM, 3);
        var f = Math.Sqrt(k / (tipKg + 0.24 * mass)) / (2 * Math.PI);
        return new BeamResult(b.Name, stress, allow, defl, f, mass);
    }

    private static void Structure(Ctx c, RobotSpec s)
    {
        if (s.Beams.Count == 0) return;
        c.Area = "Structure";
        foreach (var b in s.Beams)
        {
            var mat = Materials.Get(b.Material)!;
            double load;
            if (b.LoadN is { } given) load = given;
            else if (s.HasArm) { load = (s.Arm!.GripperKg + (s.Targets.PayloadKg ?? s.PayloadKg)) * G; c.Assume($"Beam '{b.Name}' carries the gripper and payload at its end"); }
            else { load = s.TotalKg * G / Math.Max(1, s.Drive?.Wheels ?? 4); c.Assume($"Beam '{b.Name}' carries one wheel's share of the weight at its end"); }
            var tip = b.TipKg ?? load / G;
            var r = Beam(b, load, tip, s.SafetyFactor);
            c.Step($"{b.Name}: bending stress", "F × L × c / I", $"{N(load)} N × {N(b.LengthM)} m, {b.Section} {b.WidthM * 1000:0.#}×{(b.Section == "rect" ? b.HeightM * 1000 : b.WallM * 1000):0.#} mm", r.StressMPa, "MPa");
            c.Check($"beam-{b.Name}-stress", $"{b.Name}: stress vs {mat.Name}", r.StressMPa, r.AllowMPa, "MPa", CheckRule.AtMost,
                $"Make the section deeper (stress falls with height²), shorten it, or use a stronger material{(mat.Printed ? "; print it so the load runs along the layers, not across them" : "")}.");
            c.Step($"{b.Name}: tip deflection", "F × L³ / (3 × E × I)", $"E = {mat.YoungsGPa} GPa", r.DeflectionM, "m");
            c.Check($"beam-{b.Name}-deflection", $"{b.Name}: deflection (≤ L/100)", b.LengthM / 100, r.DeflectionM, "m", CheckRule.AtMost, "Stiffen it: deeper section, ribs, a tube instead of a plate, or aluminium.");
            c.Step($"{b.Name}: natural frequency", "(1/2π) × √(3EI/L³ / (m_tip + 0.24 m_beam))", $"m_tip = {N(tip)} kg", r.FreqHz, "Hz");
            c.Check($"beam-{b.Name}-vibration", $"{b.Name}: natural frequency (≥ 10 Hz)", 10, r.FreqHz, "Hz", CheckRule.AtLeast, "Low natural frequency: the part will wobble and resonate with motors or gait. Stiffen it or lighten the tip mass.");
            if (mat.Printed) c.Assume($"{mat.Name} strength derated to {Materials.PrintDerate * 100:0}% for layer adhesion");
        }
    }

    private static void Energy(Ctx c, RobotSpec s)
    {
        c.Area = "Energy";
        c.A.Power["electronics"] = s.ElectronicsW;
        var total = c.A.Power.Values.Sum();
        var parts = string.Join(" + ", c.A.Power.Select(p => $"{p.Key} {N(p.Value)}"));
        c.Step("Average power", "Σ subsystem power", parts, total, "W");
        if (s.Targets.Duty < 1 && c.A.Power.ContainsKey("drive")) c.Assume($"Drive motors working {s.Targets.Duty * 100:0}% of the time (targets.duty)");
        if (s.Battery is not { } b) { c.Warn("No battery in the spec: add one to get the run time."); return; }
        var wh = c.Step("Usable battery energy", "V × Ah × usable fraction", $"{N(b.VoltageV)} × {N(b.CapacityAh)} × {N(b.UsableFraction)}", b.VoltageV * b.CapacityAh * b.UsableFraction, "Wh");
        var minutes = c.Step("Run time", "E / P × 60", $"{N(wh)} / {N(total)} × 60", total > 0 ? wh / total * 60 : 0, "min");
        c.Metric("runTime", "Run time", minutes, "min");
        c.Metric("energyWh", "Mission energy for the target run time", total * s.Targets.RunTimeMin / 60, "Wh");
        c.Check("runtime", "Run time vs target", s.Targets.RunTimeMin, minutes, "min", CheckRule.AtLeast, "Bigger battery, lighter robot, lower gear losses or a lower duty cycle.");
        if (b.UsableFraction > 0.85 && b.Chemistry is "lipo" or "li-ion") c.Warn("Using more than 85% of a lithium battery shortens its life; keep usableFraction at 0.8.");
    }

    private static void Limits(Ctx c, RobotSpec s, HwDesign? design)
    {
        c.Area = "Budget";
        if (s.Limits.MaxMassKg is { } mm) c.Check("mass-limit", "Mass vs limit", mm, s.TotalKg, "kg", CheckRule.AtMost, "Lighten it: lower infill, thinner plates, smaller battery, aluminium instead of steel.");
        if (s.Limits.MaxLengthM is { } ml) c.Check("length-limit", "Length vs limit", ml, s.LengthM, "m", CheckRule.AtMost, "Shorten the chassis.");
        if (s.Limits.MaxWidthM is { } mw) c.Check("width-limit", "Width vs limit", mw, s.WidthM, "m", CheckRule.AtMost, "Narrow the chassis (check the sideways tipping angle again).");
        var cost = Cost(s, design);
        c.Metric("cost", "Estimated cost (parts with prices)", cost, "");
        if (s.Limits.MaxCost is { } mc) c.Check("cost-limit", "Cost vs budget", mc, cost, "", CheckRule.AtMost, "Use catalogue motors and a smaller battery, or print more of the structure.");
        var (grams, hours) = PrintTotals(s);
        if (grams > 0) { c.Metric("filament", "Filament", grams, "g"); c.Metric("printTime", "Print time", hours, "h"); c.Assume("Printing: 0.4 mm nozzle at about 12 g of filament per hour; walls count as 35% of the solid volume"); }
    }

    public static (double Grams, double Hours) Print(PrintedPart p)
    {
        var mat = Materials.Get(p.Material);
        var density = (mat?.DensityKgM3 ?? 1240) / 1000.0; // g/cm³
        var grams = p.VolumeCm3 * density * (0.35 + 0.65 * Math.Clamp(p.InfillPct, 0, 100) / 100) * p.Qty;
        return (grams, grams / 12);
    }

    public static (double Grams, double Hours) PrintTotals(RobotSpec s) =>
        s.Printed.Select(Print).Aggregate((0.0, 0.0), (acc, x) => (acc.Item1 + x.Grams, acc.Item2 + x.Hours));

    public static double Cost(RobotSpec s, HwDesign? design)
    {
        double cost = 0;
        if (s.Drive?.Motor?.Price is { } mp) cost += mp * s.Drive.DrivenWheels;
        if (s.Battery?.Price is { } bp) cost += bp;
        if (s.Arm is { } arm) cost += arm.Links.Sum(l => l.Joint?.Price ?? 0);
        if (s.Legs is { Servo.Price: { } sp } legs) cost += sp * legs.Count * legs.ServosPerLeg;
        cost += s.Hardware.Sum(h => (h.Price ?? 0) * h.Qty);
        cost += s.Printed.Sum(p => Print(p).Grams / 1000 * (Materials.Get(p.Material)?.PricePerKg ?? 20));
        if (design is not null) cost += design.Parts.Sum(p => (p.Price ?? 0) * p.Qty);
        return cost;
    }
}
