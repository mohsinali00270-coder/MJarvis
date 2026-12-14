using System.Text;
using Jarvis.Infrastructure.Electronics;

namespace Jarvis.Infrastructure.Robotics;

/// <summary>FR-RI2: a candidate change, with its effect measured by re-running the physics.</summary>
public sealed record Suggestion(string Id, string Title, string Why, string Effort, double CostDelta, string SideEffects, RobotSpec After,
    IReadOnlyList<BeforeAfter> Table, int FixedChecks, int BrokenChecks, double Score)
{
    public string Effect => Table.Where(t => t.Important).Select(t => t.Display).FirstOrDefault() ?? (FixedChecks > 0 ? $"fixes {FixedChecks} failing check(s)" : "small gain");
}

public sealed record BeforeAfter(string Quantity, double Before, double After, string Unit, bool HigherIsBetter, bool Important)
{
    public double ChangePct => Before == 0 ? 0 : (After / Before - 1) * 100;
    public bool Better => HigherIsBetter ? After > Before : After < Before;
    public string Display => $"{(ChangePct >= 0 ? "+" : "")}{ChangePct:0}% {Quantity.ToLowerInvariant()}";
}

public sealed record Bottleneck(string Check, string Area, string Problem, double MarginPct, bool Failing);

public sealed record FailureMode(string Item, string Failure, int Severity, int Likelihood, string Prevention)
{
    public int Risk => Severity * Likelihood;
}

public sealed record SafetyItem(string Area, string Item, bool Ok, string Action, bool Must);

public sealed record OptimiseResult(string Goal, RobotSpec Best, double Before, double After, string Unit, int Evaluated, int Feasible, IReadOnlyList<string> Changes, IReadOnlyList<BeforeAfter> Table);

/// <summary>Section 9.15: finds the weak points, proposes ranked fixes with before/after numbers, optimises parameters and reviews safety.</summary>
public static class RobotImprove
{
    // ---------- Bottlenecks (FR-RI1) ----------

    public static List<Bottleneck> Bottlenecks(RobotAnalysis a) =>
        a.Checks.Where(c => !c.Pass || c.Tight)
            .OrderBy(c => c.Pass).ThenBy(c => c.MarginPct)
            .Select(c => new Bottleneck(c.Id, c.Area, Describe(c), c.MarginPct, !c.Pass))
            .Concat(a["runTime"] is { } rt && a.Check("runtime") is null && rt < 15 ? [new Bottleneck("runtime", "Energy", $"short run time ({rt:0} min)", 0, false)] : [])
            .ToList();

    private static string Describe(RobotCheck c) => c.Id switch
    {
        "drive-peak" or "drive-continuous" or "step" or "turn-torque" or "balance-torque" => "underpowered drive motor",
        "motor-heat" => "motor overheating on climbs",
        "traction" => "poor traction (wheels slip)",
        "tip-slope" or "tip-accel" or "arm-tip" or "arm-base" or "leg-slope" => "tipping risk",
        "speed" => "slow: below the target speed",
        "runtime" => "short run time",
        "battery-current" => "battery cannot supply the stall current",
        "thrust-weight" => "not enough thrust",
        "reach" => "arm too short",
        _ when c.Id.StartsWith("joint-") || c.Id == "leg-torque" => "joint actuator too weak",
        _ when c.Id.StartsWith("beam-") && c.Id.EndsWith("-stress") => "weak part (stress)",
        _ when c.Id.StartsWith("beam-") && c.Id.EndsWith("-deflection") => "flexing part",
        _ when c.Id.StartsWith("beam-") => "part will vibrate",
        "mass-limit" => "too heavy",
        "cost-limit" => "over budget",
        _ => c.Title.ToLowerInvariant(),
    } + $" — {c.Title}: {(c.Pass ? "passes with only" : "short by")} {Math.Abs(c.MarginPct):0}%{(c.Pass ? " spare" : "")}";

    // ---------- Suggestions (FR-RI2, RI3, RI6) ----------

    private sealed record Candidate(string Id, string Title, string Why, string Effort, string SideEffects, Func<RobotSpec, RobotSpec?> Apply);

    private static IEnumerable<Candidate> Candidates(RobotSpec s)
    {
        if (s.Drive is { Motor: not null } d)
        {
            yield return new("gear-up", "Raise the gear ratio by 1.5×", "More wheel torque for slopes, steps and acceleration.", "medium (new gears/pulleys or a lower-rpm gearbox variant)", "top speed falls by about a third",
                x => With(x, y => y.Drive!.GearRatio *= 1.5));
            yield return new("gear-down", "Lower the gear ratio to 0.75×", "More top speed when there is torque to spare.", "medium", "less torque and grip margin on slopes",
                x => With(x, y => y.Drive!.GearRatio *= 0.75));
            yield return new("wheel-small", "Use 20% smaller wheels", "More push per motor at the cost of speed and ground clearance.", "low (swap wheels)", "slower, lower steps only",
                x => With(x, y => y.Drive!.WheelDiameterM *= 0.8));
            yield return new("wheel-big", "Use 25% bigger wheels", "Faster and climbs taller steps.", "low (swap wheels)", "needs more torque, raises the centre of gravity",
                x => With(x, y => { y.Drive!.WheelDiameterM *= 1.25; if (y.CogHeightM is { } h) y.CogHeightM = h + y.Drive.WheelDiameterM * 0.1; }));
            var stronger = RobotParts.Motors.Where(m => m.Type == "dc" && m.StallTorqueNm * Math.Min(1, (s.Battery?.VoltageV ?? m.VoltageV) / m.VoltageV) > d.Motor!.StallTorqueNm * 1.3 && m.MassKg < d.Motor.MassKg * 6)
                .OrderBy(m => m.StallTorqueNm).FirstOrDefault();
            if (stronger is not null)
                yield return new("motor-stronger", $"Switch to {stronger.Name}", "A stronger motor fixes torque, heat and step problems at the root.", "medium (new motor mounts)", $"+{(stronger.MassKg - d.Motor!.MassKg) * d.DrivenWheels * 1000:0} g and more current",
                    x => With(x, y => y.Drive!.Motor = RobotParts.Copy(stronger)));
            var faster = RobotParts.Motors.Where(m => m.Type == "dc" && m.FreeRpm > d.Motor!.FreeRpm * 1.3 && m.StallTorqueNm >= d.Motor.StallTorqueNm * 0.6 && Math.Abs(m.VoltageV - d.Motor.VoltageV) < 7)
                .OrderBy(m => m.FreeRpm).FirstOrDefault();
            if (faster is not null)
                yield return new("motor-faster", $"Switch to {faster.Name}", "Faster motor for a higher top speed.", "medium", "less torque per amp",
                    x => With(x, y => y.Drive!.Motor = RobotParts.Copy(faster)));
            if (d.DrivenWheels < d.Wheels)
                yield return new("drive-all", "Drive every wheel", "All the weight on driven wheels: more grip and push.", "high (extra motors and driver channels)", "more cost, mass and current",
                    x => With(x, y => y.Drive!.DrivenWheels = y.Drive.Wheels));
            if (s.Terrain.Mu < 1.0)
                yield return new("tyres", "Grippier tyres (rubber or TPU)", "More grip for slopes and acceleration.", "low", "slightly more rolling resistance",
                    x => With(x, y => { y.Terrain.Mu = Math.Min(1.1, y.Terrain.Mu * 1.25); y.Terrain.Crr *= 1.1; y.Drive!.Tyre = "rubber"; }));
            yield return new("track-wide", "Widen the track by 25%", "Wider stance resists sideways tipping and fast turns.", "medium (new chassis plate)", "wider robot, slower spin",
                x => With(x, y => { y.Drive!.TrackM = (y.Drive.TrackM ?? y.WidthM) * 1.25; y.WidthM *= 1.25; }));
            yield return new("wheelbase-long", "Lengthen the wheelbase by 25%", "Resists wheelies, fore/aft tipping and the arm's overturning moment.", "medium", "longer robot, more skid-steer scrub",
                x => With(x, y => { y.Drive!.WheelbaseM = (y.Drive.WheelbaseM ?? y.LengthM * 0.7) * 1.25; y.LengthM *= 1.25; }));
        }
        yield return new("cog-low", "Lower the centre of gravity by 25% (battery at the bottom)", "A low centre of gravity raises every tipping limit.", "low (move the battery and heavy boards down)", "less ground clearance for the battery bay",
            x => With(x, y => y.CogHeightM = y.CogM * 0.75));
        if (s.Battery is { } b)
        {
            var bigger = RobotParts.Batteries.Where(c => Math.Abs(c.VoltageV - b.VoltageV) < 1.0 && c.CapacityAh > b.CapacityAh * 1.3).OrderBy(c => c.CapacityAh).FirstOrDefault();
            yield return bigger is not null
                ? new("battery-bigger", $"Switch to {bigger.Name}", "More capacity at the same voltage.", "low", $"+{(bigger.MassKg - b.MassKg) * 1000:0} g",
                    x => With(x, y => y.Battery = RobotParts.Copy(bigger)))
                : new("battery-bigger", "Battery with 50% more capacity", "More run time.", "low", "+50% battery mass",
                    x => With(x, y => { y.Battery!.CapacityAh *= 1.5; y.Battery.MassKg *= 1.5; y.Battery.Name += " (1.5× capacity)"; }));
            var higherC = RobotParts.Batteries.Where(c => Math.Abs(c.VoltageV - b.VoltageV) < 1.0 && (c.MaxCurrentA ?? 0) > (b.MaxCurrentA ?? 0) * 1.5).OrderBy(c => c.MassKg).FirstOrDefault();
            if (higherC is not null)
                yield return new("battery-current", $"Switch to {higherC.Name} (higher discharge)", "Handles stall and peak currents.", "low", $"{(higherC.MassKg - b.MassKg) * 1000:+0;-0} g",
                    x => With(x, y => y.Battery = RobotParts.Copy(higherC)));
        }
        if (s.Printed.Count > 0)
            yield return new("infill", "Print at 15% infill with 3 walls", "Lighter printed parts (weight reduction).", "low (re-print)", "slightly weaker parts: re-check stress",
                x => With(x, y => { var before = RobotPhysics.PrintTotals(y).Grams; foreach (var p in y.Printed) p.InfillPct = Math.Min(p.InfillPct, 15); var saved = (before - RobotPhysics.PrintTotals(y).Grams) / 1000; ReduceStructure(y, saved); }));
        if (s.StructureKg > 0.2)
            yield return new("lighten", "Cut 15% of the structure mass (pockets, thinner plates)", "Less mass helps speed, slopes, run time and tipping loads.", "medium", "less stiff: re-check deflection",
                x => With(x, y => ReduceStructure(y, y.StructureKg * 0.15)));
        if (s.Arm is { } arm)
        {
            var off = Kinematics.HasYawBase(arm) ? 1 : 0;
            for (var i = off; i < arm.Links.Count; i++)
            {
                var idx = i;
                var l = arm.Links[i];
                if (l.Joint is not { } j || l.Axis != "pitch") continue;
                var up = RobotParts.Motors.Where(m => m.Type == "servo" && m.StallTorqueNm > j.StallTorqueNm * 1.3).OrderBy(m => m.StallTorqueNm).FirstOrDefault();
                if (up is not null)
                    yield return new($"servo-{idx}", $"{(l.Name.Length > 0 ? l.Name : $"Joint {idx + 1}")}: switch to {up.Name}", "More holding torque at that joint.", "low (same mounting pattern for standard servos)", $"+{(up.MassKg - j.MassKg) * 1000:0} g further out on the arm",
                        x => With(x, y => y.Arm!.Links[idx].Joint = RobotParts.Copy(up)));
                yield return new($"gear-joint-{idx}", $"{(l.Name.Length > 0 ? l.Name : $"Joint {idx + 1}")}: add 2:1 gearing", "Doubles the joint torque.", "medium (printed gear pair)", "half the joint speed, some backlash",
                    x => With(x, y => y.Arm!.Links[idx].GearRatio *= 2));
            }
            yield return new("arm-lighter", "Lighten the arm links by 30% (pockets, carbon or thinner walls)", "Joint torques fall with every gram near the tip.", "medium", "less stiff: re-check deflection",
                x => With(x, y => { foreach (var l in y.Arm!.Links) l.MassKg *= 0.7; }));
        }
        foreach (var beam in s.Beams)
        {
            var name = beam.Name;
            yield return new($"beam-deeper-{name}", $"{name}: make the section 30% deeper", "Stress falls with depth², deflection with depth³.", "low (redesign the part)", "a little more mass",
                x => With(x, y => { var bb = y.Beams.First(q => q.Name == name); if (bb.Section == "rect") bb.HeightM *= 1.3; else bb.WidthM *= 1.3; }));
            if (Materials.Get(beam.Material) is { Printed: true })
                yield return new($"beam-alu-{name}", $"{name}: make it from aluminium", "Much stronger and stiffer than printed plastic.", "medium (cut and drill)", "heavier, needs tools",
                    x => With(x, y => y.Beams.First(q => q.Name == name).Material = "aluminium"));
        }
        if (s.Kind == "quadcopter" && s.Rotors is { } r)
            yield return new("props", "Bigger props (+20% diameter) with matching motors", "More thrust and better hover efficiency.", "medium", "larger frame",
                x => With(x, y => { y.Rotors!.PropDiameterM *= 1.2; y.Rotors.MaxThrustN *= 1.35; }));
    }

    private static void ReduceStructure(RobotSpec y, double kg)
    {
        var total = y.StructureKg;
        if (total <= 0 || kg <= 0) return;
        foreach (var m in y.Masses) m.Kg *= Math.Max(0.1, 1 - kg / total);
    }

    private static RobotSpec? With(RobotSpec x, Action<RobotSpec> change)
    {
        var y = x.Clone();
        change(y);
        try { y.Validate(); return y; } catch (Jarvis.Core.Tools.ToolException) { return null; }
    }

    /// <summary>Key numbers for before/after tables: id, label, unit, higher is better.</summary>
    private static readonly (string Id, string Label, string Unit, bool Higher)[] KeyNumbers =
    [
        ("topSpeed", "Top speed", "m/s", true), ("runTime", "Run time", "min", true), ("maxSlope", "Max slope", "°", true),
        ("tipAngle", "Tipping angle", "°", true), ("mass", "Mass", "kg", false), ("cost", "Cost", "", false),
        ("shoulderTorque", "Shoulder torque", "N·m", false), ("reach", "Reach", "m", true), ("brakeDistance", "Braking distance", "m", false),
    ];

    public static List<BeforeAfter> Compare(RobotAnalysis before, RobotAnalysis after, IEnumerable<string>? focusChecks = null)
    {
        var rows = new List<BeforeAfter>();
        foreach (var (id, label, unit, higher) in KeyNumbers)
            if (before[id] is { } b && after[id] is { } a && Math.Abs(a - b) > 1e-9 * Math.Max(1, Math.Abs(b)))
                rows.Add(new BeforeAfter(label, b, a, unit, higher, Math.Abs(b) > 0 && Math.Abs(a / b - 1) >= 0.05));
        var focus = focusChecks?.ToHashSet();
        foreach (var c in before.Checks.Where(c => focus is null || focus.Contains(c.Id)))
            if (after.Check(c.Id) is { } ac && Math.Abs(ac.MarginPct - c.MarginPct) > 0.5)
                rows.Add(new BeforeAfter($"{c.Title} margin", c.MarginPct, ac.MarginPct, "%", true, !c.Pass && ac.Pass));
        return rows;
    }

    /// <summary>Ranked suggestions: each candidate is applied to a copy, the physics re-run, and scored on what it fixes.</summary>
    public static List<Suggestion> Suggest(RobotSpec spec, HwDesign? design = null, int max = 6, string? area = null)
    {
        var before = RobotPhysics.Analyze(spec, design);
        var weak = Bottlenecks(before).Select(b => b.Check).ToHashSet();
        var failing = before.Checks.Where(c => !c.Pass).Select(c => c.Id).ToHashSet();
        var list = new List<Suggestion>();
        foreach (var cand in Candidates(spec))
        {
            if (area is { Length: > 0 } && !Matches(cand, area)) continue;
            var afterSpec = cand.Apply(spec);
            if (afterSpec is null) continue;
            RobotAnalysis after;
            try { after = RobotPhysics.Analyze(afterSpec, design); } catch (Jarvis.Core.Tools.ToolException) { continue; }
            var fixedChecks = failing.Count(id => after.Check(id) is { Pass: true });
            var broken = after.Checks.Count(c => !c.Pass && before.Check(c.Id) is not { Pass: false });
            // Score: fixed failures dominate; then margin gained on the weak checks; new failures are heavily penalised.
            double gain = 0;
            foreach (var id in weak)
                if (before.Check(id) is { } b && after.Check(id) is { } a) gain += Math.Clamp(a.MarginPct - b.MarginPct, -200, 200);
            var table = Compare(before, after, weak.Count > 0 ? weak : null);
            var keyGain = table.Where(t => t.Unit != "%").Sum(t => Math.Clamp(t.Better ? Math.Abs(t.ChangePct) : -Math.Abs(t.ChangePct), -50, 50)) * 0.2;
            var score = fixedChecks * 100 + gain * 0.5 + keyGain - broken * 150;
            var costDelta = RobotPhysics.Cost(afterSpec, design) - RobotPhysics.Cost(spec, design);
            if (fixedChecks == 0 && gain <= 0.5 && keyGain <= 0.5) continue;
            list.Add(new Suggestion(cand.Id, cand.Title, cand.Why, cand.Effort, costDelta, cand.SideEffects, afterSpec, table, fixedChecks, broken, score));
        }
        return list.OrderByDescending(s => s.Score).Take(Math.Clamp(max, 1, 20)).ToList();
    }

    private static bool Matches(Candidate c, string area) => area.ToLowerInvariant() switch
    {
        "weight" or "mass" => c.Id is "lighten" or "infill" or "arm-lighter" or "wheel-small",
        "cost" => c.Id is "infill" or "lighten",
        "stability" => c.Id is "cog-low" or "track-wide" or "wheelbase-long",
        "efficiency" or "runtime" => c.Id.StartsWith("battery") || c.Id is "lighten" or "infill" or "gear-down",
        "speed" => c.Id is "gear-down" or "wheel-big" or "motor-faster",
        "torque" or "power" => c.Id is "gear-up" or "wheel-small" or "motor-stronger" or "drive-all" || c.Id.StartsWith("servo-") || c.Id.StartsWith("gear-joint-"),
        "reliability" or "strength" => c.Id.StartsWith("beam-") || c.Id is "motor-stronger" or "battery-current",
        _ => true,
    };

    public static string SuggestionsMarkdown(RobotAnalysis before, IReadOnlyList<Suggestion> list)
    {
        var sb = new StringBuilder("## Weak points\n");
        var bn = Bottlenecks(before);
        if (bn.Count == 0) sb.AppendLine("\nNo failing or tight checks. The suggestions below are optional gains.");
        foreach (var b in bn) sb.AppendLine($"- {(b.Failing ? "✖" : "⚠")} {b.Problem}");
        sb.AppendLine("\n## Suggested changes (ranked)\n");
        if (list.Count == 0) sb.AppendLine("No change in the catalogue improves this design. Try robot_improve with mode optimise, or change the requirements.");
        var i = 1;
        foreach (var s in list)
        {
            sb.AppendLine($"### {i++}. {s.Title} — {s.Effect}");
            sb.AppendLine($"{s.Why} Effort: {s.Effort}. Cost: {(s.CostDelta == 0 ? "no change" : $"{s.CostDelta:+0.##;-0.##}")}. Side effects: {s.SideEffects}." +
                (s.FixedChecks > 0 ? $" **Fixes {s.FixedChecks} failing check(s).**" : "") + (s.BrokenChecks > 0 ? $" ⚠ Breaks {s.BrokenChecks} check(s)." : ""));
            if (s.Table.Count > 0)
            {
                sb.AppendLine("\n| | Before | After | Change |\n|---|---|---|---|");
                foreach (var r in s.Table) sb.AppendLine($"| {r.Quantity} | {(r.Unit == "%" ? $"{r.Before:+0;-0}%" : Eng.Format(r.Before, r.Unit))} | {(r.Unit == "%" ? $"{r.After:+0;-0}%" : Eng.Format(r.After, r.Unit))} | {(r.Unit == "%" ? $"{r.After - r.Before:+0;-0} pts" : $"{r.ChangePct:+0;-0}%")}{(r.Better ? " ✓" : "")} |");
            }
            sb.AppendLine($"\n_Apply with robot_improve mode apply, suggestion \"{s.Id}\"._\n");
        }
        return sb.ToString();
    }

    // ---------- Optimisation (FR-RI5) ----------

    public static readonly string[] Goals = ["speed", "runtime", "payload", "slope", "mass", "cost", "balanced"];

    /// <summary>
    /// Exhaustive search over gear ratio, wheel size, motor and battery (and arm servos), keeping only designs where every
    /// check passes and the limits hold, maximising the goal. Deterministic: the same spec gives the same answer.
    /// </summary>
    public static OptimiseResult Optimise(RobotSpec spec, string goal, HwDesign? design = null)
    {
        goal = goal.Trim().ToLowerInvariant();
        if (!Goals.Contains(goal)) throw new Jarvis.Core.Tools.ToolException($"Goal must be one of: {string.Join(", ", Goals)}.");
        var before = RobotPhysics.Analyze(spec, design);
        var variants = new List<RobotSpec>();
        if (spec.Drive is { Motor: not null } d)
        {
            var motors = RobotParts.Motors.Where(m => m.Type == "dc").Append(d.Motor!).DistinctBy(m => m.Name).ToList();
            var batteries = spec.Battery is null ? new List<BatterySpec?> { null } : RobotParts.Batteries.Append(spec.Battery).DistinctBy(b => b.Name).Select(b => (BatterySpec?)b).ToList();
            double[] gears = [0.5, 0.67, 0.8, 1, 1.25, 1.5, 2, 3];
            double[] wheels = [0.042, 0.048, 0.060, 0.065, 0.080, 0.090, 0.100, 0.130, 0.150];
            foreach (var m in motors)
                foreach (var b in batteries)
                    foreach (var gr in gears)
                        foreach (var w in wheels)
                        {
                            var y = spec.Clone();
                            y.Drive!.Motor = RobotParts.Copy(m);
                            if (b is not null) y.Battery = RobotParts.Copy(b);
                            y.Drive.GearRatio = d.GearRatio * gr;
                            y.Drive.WheelDiameterM = w;
                            variants.Add(y);
                        }
        }
        else if (spec.Arm is { } arm)
        {
            var servos = RobotParts.Motors.Where(m => m.Type == "servo").ToList();
            var pitch = arm.Links.Select((l, i) => (l, i)).Where(x => x.l.Axis == "pitch" && x.l.Joint is not null).Select(x => x.i).Take(3).ToList();
            IEnumerable<int[]> combos = [[]];
            foreach (var _ in pitch) combos = combos.SelectMany(c => Enumerable.Range(0, servos.Count).Select(k => c.Append(k).ToArray()));
            double[] scales = [0.8, 0.9, 1.0, 1.1, 1.25];
            foreach (var combo in combos)
                foreach (var sc in scales)
                {
                    var y = spec.Clone();
                    for (var k = 0; k < pitch.Count; k++) y.Arm!.Links[pitch[k]].Joint = RobotParts.Copy(servos[combo[k]]);
                    foreach (var l in y.Arm!.Links.Where(l => l.Axis == "pitch")) { l.LengthM *= sc; l.MassKg *= sc; }
                    variants.Add(y);
                }
        }
        else throw new Jarvis.Core.Tools.ToolException("Optimisation needs a drive (wheels and motor) or an arm in the robot spec.");

        double Score(RobotSpec y, RobotAnalysis a) => goal switch
        {
            "speed" => a["topSpeed"] ?? 0,
            "runtime" => a["runTime"] ?? 0,
            "payload" => y.HasArm ? MaxArmPayload(y) : (a["maxSlope"] ?? 0) * 0 + MaxDrivePayload(y),
            "slope" => a["maxSlope"] ?? 0,
            "mass" => -y.TotalKg,
            "cost" => -RobotPhysics.Cost(y, design),
            _ => a.Checks.Where(c => c.Pass).Sum(c => Math.Min(100, Math.Log(1 + Math.Max(0, c.MarginPct)) * 10)),
        };

        RobotSpec? best = null; RobotAnalysis? bestA = null; double bestScore = double.NegativeInfinity;
        var feasible = 0;
        foreach (var y in variants)
        {
            RobotAnalysis a;
            try { a = RobotPhysics.Analyze(y, design); } catch (Jarvis.Core.Tools.ToolException) { continue; }
            if (!a.AllPass) continue;
            feasible++;
            var sc = Score(y, a);
            if (sc > bestScore + 1e-9) { best = y; bestA = a; bestScore = sc; }
        }
        var baseScore = Score(spec, before);
        if (best is null || bestA is null)
            return new OptimiseResult(goal, spec, baseScore, baseScore, Unit(goal), variants.Count, 0, ["No combination in the catalogue passes every check within the limits. Relax a limit or target (robot_design), or add parts to the spec."], []);
        return new OptimiseResult(goal, best, baseScore, bestScore, Unit(goal), variants.Count, feasible, Changes(spec, best), Compare(before, bestA));
    }

    private static string Unit(string goal) => goal switch { "speed" => "m/s", "runtime" => "min", "payload" => "kg", "slope" => "°", "mass" => "kg", "cost" => "", _ => "points" };

    private static double MaxDrivePayload(RobotSpec y)
    {
        double lo = 0, hi = Math.Max(1, y.TotalKg * 20);
        for (var i = 0; i < 12; i++)
        {
            var mid = (lo + hi) / 2;
            var c = y.Clone(); c.PayloadKg = mid;
            if (RobotPhysics.Analyze(c).Checks.Where(x => x.Id is "drive-continuous" or "traction" or "drive-peak").All(x => x.Pass)) lo = mid; else hi = mid;
        }
        return lo;
    }

    private static double MaxArmPayload(RobotSpec y) => RobotSim.RunOne(y, "arm-payload", SimVariation.Nominal, false)["maxPayloadKg"];

    public static List<string> Changes(RobotSpec a, RobotSpec b)
    {
        var list = new List<string>();
        if (a.Drive is { } da && b.Drive is { } db)
        {
            if (da.Motor?.Name != db.Motor?.Name) list.Add($"drive motor: {da.Motor?.Name} → {db.Motor?.Name}");
            if (Math.Abs(da.GearRatio - db.GearRatio) > 1e-9) list.Add($"gear ratio: {da.GearRatio:0.##} → {db.GearRatio:0.##}");
            if (Math.Abs(da.WheelDiameterM - db.WheelDiameterM) > 1e-9) list.Add($"wheel diameter: {da.WheelDiameterM * 1000:0} → {db.WheelDiameterM * 1000:0} mm");
            if (da.DrivenWheels != db.DrivenWheels) list.Add($"driven wheels: {da.DrivenWheels} → {db.DrivenWheels}");
            if ((da.TrackM ?? a.WidthM) is var ta && (db.TrackM ?? b.WidthM) is var tb && Math.Abs(ta - tb) > 1e-9) list.Add($"track: {ta * 1000:0} → {tb * 1000:0} mm");
            if ((da.WheelbaseM ?? a.LengthM * 0.7) is var wa && (db.WheelbaseM ?? b.LengthM * 0.7) is var wbb && Math.Abs(wa - wbb) > 1e-9) list.Add($"wheelbase: {wa * 1000:0} → {wbb * 1000:0} mm");
        }
        if (a.Battery?.Name != b.Battery?.Name || Math.Abs((a.Battery?.CapacityAh ?? 0) - (b.Battery?.CapacityAh ?? 0)) > 1e-9) list.Add($"battery: {a.Battery?.Name} → {b.Battery?.Name}");
        if (Math.Abs(a.CogM - b.CogM) > 1e-9) list.Add($"centre of gravity: {a.CogM * 1000:0} → {b.CogM * 1000:0} mm");
        if (Math.Abs(a.StructureKg - b.StructureKg) > 1e-6) list.Add($"structure mass: {a.StructureKg * 1000:0} → {b.StructureKg * 1000:0} g");
        if (Math.Abs(a.Terrain.Mu - b.Terrain.Mu) > 1e-9) list.Add($"tyre grip μ: {a.Terrain.Mu:0.##} → {b.Terrain.Mu:0.##}");
        if (a.Arm is { } aa && b.Arm is { } ab)
            for (var i = 0; i < Math.Min(aa.Links.Count, ab.Links.Count); i++)
            {
                var n = aa.Links[i].Name.Length > 0 ? aa.Links[i].Name : $"joint {i + 1}";
                if (aa.Links[i].Joint?.Name != ab.Links[i].Joint?.Name) list.Add($"{n}: {aa.Links[i].Joint?.Name} → {ab.Links[i].Joint?.Name}");
                if (Math.Abs(aa.Links[i].GearRatio - ab.Links[i].GearRatio) > 1e-9) list.Add($"{n} gearing: {aa.Links[i].GearRatio:0.##} → {ab.Links[i].GearRatio:0.##}");
                if (Math.Abs(aa.Links[i].LengthM - ab.Links[i].LengthM) > 1e-9) list.Add($"{n} length: {aa.Links[i].LengthM * 1000:0} → {ab.Links[i].LengthM * 1000:0} mm");
            }
        for (var i = 0; i < Math.Min(a.Beams.Count, b.Beams.Count); i++)
        {
            if (a.Beams[i].Material != b.Beams[i].Material) list.Add($"{a.Beams[i].Name}: {a.Beams[i].Material} → {b.Beams[i].Material}");
            if (Math.Abs(a.Beams[i].HeightM - b.Beams[i].HeightM) > 1e-9 || Math.Abs(a.Beams[i].WidthM - b.Beams[i].WidthM) > 1e-9) list.Add($"{a.Beams[i].Name}: section enlarged");
        }
        if (a.Printed.Sum(p => p.InfillPct) != b.Printed.Sum(p => p.InfillPct)) list.Add("printed parts infill lowered");
        return list;
    }

    public static string OptimiseMarkdown(OptimiseResult r)
    {
        var sb = new StringBuilder($"## Optimisation — goal: {r.Goal}\n\nSearched {r.Evaluated} combinations; {r.Feasible} pass every check within the limits.\n");
        if (r.Feasible == 0) { sb.AppendLine("\n" + string.Join("\n", r.Changes)); return sb.ToString(); }
        sb.AppendLine($"\n**Best:** {Eng.Format(r.Before, r.Unit)} → **{Eng.Format(r.After, r.Unit)}**{(r.Before != 0 ? $" ({(r.After / r.Before - 1) * 100:+0;-0}%)" : "")}");
        sb.AppendLine(r.Changes.Count == 0 ? "\nThe current design is already the best in the catalogue for this goal." : "\n**Changes:**\n" + string.Join("\n", r.Changes.Select(c => "- " + c)));
        if (r.Table.Count > 0)
        {
            sb.AppendLine("\n| | Before | After | Change |\n|---|---|---|---|");
            foreach (var t in r.Table.Where(t => t.Unit != "%")) sb.AppendLine($"| {t.Quantity} | {Eng.Format(t.Before, t.Unit)} | {Eng.Format(t.After, t.Unit)} | {t.ChangePct:+0;-0}% |");
        }
        sb.AppendLine("\n_Apply with robot_improve mode apply, suggestion \"optimise:" + r.Goal + "\"._");
        return sb.ToString();
    }

    // ---------- Failure modes (FR-RI7) and safety (FR-RI8, RI9) ----------

    public static List<FailureMode> Fmea(RobotSpec s, RobotAnalysis a)
    {
        var list = new List<FailureMode>();
        int L(string id, int dflt) => a.Check(id) is { } c ? (!c.Pass ? 5 : c.Tight ? 4 : 2) : dflt;
        if (s.Drive is { Motor: not null })
        {
            list.Add(new("Drive motors", "Overheat or stall on slopes / pushing", 3, L("motor-heat", 2), "Gear for margin, current-limit the driver, add a thermal cut-off in firmware (stall > 2 s → stop)."));
            list.Add(new("Motor driver", "Burns out from stall current", 4, L("battery-current", 3), "Driver rated above the stall current, fuse the motor supply, soft-start the PWM."));
            list.Add(new("Wheels / hubs", "Set screw slips on the shaft (D-shaft)", 2, 3, "Use D-shaft hubs with thread-locker; check after the first runs."));
            list.Add(new("Chassis", "Tips over on slopes or in fast turns", 3, L("tip-slope", 2), "Battery low and central, limit acceleration and turn speed in firmware."));
        }
        if (s.Battery is { } b)
        {
            list.Add(new("Battery", b.Chemistry is "lipo" or "li-ion" ? "Over-discharge, puncture or short (fire risk)" : "Over-discharge", b.Chemistry is "lipo" or "li-ion" ? 5 : 3, s.Safety.BatteryStrapped ? 1 : 3,
                "Low-voltage cut-off (3.3 V/cell), strap it down in a protected bay, fuse at the battery, charge in a LiPo bag."));
            list.Add(new("Battery connector", "Loosens with vibration → brown-outs and resets", 3, 3, "XT30/XT60 connectors, strain relief, bulk capacitor at the driver."));
        }
        if (s.Arm is { } arm)
        {
            list.Add(new("Arm servos", "Stall and burn out holding a load at full reach", 3, arm.Links.Select((l, i) => L($"joint-{i}", 2)).DefaultIfEmpty(2).Max(), "Torque margin ≥ 1.5×, rest pose when idle, limit time at full extension."));
            list.Add(new("Servo horns / couplers", "Strip under shock loads", 2, 3, "Metal horns on the shoulder and elbow, avoid sudden stops."));
            list.Add(new("Gripper", "Drops the payload", 2, 3, "Grip force check, rubber pads, closed-loop on servo position."));
        }
        if (s.Kind == "quadcopter") list.Add(new("Propellers", "Prop strike or failure", 5, 3, "Prop guards, arming switch, failsafe on signal loss."));
        if (s.Kind == "rov") list.Add(new("Hull / seals", "Leak floods the electronics", 5, 3, "Pressure-test the enclosure dry, double O-rings, leak sensor that surfaces the ROV."));
        foreach (var beam in s.Beams)
            list.Add(new(beam.Name, "Cracks or bends under load", 3, Math.Max(L($"beam-{beam.Name}-stress", 2), L($"beam-{beam.Name}-deflection", 2)), "Keep stress below the derated limit, print with the load along the layers, add fillets at corners."));
        list.Add(new("Wiring", "Connector or wire pulls out", 3, 3, "Strain relief, cable ties, crimped connectors instead of breadboard jumpers."));
        list.Add(new("Controller", "Brown-out reset when motors start", 3, 3, "Separate regulator for logic, bulk capacitor across the motor supply, common ground."));
        return list.OrderByDescending(f => f.Risk).ToList();
    }

    public static List<SafetyItem> SafetyReview(RobotSpec s, RobotAnalysis a, HwDesign? design = null)
    {
        var items = new List<SafetyItem>();
        var energy = 0.5 * s.TotalKg * Math.Pow(a["topSpeed"] ?? s.Targets.SpeedMps, 2);
        var big = s.TotalKg > 2 || energy > 2 || s.HasArm || s.Kind == "quadcopter";
        items.Add(new("Emergency stop", "Hardware or wireless e-stop that cuts motor power", s.Safety.EStop, "Add an e-stop switch in the motor supply (or a wireless kill that disables the driver), within reach.", big));
        var fuse = s.Safety.Fused || design?.Parts.Any(p => p.Part.Contains("fuse", StringComparison.OrdinalIgnoreCase)) == true;
        items.Add(new("Electrical", "Fuse at the battery", fuse, "Add a fuse (blade or polyfuse) rated just above the peak current, close to the battery.", true));
        if (s.Battery is { Chemistry: "lipo" or "li-ion" })
            items.Add(new("Battery", "Battery strapped down in a protected bay", s.Safety.BatteryStrapped, "Velcro strap plus a bay that protects the pack from punctures; never mount it where a crash crushes it.", true));
        var vmax = a["topSpeed"] ?? 0;
        if (vmax > 1.5) items.Add(new("Speed", "Software speed limit for testing indoors", s.Safety.SpeedLimitMps is { } lim && lim <= 1.5, "Limit to ≤ 1.5 m/s indoors (firmware constant) until tested.", true));
        if (s.HasArm || s.Drive?.GearRatio > 1 || s.Kind is "quadcopter" or "hexapod" or "quadruped")
            items.Add(new("Pinch points", s.Kind == "quadcopter" ? "Prop guards" : "Gears, belts and gripper covered or out of reach", s.Safety.Guards, s.Kind == "quadcopter" ? "Fit prop guards for indoor flying; arm only with a switch." : "Cover gears and belts; limit gripper force; keep fingers out of the arm's reach while powered.", s.Kind == "quadcopter" || s.HasArm));
        if (s.Beams.Any(b => b.Material is "aluminium" or "steel" or "acrylic" or "carbon") || s.Masses.Any(m => m.Name.Contains("alumin", StringComparison.OrdinalIgnoreCase)))
            items.Add(new("Edges", "Cut edges deburred and corners rounded", s.Safety.EdgesDeburred, "Deburr metal and carbon edges, round acrylic corners; wear a mask when sanding carbon.", false));
        items.Add(new("Failsafe", "Motors stop on lost signal or software crash (watchdog)", s.Safety.EStop && s.Safety.SpeedLimitMps is not null, "Enable the watchdog; stop motors if no command arrives for 500 ms.", false));
        if (a.Checks.FirstOrDefault(c => c.Id.StartsWith("tip")) is { Pass: false })
            items.Add(new("Stability", "Robot cannot tip over in normal use", false, "Fix the tipping checks before running on slopes or near people.", true));
        return items;
    }

    public static string SafetyMarkdown(IReadOnlyList<SafetyItem> items, IReadOnlyList<FailureMode> fmea)
    {
        var sb = new StringBuilder("## Mechanical safety review\n\n| Area | Item | Status | Action |\n|---|---|---|---|\n");
        foreach (var i in items.OrderBy(i => i.Ok).ThenByDescending(i => i.Must))
            sb.AppendLine($"| {i.Area} | {i.Item} | {(i.Ok ? "✓" : i.Must ? "**✖ required**" : "○ recommended")} | {(i.Ok ? "" : i.Action)} |");
        sb.AppendLine("\n## Failure modes (FMEA)\n\n| Item | Failure | Severity | Likelihood | Risk | Prevention |\n|---|---|---|---|---|---|");
        foreach (var f in fmea) sb.AppendLine($"| {f.Item} | {f.Failure} | {f.Severity} | {f.Likelihood} | {f.Risk} | {f.Prevention} |");
        sb.AppendLine("\n_Severity and likelihood 1–5; likelihood comes from the physics margins where a check exists._");
        return sb.ToString();
    }

    /// <summary>FR-RI9: the design review checklist exported with the project report.</summary>
    public static string ChecklistMarkdown(RobotSpec s, RobotAnalysis a, HwDesign? design = null)
    {
        var sb = new StringBuilder("## Design review checklist\n\n");
        foreach (var c in a.Checks) sb.AppendLine($"- [{(c.Pass ? "x" : " ")}] {c.Title} ({c.MarginPct:+0;-0}% margin)");
        foreach (var i in SafetyReview(s, a, design)) sb.AppendLine($"- [{(i.Ok ? "x" : " ")}] {i.Area}: {i.Item}");
        sb.AppendLine("- [ ] Motor and battery values checked against the datasheets of the parts bought");
        sb.AppendLine("- [ ] First power-on with wheels off the ground / arm unloaded");
        sb.AppendLine("- [ ] Simulation scenarios run and compared with the hand calculations");
        return sb.ToString();
    }
}
