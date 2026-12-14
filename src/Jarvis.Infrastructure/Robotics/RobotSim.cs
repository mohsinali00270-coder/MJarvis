using System.Text;
using Jarvis.Infrastructure.Electronics;

namespace Jarvis.Infrastructure.Robotics;

public sealed record SimScenario(string Id, string Title, string Description, Func<RobotSpec, bool> Applies);

/// <summary>Random variations for one robustness run (FR-RS8). Nominal = all ones, no noise.</summary>
public sealed record SimVariation(double Mass = 1, double Friction = 1, double Rolling = 1, double Motor = 1, double Battery = 1, double SensorNoiseM = 0)
{
    public static readonly SimVariation Nominal = new();
    public static SimVariation Random(Random rng) => new(
        Mass: 1 + (rng.NextDouble() * 2 - 1) * 0.10,
        Friction: 1 + (rng.NextDouble() * 2 - 1) * 0.20,
        Rolling: 1 + (rng.NextDouble() * 2 - 1) * 0.30,
        Motor: 1 + (rng.NextDouble() * 2 - 1) * 0.10,
        Battery: 1 - rng.NextDouble() * 0.10,
        SensorNoiseM: rng.NextDouble() * 0.003);
}

public sealed record SimSample(double T, double X, double V, double CurrentA, double Soc);

/// <summary>FR-RS7: the metrics of one run.</summary>
public sealed class SimRun
{
    public required string Scenario { get; init; }
    public bool Success { get; set; }
    public string Outcome { get; set; } = "";
    public Dictionary<string, double> Metrics { get; } = [];
    public List<SimSample> Trace { get; } = [];
    public List<string> Events { get; } = [];
    public double this[string k] => Metrics.GetValueOrDefault(k);
}

public sealed record SimComparison(string Quantity, double Simulated, double Calculated, string Unit)
{
    public double DiffPct => Calculated == 0 ? 0 : (Simulated / Calculated - 1) * 100;
    /// <summary>FR-RS9: differences over 15% are flagged for a look.</summary>
    public bool Flagged => Math.Abs(DiffPct) > 15;
}

public sealed class SimReport
{
    public required RobotSpec Spec { get; init; }
    public List<SimRun> Runs { get; } = [];
    /// <summary>Scenario → (successes, runs) over the robustness runs.</summary>
    public Dictionary<string, (int Ok, int Total)> Robustness { get; } = [];
    public List<SimComparison> Comparisons { get; } = [];
    public int MonteCarlo { get; init; }
    public int Seed { get; init; }
    public bool Passed => Runs.All(r => r.Success) && Robustness.Values.All(v => v.Total == 0 || v.Ok >= 0.9 * v.Total);

    public string Summary => $"{Runs.Count(r => r.Success)}/{Runs.Count} scenarios passed" +
        (Robustness.Count > 0 ? $", robustness {Robustness.Values.Sum(v => v.Ok)}/{Robustness.Values.Sum(v => v.Total)} runs" : "") +
        (Comparisons.Any(c => c.Flagged) ? $", {Comparisons.Count(c => c.Flagged)} sim/calc differences over 15%" : "");

    /// <summary>FR-RS10: setup, scenarios, metrics, robustness, comparison and a pass/fail summary.</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder($"## Simulation report — {(Passed ? "PASS" : "FAIL")}\n\n{Summary}.\n");
        sb.AppendLine($"\n**Setup:** {Spec.Kind}, {Spec.TotalKg:0.###} kg, built-in rigid-body simulator (1 ms–50 ms steps, DC motor torque–speed model with battery sag, traction limit, tipping checks)" +
            (MonteCarlo > 0 ? $"; {MonteCarlo} robustness runs per scenario with mass ±10%, friction ±20%, rolling resistance ±30%, motor strength ±10%, battery −10%, sensor noise up to 3 mm (seed {Seed})." : "."));
        sb.AppendLine("\n| Scenario | Result | Key metrics | Robustness |\n|---|---|---|---|");
        foreach (var r in Runs)
        {
            var title = RobotSim.Scenarios.FirstOrDefault(s => s.Id == r.Scenario)?.Title ?? r.Scenario;
            var rob = Robustness.TryGetValue(r.Scenario, out var x) && x.Total > 0 ? $"{x.Ok}/{x.Total} ({100.0 * x.Ok / x.Total:0}%)" : "—";
            sb.AppendLine($"| {title} | {(r.Success ? "PASS" : "**FAIL**")}: {r.Outcome} | {string.Join(", ", r.Metrics.Select(m => $"{m.Key} {Fmt(m.Key, m.Value)}"))} | {rob} |");
        }
        if (Comparisons.Count > 0)
        {
            sb.AppendLine("\n**Simulation vs hand calculation:**\n\n| Quantity | Simulated | Calculated | Difference |\n|---|---|---|---|");
            foreach (var c in Comparisons) sb.AppendLine($"| {c.Quantity} | {Eng.Format(c.Simulated, c.Unit)} | {Eng.Format(c.Calculated, c.Unit)} | {c.DiffPct:+0.#;-0.#}%{(c.Flagged ? " ⚠" : "")} |");
            if (Comparisons.Any(c => c.Flagged)) sb.AppendLine("\n⚠ Differences over 15% mean an assumption differs between the two (battery sag, duty cycle, traction limits). Check the inputs before trusting either number.");
        }
        foreach (var r in Runs.Where(r => r.Events.Count > 0))
            sb.AppendLine($"\n_{r.Scenario}:_ " + string.Join("; ", r.Events.Distinct().Take(6)));
        sb.AppendLine("\n_Built-in simulator for fast design loops. Export the MJCF or URDF (robot_export) to run the same robot in MuJoCo, PyBullet or Gazebo._");
        return sb.ToString();
    }

    private static string Fmt(string key, double v) => key switch
    {
        _ when key.EndsWith("Pct") => $"{v:0.#}%",
        _ when key.EndsWith("Mps") => $"{v:0.###} m/s",
        _ when key.EndsWith("S") => $"{v:0.##} s",
        _ when key.EndsWith("Min") => $"{v:0.#} min",
        _ when key.EndsWith("Wh") => $"{v:0.###} Wh",
        _ when key.EndsWith("A") => $"{v:0.##} A",
        _ when key.EndsWith("Nm") => $"{v:0.###} N·m",
        _ when key.EndsWith("Kg") => $"{v:0.###} kg",
        _ when key.EndsWith("Mm") => $"{v:0.#} mm",
        _ when key.EndsWith("N") => $"{v:0.#} N",
        _ when key.EndsWith("Deg") => $"{v:0.#}°",
        _ => $"{v:0.###}",
    };
}

/// <summary>
/// FR-RS2/RS3: a built-in time-stepped simulator for the test scenarios. It uses the same motor model as the hand
/// calculations but integrates it over time with battery sag, traction limits, controller saturation and tipping,
/// so the two can be compared (FR-RS9). Heavier engines (MuJoCo, PyBullet, Gazebo) use the exported models.
/// </summary>
public static class RobotSim
{
    private const double G = 9.80665;

    public static IReadOnlyList<SimScenario> Scenarios { get; } =
    [
        new("flat", "Flat floor", "Accelerate to the target speed and drive 5 m.", s => s.IsWheeled && s.Drive?.Motor is not null),
        new("slope", "Slope climb", "Climb 3 m up the design slope from a standing start.", s => s.IsWheeled && s.Drive?.Motor is not null && s.Kind != "self-balancing"),
        new("rough", "Rough terrain", "5 m over bumps (±5°) with 20% less grip and twice the rolling resistance.", s => s.IsWheeled && s.Drive?.Motor is not null),
        new("step", "Step / obstacle", "Drive a wheel over the design step height.", s => s.IsWheeled && s.Drive?.Motor is not null && s.Terrain.StepM > 0),
        new("payload", "Maximum payload", "Heaviest payload that still climbs the design slope.", s => s.IsWheeled && s.Drive?.Motor is not null && s.Kind != "self-balancing"),
        new("course", "Obstacle course", "Drive 2 m, stop before an obstacle, turn 90°, drive 2 m, climb a half-slope ramp.", s => s.IsWheeled && s.Drive?.Motor is not null && s.Kind != "self-balancing"),
        new("line", "Line track", "Two laps of an oval line (1.5 m straights, 0.3 m radius bends) with sensor noise.", s => s.IsWheeled && s.Drive?.Motor is not null),
        new("collision", "Collision", "Hit a wall at top speed: impact force and motor stall current.", s => s.IsWheeled && s.Drive?.Motor is not null),
        new("drain", "Full battery drain", "Run the mission duty cycle until the battery is empty.", s => s.Battery is not null && (s.IsWheeled && s.Drive?.Motor is not null || s.Kind is "quadcopter" or "rov" or "arm" or "hexapod" or "quadruped")),
        new("push", "Push recovery", "Balance after a 10° push with the LQR controller.", s => s.Kind == "self-balancing" && s.Drive?.Motor is not null),
        new("pick-place", "Pick and place", "Reach out, lift the payload, swing and place it.", s => s.HasArm),
        new("arm-payload", "Maximum arm payload", "Heaviest payload every joint can hold at full extension.", s => s.HasArm),
        new("hover", "Hover and gust", "Hover, then hold position in a 5 m/s gust.", s => s.Kind == "quadcopter"),
        new("dive", "Dive and cruise", "Dive 2 m then cruise 10 m.", s => s.Kind == "rov"),
    ];

    public static IEnumerable<SimScenario> For(RobotSpec s) => Scenarios.Where(x => x.Applies(s));

    public static SimReport Run(RobotSpec spec, IEnumerable<string>? scenarios = null, int monteCarlo = 0, int seed = 42)
    {
        spec.Validate();
        var wanted = scenarios?.Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).ToHashSet();
        var list = For(spec).Where(s => wanted is null || wanted.Count == 0 || wanted.Contains(s.Id)).ToList();
        if (wanted is { Count: > 0 })
        {
            var unknown = wanted.Where(w => Scenarios.All(s => s.Id != w)).ToList();
            if (unknown.Count > 0) throw new Jarvis.Core.Tools.ToolException($"Unknown scenario(s) {string.Join(", ", unknown)}. Scenarios for this robot: {string.Join(", ", For(spec).Select(s => s.Id))}.");
        }
        if (list.Count == 0) throw new Jarvis.Core.Tools.ToolException($"No simulation scenario applies to this robot ({spec.Kind}). Add a drive motor, arm, rotors or battery to the spec.");
        monteCarlo = Math.Clamp(monteCarlo, 0, 200);
        var report = new SimReport { Spec = spec, MonteCarlo = monteCarlo, Seed = seed };
        var rng = new Random(seed);
        foreach (var sc in list)
        {
            report.Runs.Add(RunOne(spec, sc.Id, SimVariation.Nominal));
            if (monteCarlo > 0 && sc.Id is not ("payload" or "arm-payload"))
            {
                var ok = 0;
                for (var i = 0; i < monteCarlo; i++) if (RunOne(spec, sc.Id, SimVariation.Random(rng), trace: false).Success) ok++;
                report.Robustness[sc.Id] = (ok, monteCarlo);
            }
        }
        Compare(spec, report);
        return report;
    }

    public static SimRun RunOne(RobotSpec spec, string scenario, SimVariation v, bool trace = true) => scenario switch
    {
        "flat" => Drive(spec, v, scenario, [new Segment(5, 0)], trace),
        "slope" => Drive(spec, v, scenario, [new Segment(3, spec.Terrain.SlopeDeg)], trace, standingStart: true),
        "rough" => Drive(spec, v with { Friction = v.Friction * 0.8, Rolling = v.Rolling * 2 }, scenario, [new Segment(5, 0, Bumps: 5)], trace),
        "course" => Drive(spec, v, scenario, [new Segment(2, 0, StopAtEnd: true), new Segment(0, 0, TurnDeg: 90), new Segment(2, 0), new Segment(1, spec.Terrain.SlopeDeg / 2)], trace),
        "line" => Line(spec, v, trace),
        "step" => Step(spec, v),
        "payload" => MaxPayload(spec),
        "collision" => Collision(spec, v),
        "drain" => Drain(spec, v, trace),
        "push" => Push(spec, v),
        "pick-place" => PickPlace(spec, v, trace),
        "arm-payload" => ArmPayload(spec),
        "hover" => Hover(spec, v),
        "dive" => Dive(spec, v),
        _ => throw new Jarvis.Core.Tools.ToolException($"Unknown scenario '{scenario}'."),
    };

    private sealed record Segment(double LengthM, double SlopeDeg, bool StopAtEnd = false, double TurnDeg = 0, double Bumps = 0);

    /// <summary>The drivetrain as the simulator sees it, with a variation applied.</summary>
    private sealed class Plant
    {
        public double M, R, N, Gr, Eta, Crr, Mu, Share, H, Wb, Track, Ts, W0, Is, I0, Vm, Vnom, CapAh, Usable, ElecW, Duty;
        public string Chem = "lipo";
        public bool Balancer;

        public static Plant Of(RobotSpec s, SimVariation v)
        {
            var d = s.Drive!; var m = d.Motor!;
            return new Plant
            {
                M = s.TotalKg * v.Mass, R = d.WheelDiameterM / 2, N = d.DrivenWheels, Gr = d.GearRatio, Eta = d.Efficiency,
                Crr = s.Terrain.Crr * v.Rolling, Mu = s.Terrain.Mu * v.Friction, Share = (double)d.DrivenWheels / d.Wheels,
                H = s.CogM, Wb = d.WheelbaseM ?? s.LengthM * 0.7, Track = d.TrackM ?? s.WidthM,
                Ts = m.StallTorqueNm * v.Motor, W0 = m.FreeRadS, Is = m.StallCurrentA, I0 = m.FreeCurrentA, Vm = m.VoltageV,
                Vnom = s.Battery?.VoltageV ?? m.VoltageV, CapAh = (s.Battery?.CapacityAh ?? 1e9) * v.Battery, Usable = s.Battery?.UsableFraction ?? 1,
                ElecW = s.ElectronicsW, Duty = s.Targets.Duty, Chem = s.Battery?.Chemistry ?? "lipo", Balancer = s.Kind == "self-balancing",
            };
        }

        /// <summary>Battery terminal voltage from the state of charge (0–1).</summary>
        public double Vbatt(double soc) => Vnom * (Chem is "nimh" or "alkaline" ? 0.95 + 0.1 * soc : Chem == "lifepo4" ? 0.97 + 0.06 * soc : 0.9 + 0.2 * soc);

        /// <summary>Motor output at duty d and wheel speed: torque (N·m at the motor), motor current, battery current.</summary>
        public (double T, double I, double Ib) Motor(double duty, double v, double soc)
        {
            var vb = Vbatt(soc);
            var k = Math.Min(1, vb / Vm);
            var w = v / R * Gr;
            var t = Ts * k * (duty - w / (W0 * k));
            var i = I0 * (w > 0.01 ? 1 : 0) + Is * k * Math.Max(0, duty - w / (W0 * k));
            return (t, i, Math.Max(0, duty) * i);
        }

        public double TopSpeed(double soc = 1)
        {
            var k = Math.Min(1, Vbatt(soc) / Vm);
            var tflat = Crr * M * G * R / (N * Gr * Eta);
            return Math.Max(0, W0 * k * (1 - tflat / (Ts * k))) / Gr * R;
        }
    }

    private static SimRun Drive(RobotSpec s, SimVariation var, string id, IReadOnlyList<Segment> segs, bool trace, bool standingStart = false)
    {
        var p = Plant.Of(s, var);
        var run = new SimRun { Scenario = id };
        double t = 0, usedAh = 0, energyWh = 0, peakI = 0, satTime = 0, slipTime = 0, vmax = 0;
        var tips = 0;
        var wasLifting = false;
        const double dt = 0.002;
        var target = s.Targets.SpeedMps;
        var accel = s.Targets.AccelMps2;
        double v = 0;
        var success = true;
        var outcome = "completed";
        var totalDist = 0.0;
        foreach (var seg in segs)
        {
            if (seg.TurnDeg != 0)
            {
                // Turn in place: both sides at the turn speed; time from the wheel speed around the track circle.
                var arc = Math.Abs(seg.TurnDeg) * Math.PI / 180 * p.Track / 2;
                var vw = Math.Min(target, p.TopSpeed()) * 0.5;
                var tt = arc / Math.Max(1e-3, vw);
                var (tq, ii, ib) = p.Motor(Math.Clamp(vw / p.R * p.Gr / p.W0 + 0.3, 0, 1), vw, 1 - usedAh / (p.CapAh * p.Usable));
                if (s.Kind is "skid-steer" or "tracked")
                {
                    var need = p.Mu * p.M * G * p.Wb / 4 / p.Track * p.R / (Math.Max(1, p.N / 2) * p.Gr * p.Eta);
                    if (need > p.Ts * 0.95) { success = false; outcome = "could not turn in place (skid-steer scrub)"; run.Events.Add($"turning needs {need:0.###} N·m per motor, stall is {p.Ts:0.###}"); break; }
                }
                usedAh += p.N * ib * tt / 3600; energyWh += (p.N * ib * Math.Min(p.Vbatt(1), p.Vm) + p.ElecW) * tt / 3600; peakI = Math.Max(peakI, p.N * ii);
                t += tt;
                continue;
            }
            double x = 0;
            var stopped = 0.0;
            while (x < seg.LengthM)
            {
                var theta = seg.SlopeDeg * Math.PI / 180;
                if (seg.Bumps > 0) theta += seg.Bumps * Math.PI / 180 * Math.Sin(2 * Math.PI * x / 0.25);
                var soc = Math.Max(0, 1 - usedAh / (p.CapAh * p.Usable));
                // Speed profile: ramp at the target acceleration, brake to stop at the end if asked.
                var remaining = seg.LengthM - x;
                var vref = seg.StopAtEnd ? Math.Min(target, Math.Sqrt(Math.Max(0, 2 * accel * remaining))) : target;
                vref = Math.Min(vref, v + accel * dt * 1.0001);
                var w0k = p.W0 * Math.Min(1, p.Vbatt(soc) / p.Vm);
                var tsk = p.Ts * Math.Min(1, p.Vbatt(soc) / p.Vm);
                var fNeed = p.M * G * (p.Crr * Math.Cos(theta) + Math.Sin(theta)) + p.M * (vref - v) / dt * 0.2;
                var duty = vref / p.R * p.Gr / w0k + fNeed * p.R / (p.N * p.Gr * p.Eta) / tsk;
                duty = Math.Clamp(duty + 2.0 * (vref - v) / Math.Max(0.05, target), -1, 1);
                if (Math.Abs(duty) >= 0.999) satTime += dt;
                var (tq, i, ib) = p.Motor(duty, v, soc);
                var f = p.N * tq * p.Gr * p.Eta / p.R;
                var grip = p.Mu * p.M * G * Math.Cos(theta) * p.Share;
                if (Math.Abs(f) > grip) { f = Math.Sign(f) * grip; slipTime += dt; }
                var froll = p.Crr * p.M * G * Math.Cos(theta) * (v > 1e-4 ? 1 : 0);
                var a = (f - froll - p.M * G * Math.Sin(theta)) / p.M;
                v = Math.Max(seg.SlopeDeg > 0 ? -1 : 0, v + a * dt);
                x += v * dt; t += dt; totalDist += Math.Max(0, v * dt);
                vmax = Math.Max(vmax, v);
                // Tipping: pitch moment about the rear contact vs the restoring weight moment.
                var lifting = !p.Balancer && p.H * (a + G * Math.Sin(theta)) > G * Math.Cos(theta) * p.Wb / 2;
                if (lifting && !wasLifting) { tips++; run.Events.Add($"front lifted at x = {x:0.##} m"); }
                wasLifting = lifting;
                peakI = Math.Max(peakI, p.N * i);
                // The driver caps the motor at its rated voltage: battery current = PWM current × V_motor / V_batt.
                var vbNow = p.Vbatt(soc);
                var vSupply = Math.Min(vbNow, p.Vm);
                usedAh += (p.N * ib * vSupply + p.ElecW) / vbNow * dt / 3600;
                energyWh += (p.N * ib * vSupply + p.ElecW) * dt / 3600;
                if (trace && run.Trace.Count < 4000 && (int)(t / dt) % 25 == 0) run.Trace.Add(new SimSample(t, totalDist, v, p.N * ib, soc));
                if (v < 0) { success = false; outcome = $"rolled back at {x:0.##} m"; break; }
                if (v < 0.005 && t > 1 && x < seg.LengthM - 0.01 && a <= 1e-6) { stopped += dt; if (stopped > 1) { success = false; outcome = $"stalled at {x:0.##} m of {seg.LengthM} m ({seg.SlopeDeg:0.#}°)"; break; } }
                if (t > 600) { success = false; outcome = "timed out"; break; }
                if (seg.StopAtEnd && remaining < 0.02 && v < 0.02) break;
            }
            if (!success) break;
        }
        run.Metrics["timeS"] = t;
        run.Metrics["topSpeedMps"] = vmax;
        run.Metrics["energyWh"] = energyWh;
        run.Metrics["peakCurrentA"] = peakI;
        run.Metrics["saturationPct"] = t > 0 ? satTime / t * 100 : 0;
        run.Metrics["slipPct"] = t > 0 ? slipTime / t * 100 : 0;
        run.Metrics["tipEvents"] = tips;
        if (tips > 0) { success = false; outcome = "tipped (front lifted)"; }
        if (success && id == "flat" && vmax < 0.9 * target) { success = false; outcome = $"reached only {vmax:0.###} of {target:0.###} m/s"; }
        if (slipTime > 0) run.Events.Add($"wheels slipped {slipTime:0.##} s");
        if (satTime / Math.Max(t, 1e-9) > 0.5) run.Events.Add("controller at full power more than half the time (no reserve)");
        run.Success = success;
        run.Outcome = outcome;
        return run;
    }

    private static SimRun Line(RobotSpec s, SimVariation var, bool trace)
    {
        var p = Plant.Of(s, var);
        var run = new SimRun { Scenario = "line" };
        const double straight = 1.5, radius = 0.3;
        var latLimit = Math.Min(p.Mu * G, G * p.Track / 2 / p.H) * 0.7;
        var vBend = Math.Min(Math.Min(s.Targets.SpeedMps, p.TopSpeed()), Math.Sqrt(latLimit * radius));
        var vStraight = Math.Min(s.Targets.SpeedMps, p.TopSpeed());
        var a = s.Targets.AccelMps2;
        double t = 0, maxErr = 0;
        var laps = 2;
        var noise = var.SensorNoiseM;
        // Cross-track error: a first-order steering loop (bandwidth 8 rad/s, 10 ms sensor latency) entering a bend at speed v
        // sees a lateral-acceleration step v²/R; the steady error is v²/R / b² plus latency and noise.
        const double bw = 8, latency = 0.01;
        for (var lap = 0; lap < laps; lap++)
        {
            for (var k = 0; k < 2; k++)
            {
                var accelDist = Math.Max(0, (vStraight * vStraight - vBend * vBend) / (2 * a));
                var cruise = Math.Max(0, straight - 2 * accelDist);
                var vpk = cruise > 0 ? vStraight : Math.Sqrt(vBend * vBend + a * straight);
                t += cruise / Math.Max(1e-3, vpk) + 2 * (vpk - vBend) / a;
                t += Math.PI * radius / Math.Max(1e-3, vBend);
                var err = vBend * vBend / radius / (bw * bw) + vBend * latency * vBend / radius * 0.5 + 3 * noise;
                maxErr = Math.Max(maxErr, err);
            }
        }
        var length = laps * (2 * straight + 2 * Math.PI * radius);
        run.Metrics["timeS"] = t;
        run.Metrics["avgSpeedMps"] = length / t;
        run.Metrics["bendSpeedMps"] = vBend;
        run.Metrics["trackingErrorMm"] = maxErr * 1000;
        var lateral = vBend * vBend / radius;
        if (lateral > G * p.Track / 2 / p.H) { run.Success = false; run.Outcome = "tipped in a bend"; return run; }
        if (lateral > p.Mu * G) { run.Success = false; run.Outcome = "slid off in a bend"; return run; }
        run.Success = maxErr < 0.015;
        run.Outcome = run.Success ? $"stayed on the line (max error {maxErr * 1000:0.#} mm)" : $"lost the line (error {maxErr * 1000:0.#} mm > 15 mm)";
        return run;
    }

    private static SimRun Step(RobotSpec s, SimVariation var)
    {
        var p = Plant.Of(s, var);
        var run = new SimRun { Scenario = "step" };
        var h = s.Terrain.StepM;
        run.Metrics["stepMm"] = h * 1000;
        if (h >= p.R * 0.9) { run.Success = false; run.Outcome = $"step {h * 1000:0} mm is taller than the wheel can climb (r = {p.R * 1000:0} mm)"; return run; }
        var wheelLoad = p.M * G / s.Drive!.Wheels;
        var need = wheelLoad * Math.Sqrt(h * (2 * p.R - h)) / (p.R - h);
        var have = Math.Min(p.N * p.Ts * 0.9 * p.Gr * p.Eta / p.R, p.Mu * p.M * G * p.Share);
        run.Metrics["neededN"] = need;
        run.Metrics["availableN"] = have;
        run.Success = have >= need;
        run.Outcome = run.Success ? $"climbed with {(have / need - 1) * 100:0}% spare push" : $"stuck: needs {need:0.#} N, can push {have:0.#} N";
        return run;
    }

    private static SimRun MaxPayload(RobotSpec s)
    {
        var run = new SimRun { Scenario = "payload" };
        double lo = 0, hi = Math.Max(1, s.TotalKg * 20);
        bool Climbs(double kg)
        {
            var c = s.Clone(); c.PayloadKg = kg;
            return Drive(c, SimVariation.Nominal, "slope", [new Segment(1, s.Terrain.SlopeDeg)], false, true).Success;
        }
        if (!Climbs(0)) { run.Success = false; run.Outcome = "cannot climb the slope even empty"; run.Metrics["maxPayloadKg"] = 0; return run; }
        for (var i = 0; i < 14; i++) { var mid = (lo + hi) / 2; if (Climbs(mid)) lo = mid; else hi = mid; }
        run.Metrics["maxPayloadKg"] = lo;
        var want = s.Targets.PayloadKg ?? s.PayloadKg;
        run.Success = lo >= want;
        run.Outcome = $"climbs {s.Terrain.SlopeDeg:0.#}° with up to {lo:0.###} kg" + (want > 0 ? $" (needs {want:0.###} kg)" : "");
        return run;
    }

    private static SimRun Collision(RobotSpec s, SimVariation var)
    {
        var p = Plant.Of(s, var);
        var run = new SimRun { Scenario = "collision" };
        var v = Math.Min(s.Targets.SpeedMps, p.TopSpeed());
        const double crush = 0.005;
        var e = 0.5 * p.M * v * v;
        var f = e / crush;
        var stall = p.N * p.Is * Math.Min(1, p.Vbatt(1) / p.Vm);
        run.Metrics["impactJ"] = e;
        run.Metrics["peakForceN"] = f;
        run.Metrics["decelG"] = f / p.M / G;
        run.Metrics["stallCurrentA"] = stall;
        var bmax = s.Battery?.MaxCurrentA ?? double.MaxValue;
        run.Success = stall <= bmax && f / p.M / G < 30;
        run.Outcome = stall > bmax ? $"motor stall current {stall:0.#} A exceeds the battery's {bmax:0.#} A" : f / p.M / G >= 30 ? $"{f / p.M / G:0} g impact: add a bumper" : "survives the impact";
        if (s.Safety.Fused is false) run.Events.Add("no fuse in the spec: a stalled motor can overheat the wiring");
        return run;
    }

    private static SimRun Drain(RobotSpec s, SimVariation var, bool trace)
    {
        var run = new SimRun { Scenario = "drain" };
        var b = s.Battery!;
        var cap = b.CapacityAh * b.UsableFraction * var.Battery;
        double t = 0, used = 0, peak = 0;
        const double dt = 0.5;
        // Constant-power loads (electronics, arm holding, rotors) plus the drive cycling on/off at the mission duty (10 s cycle).
        var analysis = RobotPhysics.Analyze(s);
        var other = analysis.Power.Where(kv => kv.Key != "drive").Sum(kv => kv.Value) * (s.Kind == "quadcopter" ? var.Mass * Math.Sqrt(var.Mass) : 1);
        Plant? p = s.IsWheeled && s.Drive?.Motor is not null ? Plant.Of(s, var) : null;
        var vset = p is null ? 0 : Math.Min(s.Targets.SpeedMps, p.TopSpeed());
        while (used < cap && t < 48 * 3600)
        {
            var soc = 1 - used / cap;
            var vb = b.VoltageV * (b.Chemistry is "nimh" or "alkaline" ? 0.95 + 0.1 * soc : b.Chemistry == "lifepo4" ? 0.97 + 0.06 * soc : 0.9 + 0.2 * soc);
            var ib = other / vb;
            if (p is not null && (t % 10) < 10 * s.Targets.Duty)
            {
                var k = Math.Min(1, p.Vbatt(soc) / p.Vm);
                var tflat = p.Crr * p.M * G * p.R / (p.N * p.Gr * p.Eta);
                var duty = Math.Clamp(vset / p.R * p.Gr / (p.W0 * k) + tflat / (p.Ts * k), 0, 1);
                var (_, _, motorIb) = p.Motor(duty, vset, soc);
                // Motor current drawn from the driver supply (capped at the motor voltage) → battery current scales by V_motor / V_batt.
                ib += p.N * motorIb * Math.Min(p.Vbatt(soc), p.Vm) / vb;
            }
            used += ib * dt / 3600;
            peak = Math.Max(peak, ib);
            t += dt;
            if (trace && (int)(t / dt) % 60 == 0 && run.Trace.Count < 2000) run.Trace.Add(new SimSample(t, 0, vset, ib, soc));
        }
        run.Metrics["runTimeMin"] = t / 60;
        run.Metrics["peakCurrentA"] = peak;
        run.Success = t / 60 >= s.Targets.RunTimeMin;
        run.Outcome = $"{t / 60:0.#} min" + (run.Success ? "" : $" (target {s.Targets.RunTimeMin:0} min)");
        return run;
    }

    private static SimRun Push(RobotSpec s, SimVariation var)
    {
        var run = new SimRun { Scenario = "push" };
        var d = s.Drive!; var mot = d.Motor!;
        var m = s.TotalKg * var.Mass;
        var wheelKg = Math.Max(0.02, (mot.MassKg + 0.03) * d.DrivenWheels);
        var h = s.CogM;
        var (k, _, _) = Kinematics.Lqr(Math.Max(0.05, m - wheelKg), wheelKg, s.CogM);
        var maxF = mot.StallTorqueNm * var.Motor * d.DrivenWheels * d.GearRatio * d.Efficiency / (d.WheelDiameterM / 2);
        // Sensor noise on the tilt angle: a bias of the noise level (as an angle at the CoG height).
        var bias = var.SensorNoiseM / Math.Max(0.01, h);
        var (final, peak) = Kinematics.SimulateBalance(k, Math.Max(0.05, m - wheelKg), wheelKg, h, 10 + bias * 180 / Math.PI, 3, 0.001, maxF);
        run.Metrics["finalTiltDeg"] = final * 180 / Math.PI;
        run.Metrics["peakForceN"] = peak;
        run.Metrics["forceLimitN"] = maxF;
        run.Success = final < 2 * Math.PI / 180;
        run.Outcome = run.Success ? "recovered" : final > Math.PI / 2 * 0.99 ? "fell over" : "did not settle";
        return run;
    }

    private static SimRun PickPlace(RobotSpec s, SimVariation var, bool trace)
    {
        var run = new SimRun { Scenario = "pick-place" };
        var arm = s.Arm!;
        var payload = (s.Targets.PayloadKg ?? s.PayloadKg) * var.Mass;
        var (_, rmax) = Kinematics.Reach(arm);
        var yawBase = Kinematics.HasYawBase(arm);
        var baseZ = arm.BaseHeightM + (yawBase ? arm.Links[0].LengthM : 0);
        var pick = new Kinematics.Point3(rmax * 0.75, 0, Math.Max(0.01, baseZ - rmax * 0.3));
        var place = yawBase ? new Kinematics.Point3(0, rmax * 0.6, baseZ + rmax * 0.2) : new Kinematics.Point3(rmax * 0.5, 0, baseZ + rmax * 0.3);
        var home = arm.Links.Select(l => Math.Clamp(0, l.MinDeg, l.MaxDeg)).ToArray();
        var ikPick = Kinematics.Inverse(arm, pick);
        var ikPlace = Kinematics.Inverse(arm, place);
        if (ikPick is null || ikPlace is null)
        {
            run.Success = false;
            run.Outcome = ikPick is null ? $"cannot reach the pick point {pick}" : $"cannot reach the place point {place}";
            return run;
        }
        var path = new[] { home, ikPick.Value.AnglesDeg, ikPlace.Value.AnglesDeg, home };
        double t = 0, peakRatio = 0, sat = 0, energy = 0;
        for (var seg = 0; seg < path.Length - 1; seg++)
        {
            var carrying = seg == 1 ? payload : 0;
            var from = path[seg]; var to = path[seg + 1];
            // Joint speed limit from the slowest actuator under load; trapezoid profile at 300°/s².
            var move = from.Zip(to, (a, b) => Math.Abs(b - a)).Max();
            var speeds = arm.Links.Select((l, i) => l.Joint is { } j ? 60 / ((j.SecPer60 ?? (j.FreeRpm > 0 ? 60 / (j.FreeRpm * 6) : 0.2)) * l.GearRatio) * var.Motor : 60.0).ToArray();
            var vmax = speeds.Min() * 0.8;
            const double acc = 300;
            var tm = move / vmax + vmax / acc;
            var steps = Math.Max(10, (int)(tm / 0.01));
            for (var k = 0; k <= steps; k++)
            {
                var f = (double)k / steps;
                var sm = f * f * (3 - 2 * f); // smooth step
                var q = from.Zip(to, (a, b) => a + (b - a) * sm).ToArray();
                var grav = Kinematics.GravityTorques(arm, q, carrying);
                var alpha = acc * Math.PI / 180 * (k < steps / 4 || k > 3 * steps / 4 ? 1 : 0);
                var off = yawBase ? 1 : 0;
                for (var i = 0; i < grav.Length; i++)
                {
                    var link = arm.Links[i + off];
                    if (link.Joint is not { } j) continue;
                    var reachOut = arm.Links.Skip(i + off).Sum(l => l.LengthM);
                    var inertia = (arm.Links.Skip(i + off).Sum(l => l.MassKg) + carrying + arm.GripperKg) * reachOut * reachOut / 3;
                    var tq = (grav[i] + inertia * alpha) / link.GearRatio;
                    var ratio = tq / (j.StallTorqueNm * var.Motor);
                    peakRatio = Math.Max(peakRatio, ratio);
                    if (ratio > 0.8) sat += tm / steps;
                    energy += (j.FreeCurrentA + j.StallCurrentA * Math.Min(1, ratio)) * j.VoltageV * tm / steps / 3600;
                }
            }
            t += tm;
        }
        run.Metrics["cycleTimeS"] = t;
        run.Metrics["peakTorquePct"] = peakRatio * 100;
        run.Metrics["energyWh"] = energy;
        run.Success = peakRatio < 0.8;
        run.Outcome = run.Success ? $"cycle {t:0.##} s, peak joint load {peakRatio * 100:0}% of stall" : $"joint overloaded ({peakRatio * 100:0}% of stall)";
        if (sat > 0) run.Events.Add($"a joint was above 80% of stall for {sat:0.##} s");
        return run;
    }

    private static SimRun ArmPayload(RobotSpec s)
    {
        var run = new SimRun { Scenario = "arm-payload" };
        var arm = s.Arm!;
        var off = Kinematics.HasYawBase(arm) ? 1 : 0;
        bool Holds(double kg)
        {
            var t = Kinematics.GravityTorques(arm, Kinematics.Extended(arm), kg);
            for (var i = 0; i < t.Length; i++)
                if (arm.Links[i + off] is { Axis: "pitch", Joint: { } j } l && t[i] * s.SafetyFactor / l.GearRatio > j.Rated) return false;
            return true;
        }
        if (!Holds(0)) { run.Success = false; run.Outcome = "cannot hold its own weight at full extension"; run.Metrics["maxPayloadKg"] = 0; return run; }
        double lo = 0, hi = 50;
        for (var i = 0; i < 30; i++) { var mid = (lo + hi) / 2; if (Holds(mid)) lo = mid; else hi = mid; }
        run.Metrics["maxPayloadKg"] = lo;
        var want = s.Targets.PayloadKg ?? s.PayloadKg;
        run.Success = lo >= want;
        run.Outcome = $"holds up to {lo * 1000:0} g at full reach (safety factor {s.SafetyFactor})" + (want > 0 ? $"; needs {want * 1000:0} g" : "");
        return run;
    }

    private static SimRun Hover(RobotSpec s, SimVariation var)
    {
        var run = new SimRun { Scenario = "hover" };
        var rot = s.Rotors ?? new RotorSpec();
        var m = s.TotalKg * var.Mass;
        var thrust = rot.Count * rot.MaxThrustN * var.Motor;
        // Gust: drag on ~0.04 m² at 5 m/s must be balanced by tilting the thrust vector.
        var drag = 0.5 * 1.225 * 1.1 * 0.04 * 25;
        var tilt = Math.Atan(drag / (m * G));
        var need = Math.Sqrt(drag * drag + m * G * m * G);
        run.Metrics["hoverThrottlePct"] = Math.Sqrt(m * G / thrust) * 100;
        run.Metrics["gustTiltDeg"] = tilt * 180 / Math.PI;
        run.Metrics["gustThrottlePct"] = Math.Sqrt(need / thrust) * 100;
        run.Success = need < 0.8 * thrust;
        run.Outcome = run.Success ? "holds position in the gust" : "not enough thrust reserve for a 5 m/s gust";
        return run;
    }

    private static SimRun Dive(RobotSpec s, SimVariation var)
    {
        var run = new SimRun { Scenario = "dive" };
        var rov = s.Rov ?? new RovSpec();
        var rho = rov.SaltWater ? 1025 : 1000;
        var net = rho * rov.VolumeL / 1000 * G - s.TotalKg * var.Mass * G;
        var vert = Math.Max(1, rov.Thrusters / 2) * rov.ThrustPerThrusterN * var.Motor;
        var fwd = vert;
        var vdive = net >= vert ? 0 : Math.Sqrt(2 * (vert - Math.Max(0, net)) / (rho * rov.DragCoefficient * rov.FrontalAreaM2));
        var vfwd = Math.Min(s.Targets.SpeedMps, Math.Sqrt(2 * fwd / (rho * rov.DragCoefficient * rov.FrontalAreaM2)));
        run.Metrics["diveSpeedMps"] = vdive;
        run.Metrics["cruiseSpeedMps"] = vfwd;
        run.Metrics["timeS"] = (vdive > 0 ? 2 / vdive : double.PositiveInfinity) + 10 / Math.Max(1e-3, vfwd);
        run.Success = vdive > 0.05;
        run.Outcome = run.Success ? $"dived and cruised in {run.Metrics["timeS"]:0.#} s" : "cannot dive: too buoyant for the vertical thrusters";
        return run;
    }

    private static void Compare(RobotSpec s, SimReport report)
    {
        RobotAnalysis a;
        try { a = RobotPhysics.Analyze(s); } catch (Jarvis.Core.Tools.ToolException) { return; }
        if (s.IsWheeled && s.Drive?.Motor is not null && s.Kind != "self-balancing")
        {
            // Steady top speed in the simulator with the battery full, against the hand-calculated value.
            var p = Plant.Of(s, SimVariation.Nominal);
            var spec = s.Clone(); spec.Targets.SpeedMps = 100; spec.Targets.AccelMps2 = Math.Max(0.5, s.Targets.AccelMps2);
            var r = Drive(spec, SimVariation.Nominal, "flat", [new Segment(Math.Max(5, p.TopSpeed() * 6), 0)], false);
            if (a["topSpeed"] is { } calc) report.Comparisons.Add(new SimComparison("Top speed (flat)", r["topSpeedMps"], calc, "m/s"));
        }
        if (report.Runs.FirstOrDefault(r => r.Scenario == "drain") is { } drain && a["runTime"] is { } rt)
            report.Comparisons.Add(new SimComparison("Run time", drain["runTimeMin"], rt, "min"));
        if (report.Runs.FirstOrDefault(r => r.Scenario == "arm-payload") is { } ap && s.HasArm)
        {
            // Hand check: the shoulder holding torque at the simulated maximum payload should equal its rated torque / SF.
            var off = Kinematics.HasYawBase(s.Arm!) ? 1 : 0;
            var limits = s.Arm!.Links.Skip(off).Select((l, i) => (l, i)).Where(x => x.l.Axis == "pitch" && x.l.Joint is not null)
                .Select(x => x.l.Joint!.Rated * x.l.GearRatio / s.SafetyFactor).ToList();
            var t = Kinematics.GravityTorques(s.Arm!, Kinematics.Extended(s.Arm!), ap["maxPayloadKg"]);
            if (limits.Count > 0 && ap["maxPayloadKg"] > 0)
            {
                var worst = t.Select((v, i) => (v, i)).Where(x => s.Arm!.Links[x.i + off].Joint is not null).MaxBy(x => x.v / (s.Arm!.Links[x.i + off].Joint!.Rated * s.Arm!.Links[x.i + off].GearRatio));
                var l = s.Arm!.Links[worst.i + off];
                report.Comparisons.Add(new SimComparison($"Torque at the limiting joint ({(l.Name.Length > 0 ? l.Name : $"joint {worst.i + off + 1}")}) at max payload", worst.v, l.Joint!.Rated * l.GearRatio / s.SafetyFactor, "N·m"));
            }
        }
    }
}
