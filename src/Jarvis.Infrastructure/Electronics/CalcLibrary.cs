using System.Text.RegularExpressions;
using static Jarvis.Infrastructure.Electronics.Fmt;

namespace Jarvis.Infrastructure.Electronics;

/// <summary>
/// Section 9.3: every electronics and robotics calculation runs here, in deterministic code, never in the model.
/// Each result shows formula → substituted values → result with units → nearest standard value, with warnings and assumptions.
/// </summary>
public static partial class Calculators
{
    private const double G = 9.80665;
    private static CalcInput In(string name, string label, string unit = "") => new(name, label, unit);
    private static CalcInput Opt(string name, string label, string unit = "") => new(name, label, unit) { Optional = true };
    private static CalcInput Def(string name, string label, string unit, double value, string why) => new(name, label, unit) { Default = value, Why = why };
    private static CalcInput Choice(string name, string label, string def, params string[] choices) => new(name, label, "", InputKind.Choice) { Choices = choices, DefaultText = def };
    private static CalcInput List(string name, string label, string unit = "") => new(name, label, unit, InputKind.List);

    public static IReadOnlyList<Calculator> All { get; } = Build();

    public static Calculator? Get(string id) => All.FirstOrDefault(c => c.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));

    private static List<Calculator> Build() =>
    [
        // ---------- Basics ----------
        new("ohms_law", "Basics", "Ohm's law and power", "Give any two of voltage, current, resistance and power.",
            [Opt("v", "Voltage", "V"), Opt("i", "Current", "A"), Opt("r", "Resistance", "Ω"), Opt("p", "Power", "W")], OhmsLaw),
        new("series_parallel", "Basics", "Series and parallel combinations", "Combine resistors, capacitors or inductors.",
            [Choice("part", "Part type", "resistor", "resistor", "capacitor", "inductor"), Choice("connection", "Connection", "series", "series", "parallel"), List("values", "Values (comma-separated)")], SeriesParallel),
        new("voltage_divider", "Basics", "Voltage divider", "Vout from R1 (top) and R2 (bottom), or design R1/R2 for a target Vout.",
            [In("vin", "Input voltage", "V"), Opt("r1", "R1 (top)", "Ω"), Opt("r2", "R2 (bottom)", "Ω"), Opt("vout", "Target output voltage", "V"), Opt("rload", "Load resistance", "Ω")], VoltageDivider),
        new("current_divider", "Basics", "Current divider", "How a current splits between parallel resistors.",
            [In("i", "Total current", "A"), List("values", "Branch resistances", "Ω")], CurrentDivider),
        new("circuit_solve", "Basics", "Kirchhoff / nodal circuit solver",
            "Solve a DC resistor network (Kirchhoff's laws by modified nodal analysis). One element per line: `R1 a b 1k`, `V1 a 0 9`, `I1 a b 2m`; node 0 (or gnd) is ground.",
            [new("netlist", "Netlist", "", InputKind.Text)], CircuitSolver.Run),

        // ---------- Components ----------
        new("led_resistor", "Components", "LED series resistor", "Resistor for one LED or a string of LEDs in series.",
            [In("vs", "Supply voltage", "V"), Def("vf", "LED forward voltage", "V", 2.0, "red LED; green/blue/white are about 3.0–3.3 V"),
             Def("if", "LED current", "A", 0.015, "bright enough for indicators; 20 mA is the usual maximum"), Def("n", "LEDs in series", "", 1, "one LED"),
             Opt("pinmax", "Driving pin current limit", "A")], LedResistor),
        new("resistor_color", "Components", "Resistor colour code", "Decode bands (e.g. `yellow violet red gold`) or encode a value (e.g. `4.7k`).",
            [new("bands", "Colour bands", "", InputKind.Text) { Optional = true }, Opt("value", "Resistance", "Ω"), Def("tolerance", "Tolerance for encoding", "%", 5, "carbon-film parts")], ResistorColor),
        new("capacitor_code", "Components", "Capacitor code", "Decode a 3-digit code (`104`, `4R7`) or encode a value.",
            [new("code", "Code", "", InputKind.Text) { Optional = true }, Opt("value", "Capacitance", "F")], CapacitorCode),
        new("zener_regulator", "Components", "Zener shunt regulator", "Series resistor and Zener dissipation.",
            [In("vinmin", "Minimum input voltage", "V"), Opt("vinmax", "Maximum input voltage", "V"), In("vz", "Zener voltage", "V"), In("iload", "Maximum load current", "A"),
             Def("izmin", "Minimum Zener current", "A", 0.005, "keeps the Zener in regulation; check Izk in its datasheet"), Opt("pz", "Zener power rating", "W")], Zener),
        new("pullup", "Components", "Pull-up / pull-down resistor", "Value for a button or open-drain input, and I²C bus pull-ups.",
            [In("vdd", "Supply voltage", "V"), Choice("use", "Use", "button", "button", "i2c"), Def("cbus", "Bus capacitance (I²C)", "F", 200e-12, "a short bus with a few modules"),
             Choice("mode", "I²C speed", "standard", "standard", "fast", "fastplus"), Def("isink", "Allowed sink current (button)", "A", 0.0005, "keeps the pull-up current small")], PullUp),
        new("current_sense", "Components", "Current-sense (shunt) resistor", "Shunt value and power for a current measurement.",
            [In("imax", "Maximum current", "A"), In("vfull", "Sense voltage at full scale", "V")], CurrentSense),

        // ---------- Timing and filters ----------
        new("rc_filter", "Timing and filters", "RC time constant and filter cut-off", "Give any two of R, C and cut-off frequency (low- or high-pass, same formula).",
            [Opt("r", "Resistance", "Ω"), Opt("c", "Capacitance", "F"), Opt("fc", "Cut-off frequency", "Hz")], RcFilter),
        new("rl_time", "Timing and filters", "RL time constant", "Time constant and cut-off of a resistor–inductor circuit.",
            [In("r", "Resistance", "Ω"), In("l", "Inductance", "H")], RlTime),
        new("timer555_astable", "Timing and filters", "555 timer, astable", "Frequency and duty cycle from R1, R2 and C.",
            [In("r1", "R1", "Ω"), In("r2", "R2", "Ω"), In("c", "C", "F")], Astable),
        new("timer555_monostable", "Timing and filters", "555 timer, monostable", "Pulse length t = 1.1·R·C.",
            [In("r", "R", "Ω"), In("c", "C", "F")], Monostable),
        new("pwm", "Timing and filters", "PWM duty cycle and frequency", "Period, on-time and average voltage; optionally the timer settings.",
            [In("f", "PWM frequency", "Hz"), In("duty", "Duty cycle", "%"), Opt("v", "Supply voltage", "V"), Opt("clock", "Timer clock", "Hz"), Opt("bits", "Timer resolution", "bit")], Pwm),
        new("debounce", "Timing and filters", "RC switch debounce", "Capacitor for an RC debounce with a pull-up.",
            [In("r", "Pull-up resistance", "Ω"), Def("bounce", "Bounce time to cover", "s", 0.01, "typical tactile switch"),
             Def("threshold", "Input threshold (fraction of Vdd)", "", 0.6, "CMOS input; a Schmitt trigger is better")], Debounce),

        // ---------- Transistors and op-amps ----------
        new("bjt_switch", "Transistors and op-amps", "BJT switch base resistor", "Base resistor to saturate an NPN transistor from a GPIO pin.",
            [In("ic", "Load (collector) current", "A"), In("vctrl", "Control voltage (GPIO high)", "V"), Def("vbe", "Base–emitter voltage", "V", 0.7, "silicon BJT"),
             Def("beta", "Forced beta (Ic/Ib)", "", 10, "hard saturation, independent of the transistor's hFE"), Def("pinmax", "GPIO current limit", "A", 0.02, "typical recommended pin current")], BjtSwitch),
        new("mosfet_switch", "Transistors and op-amps", "MOSFET switch losses", "Conduction loss, junction temperature and gate-drive check.",
            [In("id", "Drain current", "A"), In("rds", "Rds(on)", "Ω"), Def("duty", "Duty cycle", "%", 100, "always on: worst case"), Opt("vgate", "Gate drive voltage", "V"),
             Opt("vgsrated", "Vgs at which Rds(on) is specified", "V"), Opt("rth", "Thermal resistance junction–ambient", "°C/W"), Def("ta", "Ambient temperature", "°C", 25, "room"),
             Def("tjmax", "Maximum junction temperature", "°C", 150, "common rating; check the datasheet")], Mosfet),
        new("opamp_gain", "Transistors and op-amps", "Op-amp amplifier gain", "Gain from Rf and Rin, or Rf for a target gain.",
            [Choice("mode", "Configuration", "noninverting", "inverting", "noninverting"), In("rin", "Rin (Rg)", "Ω"), Opt("rf", "Rf", "Ω"), Opt("gain", "Target gain", ""),
             Opt("vin", "Input voltage", "V"), Opt("vcc", "Supply voltage", "V")], OpAmp),
        new("comparator_hysteresis", "Transistors and op-amps", "Comparator thresholds with hysteresis", "Non-inverting comparator with positive feedback (output swings 0 to Vcc).",
            [In("vref", "Reference voltage", "V"), In("r1", "Input resistor R1", "Ω"), In("r2", "Feedback resistor R2", "Ω"), In("vcc", "Output high voltage", "V")], Comparator),

        // ---------- Power ----------
        new("linear_regulator", "Power", "Linear regulator dissipation", "Heat, efficiency and dropout check for an LDO or 78xx.",
            [In("vin", "Input voltage", "V"), In("vout", "Output voltage", "V"), In("iload", "Load current", "A"), Def("iq", "Quiescent current", "A", 0.005, "78xx-class; LDOs are often lower"),
             Def("dropout", "Dropout voltage", "V", 2.0, "LM7805; AMS1117 ≈ 1.1–1.3 V"), Opt("rth", "Thermal resistance junction–ambient", "°C/W"), Def("ta", "Ambient temperature", "°C", 25, "room"),
             Def("tjmax", "Maximum junction temperature", "°C", 125, "typical regulator rating")], LinearRegulator),
        new("heatsink", "Power", "Heat-sink thermal resistance", "The heat sink needed to keep a part below its maximum junction temperature.",
            [In("p", "Power to dissipate", "W"), In("rjc", "Junction–case thermal resistance", "°C/W"), Def("rcs", "Case–sink (thermal pad/paste)", "°C/W", 0.5, "with thermal paste"),
             Def("tjmax", "Maximum junction temperature", "°C", 125, "typical; use the datasheet value with margin"), Def("ta", "Ambient temperature", "°C", 40, "inside an enclosure")], Heatsink),
        new("buck_converter", "Power", "Buck (step-down) converter", "Duty cycle, inductor and peak current.",
            [In("vin", "Input voltage", "V"), In("vout", "Output voltage", "V"), In("iout", "Output current", "A"), In("fsw", "Switching frequency", "Hz"),
             Def("ripple", "Inductor ripple (fraction of Iout)", "", 0.3, "common design choice"), Def("eff", "Efficiency", "%", 90, "typical buck")], Buck),
        new("boost_converter", "Power", "Boost (step-up) converter", "Duty cycle, inductor, input and peak switch current.",
            [In("vin", "Input voltage", "V"), In("vout", "Output voltage", "V"), In("iout", "Output current", "A"), In("fsw", "Switching frequency", "Hz"),
             Def("ripple", "Inductor ripple (fraction of input current)", "", 0.3, "common design choice"), Def("eff", "Efficiency", "%", 85, "typical boost"), Opt("ilimit", "Switch current limit", "A")], Boost),
        new("battery_runtime", "Power", "Battery capacity, run time and C-rate", "Run time from capacity and average load.",
            [In("capacity", "Capacity", "Ah"), Opt("v", "Battery voltage", "V"), Opt("i", "Average current", "A"), Opt("p", "Average power", "W"),
             Def("usable", "Usable capacity", "%", 80, "stop before deep discharge; LiPo cells age fast below 3.3 V/cell"), Opt("maxc", "Rated continuous discharge (C)", ""), Opt("peak", "Peak current", "A")], Battery),
        new("power_budget", "Power", "Power budget per rail", "Add up the loads on one rail and check the regulator or supply.",
            [In("v", "Rail voltage", "V"), new("loads", "Loads (`name: current`, comma or newline separated)", "", InputKind.Text), Opt("limit", "Regulator / supply limit", "A"), Def("margin", "Design margin", "%", 25, "headroom for peaks and ageing")], PowerBudget),
        new("capacitor_energy", "Power", "Capacitor stored energy and charge", "E = ½·C·V², Q = C·V.",
            [In("c", "Capacitance", "F"), In("v", "Voltage", "V"), Opt("rated", "Rated voltage", "V")], CapEnergy),

        // ---------- Wiring and PCB ----------
        new("wire", "Wiring and PCB", "Wire gauge, voltage drop and ampacity", "Copper loss over a cable run (out and back).",
            [In("i", "Current", "A"), In("length", "One-way length", "m"), Opt("awg", "Wire gauge (AWG)", ""), Opt("area", "Cross-section in mm² (instead of AWG)", ""), In("v", "Supply voltage", "V"),
             Def("maxdrop", "Allowed voltage drop", "%", 3, "keeps logic and motors happy at low voltage")], Wire),
        new("trace_width", "Wiring and PCB", "PCB trace width (IPC-2221)", "Minimum trace width for a current and temperature rise.",
            [In("i", "Current", "A"), Def("rise", "Temperature rise", "°C", 10, "conservative"), Def("oz", "Copper weight", "oz", 1, "standard 35 µm"),
             Choice("layer", "Layer", "external", "external", "internal")], TraceWidth),

        // ---------- Signals ----------
        new("adc", "Signals", "ADC resolution and conversion", "Voltage per step, and code ↔ voltage.",
            [In("bits", "Resolution", "bit"), In("vref", "Reference voltage", "V"), Opt("code", "ADC reading", ""), Opt("vin", "Input voltage", "V")], Adc),
        new("dac", "Signals", "DAC output voltage", "Output for a code.",
            [In("bits", "Resolution", "bit"), In("vref", "Reference voltage", "V"), In("code", "Code", "")], Dac),
        new("sensor_scale", "Signals", "Linear sensor scaling", "Map a raw reading to a physical value (two-point calibration).",
            [In("raw", "Raw reading", ""), In("raw1", "Raw at point 1", ""), In("val1", "Value at point 1", ""), In("raw2", "Raw at point 2", ""), In("val2", "Value at point 2", "")], SensorScale),
        new("baud_error", "Signals", "UART baud-rate error", "Divisor and error for a UART clock (AVR-style 16× sampling).",
            [In("clock", "UART clock", "Hz"), In("baud", "Baud rate", "baud"), Choice("doublespeed", "Double speed (U2X)", "no", "no", "yes")], BaudError),

        // ---------- Robotics ----------
        new("wheel_speed", "Robotics", "Wheel rpm ↔ linear speed", "Give rpm or speed.",
            [In("diameter", "Wheel diameter", "m"), Opt("rpm", "Wheel speed", "rpm"), Opt("speed", "Linear speed", "m/s")], WheelSpeed),
        new("drive_torque", "Robotics", "Required wheel torque", "Torque per drive motor from weight, slope, acceleration and rolling resistance; checks traction and a chosen motor.",
            [In("mass", "Robot mass (with payload)", "kg"), In("diameter", "Wheel diameter", "m"), Def("motors", "Drive motors", "", 2, "differential drive"),
             Def("slope", "Steepest slope", "°", 0, "flat floor"), Def("accel", "Acceleration", "m/s²", 0.5, "brisk start for a small robot"),
             Def("crr", "Rolling resistance coefficient", "", 0.02, "rubber wheel on a hard floor"), Def("eff", "Drivetrain efficiency", "%", 80, "small gearmotor"),
             Def("sf", "Safety factor", "", 1.5, "covers friction and battery sag"), Def("mu", "Tyre friction coefficient", "", 0.7, "rubber on dry concrete"),
             Opt("speed", "Target speed", "m/s"), Opt("motortorque", "Chosen motor torque (at the wheel)", "N·m")], DriveTorque),
        new("gear_ratio", "Robotics", "Gear ratio", "Output speed and torque through a gearbox, or the ratio for a target speed.",
            [In("rpm", "Motor speed", "rpm"), Opt("torque", "Motor torque", "N·m"), Opt("ratio", "Gear ratio (input:output)", ""), Opt("target", "Target output speed", "rpm"),
             Def("eff", "Gearbox efficiency", "%", 85, "spur gearbox, two or three stages")], GearRatio),
        new("motor_power", "Robotics", "Motor mechanical power and current", "P = T·ω; current from supply voltage and efficiency.",
            [In("torque", "Torque", "N·m"), In("rpm", "Speed", "rpm"), Opt("v", "Supply voltage", "V"), Def("eff", "Motor efficiency", "%", 60, "small brushed DC motor")], MotorPower),
        new("stepper", "Robotics", "Stepper steps per mm", "Steps per mm for a lead screw or belt drive.",
            [Def("steps", "Full steps per revolution", "", 200, "1.8° stepper"), Def("micro", "Microstepping", "", 16, "common driver setting"),
             Opt("lead", "Lead screw lead (mm per rev)", "mm"), Opt("teeth", "Pulley teeth", ""), Opt("pitch", "Belt pitch", "mm")], Stepper),
        new("encoder", "Robotics", "Encoder counts and distance", "Counts per wheel revolution, distance per count, and distance for a count.",
            [In("cpr", "Encoder counts (pulses) per motor revolution", ""), Def("gear", "Gear ratio", "", 1, "encoder on the wheel shaft"),
             Def("quad", "Edge decoding (1, 2 or 4)", "", 4, "full quadrature"), In("diameter", "Wheel diameter", "m"), Opt("counts", "Counts measured", "")], Encoder),
        new("servo_torque", "Robotics", "Servo torque at arm length", "Holding torque for a load at the end of an arm.",
            [In("load", "Load mass", "kg"), In("length", "Arm length (pivot to load)", "m"), Def("armmass", "Arm mass", "kg", 0, "light arm"),
             Def("sf", "Safety factor", "", 2, "servos are rated at stall"), Opt("rating", "Servo rated torque", "kg·cm")], ServoTorque),
        new("pid_zn", "Robotics", "PID starting values (Ziegler–Nichols)", "Kp, Ki, Kd from the ultimate gain and oscillation period.",
            [In("ku", "Ultimate gain Ku", ""), In("tu", "Oscillation period Tu", "s"), Choice("type", "Controller", "pid", "p", "pi", "pid", "nobounce")], PidZn),
    ];

    // ======================= Basics =======================

    private static void OhmsLaw(CalcContext c)
    {
        double? v = c.Opt("v"), i = c.Opt("i"), r = c.Opt("r"), p = c.Opt("p");
        if (new[] { v, i, r, p }.Count(x => x is not null) < 2) throw new CalcNeedsInput("any two of voltage, current, resistance and power");
        if (v is { } V && i is { } I) { r ??= c.Step("R", "V / I", $"{N(V)} / {N(I)}", V / I, "Ω"); p ??= c.Step("P", "V × I", $"{N(V)} × {N(I)}", V * I, "W"); }
        else if (v is { } V2 && r is { } R2) { i = c.Step("I", "V / R", $"{N(V2)} / {N(R2)}", V2 / R2, "A"); p ??= c.Step("P", "V² / R", $"{N(V2)}² / {N(R2)}", V2 * V2 / R2, "W"); }
        else if (i is { } I3 && r is { } R3) { v = c.Step("V", "I × R", $"{N(I3)} × {N(R3)}", I3 * R3, "V"); p ??= c.Step("P", "I² × R", $"{N(I3)}² × {N(R3)}", I3 * I3 * R3, "W"); }
        else if (p is { } P4 && v is { } V4) { i = c.Step("I", "P / V", $"{N(P4)} / {N(V4)}", P4 / V4, "A"); r = c.Step("R", "V² / P", $"{N(V4)}² / {N(P4)}", V4 * V4 / P4, "Ω"); }
        else if (p is { } P5 && i is { } I5) { v = c.Step("V", "P / I", $"{N(P5)} / {N(I5)}", P5 / I5, "V"); r = c.Step("R", "P / I²", $"{N(P5)} / {N(I5)}²", P5 / (I5 * I5), "Ω"); }
        else if (p is { } P6 && r is { } R6) { v = c.Step("V", "√(P × R)", $"√({N(P6)} × {N(R6)})", Math.Sqrt(P6 * R6), "V"); i = c.Step("I", "√(P / R)", $"√({N(P6)} / {N(R6)})", Math.Sqrt(P6 / R6), "A"); }
        v ??= i!.Value * r!.Value;
        i ??= v.Value / r!.Value;
        r ??= v.Value / i.Value;
        p ??= v.Value * i.Value;
        c.Out("v", "Voltage", v.Value, "V");
        c.Out("i", "Current", i.Value, "A");
        c.Out("r", "Resistance", r.Value, "Ω", Std(r.Value, "Ω"));
        c.Out("p", "Power", p.Value, "W", ResistorRating(p.Value));
    }

    internal static string ResistorRating(double p) => p switch
    {
        <= 0.0625 => "⅛ W resistor or larger",
        <= 0.125 => "¼ W resistor",
        <= 0.25 => "½ W resistor",
        <= 0.5 => "1 W resistor",
        <= 1 => "2 W resistor",
        _ => $"{Math.Ceiling(p * 2)} W power resistor",
    };

    private static void SeriesParallel(CalcContext c)
    {
        var part = c.Text("part");
        var series = c.Text("connection") == "series";
        var values = c.List("values");
        if (values.Count < 2) throw new CalcNeedsInput("at least two values");
        var unit = part switch { "capacitor" => "F", "inductor" => "H", _ => "Ω" };
        var list = string.Join(" + ", values.Select(N));
        // Capacitors add in parallel; resistors and inductors add in series.
        var adds = series ^ (part == "capacitor");
        double total = adds
            ? c.Step("Total", series ? "X1 + X2 + …" : "C1 + C2 + …", list, values.Sum(), unit)
            : c.Step("Total", "1 / (1/X1 + 1/X2 + …)", "1 / (" + string.Join(" + ", values.Select(v => $"1/{N(v)}")) + ")", 1 / values.Sum(v => 1 / v), unit);
        c.Out("total", "Total", total, unit, part == "inductor" ? null : Std(total, unit));
    }

    private static void VoltageDivider(CalcContext c)
    {
        var vin = c.Num("vin");
        double? r1 = c.Opt("r1"), r2 = c.Opt("r2"), target = c.Opt("vout"), rl = c.Opt("rload");
        if (target is { } t && (t <= 0 || t >= vin)) throw new ArgumentException("The target output must be between 0 V and the input voltage.");
        if (r1 is null && r2 is null) throw new CalcNeedsInput("R1 or R2 (and the target output voltage), or both resistors");
        if (r1 is null)
        {
            if (target is null) throw new CalcNeedsInput("target output voltage (or R1)");
            var exact = c.Step("R1", "R2 × (Vin − Vout) / Vout", $"{N(r2!.Value)} × ({N(vin)} − {N(target.Value)}) / {N(target.Value)}", r2.Value * (vin - target.Value) / target.Value, "Ω");
            r1 = ESeries.Standard(exact, "E24");
            c.Note($"Using the nearest E24 value for R1: {F(r1.Value, "Ω")}.");
        }
        else if (r2 is null)
        {
            if (target is null) throw new CalcNeedsInput("target output voltage (or R2)");
            var exact = c.Step("R2", "R1 × Vout / (Vin − Vout)", $"{N(r1.Value)} × {N(target.Value)} / ({N(vin)} − {N(target.Value)})", r1.Value * target.Value / (vin - target.Value), "Ω");
            r2 = ESeries.Standard(exact, "E24");
            c.Note($"Using the nearest E24 value for R2: {F(r2.Value, "Ω")}.");
        }
        var bottom = r2!.Value;
        if (rl is { } load) bottom = c.Step("R2 with load", "R2 × RL / (R2 + RL)", $"{N(r2.Value)} × {N(load)} / ({N(r2.Value)} + {N(load)})", r2.Value * load / (r2.Value + load), "Ω");
        var vout = c.Step("Vout", "Vin × R2 / (R1 + R2)", $"{N(vin)} × {N(bottom)} / ({N(r1!.Value)} + {N(bottom)})", vin * bottom / (r1.Value + bottom), "V");
        var i = c.Step("Divider current", "Vin / (R1 + R2)", $"{N(vin)} / ({N(r1.Value)} + {N(bottom)})", vin / (r1.Value + bottom), "A");
        c.Out("r1", "R1", r1.Value, "Ω", Std(r1.Value, "Ω"));
        c.Out("r2", "R2", r2.Value, "Ω", Std(r2.Value, "Ω"));
        c.Out("vout", "Output voltage", vout, "V");
        c.Out("i", "Divider current", i, "A");
        if (target is { } tv && Math.Abs(vout / tv - 1) > 0.02) c.Warn($"With standard values the output is {F(vout, "V")}, {Math.Abs(vout / tv - 1) * 100:0.#}% from the target. Try E96 resistors or a trimmer.");
        var source = r1.Value * bottom / (r1.Value + bottom);
        if (source > 10_000) c.Note($"Source impedance is {F(source, "Ω")}. Microcontroller ADCs prefer ≤ 10 kΩ; add 100 nF from the ADC pin to ground or use smaller resistors.");
        if (rl is null) c.Note("A divider is only accurate when the load draws much less than the divider current; never power a module from a divider.");
    }

    private static void CurrentDivider(CalcContext c)
    {
        var it = c.Num("i");
        var rs = c.List("values");
        if (rs.Count < 2) throw new CalcNeedsInput("at least two branch resistances");
        var rp = c.Step("Parallel resistance", "1 / Σ(1/Rk)", "1 / (" + string.Join(" + ", rs.Select(r => $"1/{N(r)}")) + ")", 1 / rs.Sum(r => 1 / r), "Ω");
        for (var k = 0; k < rs.Count; k++)
        {
            var ib = c.Step($"I through R{k + 1}", "I × Rp / Rk", $"{N(it)} × {N(rp)} / {N(rs[k])}", it * rp / rs[k], "A");
            c.Out($"i{k + 1}", $"Current in R{k + 1} ({F(rs[k], "Ω")})", ib, "A");
        }
    }

    // ======================= Components =======================

    private static void LedResistor(CalcContext c)
    {
        var vs = c.Num("vs"); var vf = c.Num("vf"); var i = c.Num("if"); var n = Math.Max(1, Math.Round(c.Num("n")));
        var vr = c.Step("Voltage across the resistor", "Vs − n × Vf", $"{N(vs)} − {N(n)} × {N(vf)}", vs - n * vf, "V");
        if (vr <= 0) throw new ArgumentException($"The supply ({F(vs, "V")}) is not enough for {n} LED(s) at {F(vf, "V")} each. Use fewer LEDs in series or a higher supply.");
        var exact = c.Step("R", "(Vs − n × Vf) / I", $"{N(vr)} / {N(i)}", vr / i, "Ω");
        var r = ESeries.Standard(exact, "E12", ESeries.Pick.Up);
        var actual = c.Step("Actual current with the standard resistor", "(Vs − n × Vf) / R", $"{N(vr)} / {N(r)}", vr / r, "A");
        var p = c.Step("Resistor power", "I² × R", $"{N(actual)}² × {N(r)}", actual * actual * r, "W");
        c.Out("r", "Series resistor", r, "Ω", Std(exact, "Ω", "E12", ESeries.Pick.Up));
        c.Out("i", "LED current", actual, "A");
        c.Out("p", "Resistor power", p, "W", ResistorRating(p));
        if (actual > 0.02) c.Warn("More than 20 mA: most 5 mm LEDs are rated 20 mA continuous.");
        if (c.Opt("pinmax") is { } pin && actual > pin) c.Warn($"{F(actual, "A")} is over the pin limit of {F(pin, "A")}. Drive the LED through a transistor.");
        if (vr < 0.5) c.Warn("Less than 0.5 V across the resistor: the current will vary a lot with Vf and supply changes.");
    }

    private static readonly string[] Colours = ["black", "brown", "red", "orange", "yellow", "green", "blue", "violet", "grey", "white"];
    private static readonly Dictionary<string, double> Multipliers = new(StringComparer.OrdinalIgnoreCase) { ["gold"] = 0.1, ["silver"] = 0.01 };
    private static readonly Dictionary<string, double> Tolerances = new(StringComparer.OrdinalIgnoreCase)
    { ["brown"] = 1, ["red"] = 2, ["green"] = 0.5, ["blue"] = 0.25, ["violet"] = 0.1, ["grey"] = 0.05, ["gold"] = 5, ["silver"] = 10, ["none"] = 20 };

    private static int Digit(string colour)
    {
        var c = colour.ToLowerInvariant() switch { "gray" => "grey", "purple" => "violet", var x => x };
        var i = Array.IndexOf(Colours, c);
        return i >= 0 ? i : throw new ArgumentException($"'{colour}' is not a resistor colour.");
    }

    private static void ResistorColor(CalcContext c)
    {
        if (c.OptText("bands") is { } text)
        {
            var bands = text.Split([' ', ',', '-', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (bands.Length is < 3 or > 6) throw new ArgumentException("Give 3 to 6 colour bands, e.g. 'yellow violet red gold'.");
            var digits = bands.Length >= 5 ? 3 : 2;
            var value = 0.0;
            for (var k = 0; k < digits; k++) value = value * 10 + Digit(bands[k]);
            var mband = bands[digits];
            var mult = Multipliers.TryGetValue(mband, out var m) ? m : Math.Pow(10, Digit(mband));
            var tol = bands.Length > digits + 1 ? (Tolerances.TryGetValue(bands[digits + 1], out var t) ? t : throw new ArgumentException($"'{bands[digits + 1]}' is not a tolerance colour.")) : 20;
            var r = c.Step("Value", $"{string.Join("", Enumerable.Repeat("d", digits))} × multiplier", $"{value} × {N(mult)}", value * mult, "Ω");
            c.Out("r", "Resistance", r, "Ω");
            c.Out("tol", "Tolerance", tol, "%");
            c.Out("min", "Minimum", r * (1 - tol / 100), "Ω");
            c.Out("max", "Maximum", r * (1 + tol / 100), "Ω");
            if (bands.Length == 6) c.Note($"Band 6 ({bands[5]}) is the temperature coefficient.");
            return;
        }
        var v = c.Opt("value") ?? throw new CalcNeedsInput("colour bands to decode, or a resistance to encode");
        var tolerance = c.Num("tolerance");
        var tolColour = Tolerances.FirstOrDefault(kv => Math.Abs(kv.Value - tolerance) < 1e-9).Key ?? "gold";
        string Encode(int sig)
        {
            var exp = (int)Math.Floor(Math.Log10(v));
            var mantissa = (long)Math.Round(v / Math.Pow(10, exp - sig + 1));
            if (mantissa >= (long)Math.Pow(10, sig)) { mantissa /= 10; exp++; }
            var multExp = exp - sig + 1;
            var multName = multExp switch { -1 => "gold", -2 => "silver", >= 0 and <= 9 => Colours[multExp], _ => throw new ArgumentException("Value out of colour-code range.") };
            var ds = mantissa.ToString().PadLeft(sig, '0').Select(ch => Colours[ch - '0']);
            return string.Join(" ", ds.Append(multName).Append(tolColour));
        }
        var four = Encode(2);
        var five = Encode(3);
        c.Steps.Add(new CalcStep("4-band (2 digits)", "digit digit multiplier tolerance", "", four));
        c.Steps.Add(new CalcStep("5-band (3 digits)", "digit digit digit multiplier tolerance", "", five));
        c.Out("r", "Resistance", v, "Ω", ESeries.IsStandard(v, "E24") ? "E24 value" : ESeries.IsStandard(v, "E96") ? "E96 value" : Std(v, "Ω"));
        if (!ESeries.IsStandard(v, "E24") && !ESeries.IsStandard(v, "E96")) c.Warn($"{F(v, "Ω")} is not a standard value; the nearest E24 is {F(ESeries.Standard(v), "Ω")}.");
        c.Note($"4-band: **{four}** · 5-band: **{five}**");
    }

    [GeneratedRegex(@"^(\d)(\d)(\d)$|^(\d*)R(\d*)$|^(\d+)(p|n|u|µ)(\d*)$", RegexOptions.IgnoreCase)]
    private static partial Regex CapCode();

    private static void CapacitorCode(CalcContext c)
    {
        if (c.OptText("code") is { } raw)
        {
            var code = raw.Trim().Split(' ')[0];
            var m = CapCode().Match(code);
            if (!m.Success) throw new ArgumentException($"'{raw}' is not a capacitor code like 104, 4R7 or 4n7.");
            double pf;
            if (m.Groups[1].Success) pf = c.Step("Value", "(first two digits) × 10^(third digit) pF", $"{m.Groups[1].Value}{m.Groups[2].Value} × 10^{m.Groups[3].Value}", int.Parse(m.Groups[1].Value + m.Groups[2].Value) * Math.Pow(10, int.Parse(m.Groups[3].Value)), "pF");
            else if (m.Groups[4].Success || m.Groups[5].Success) pf = double.Parse($"{(m.Groups[4].Value.Length > 0 ? m.Groups[4].Value : "0")}.{(m.Groups[5].Value.Length > 0 ? m.Groups[5].Value : "0")}", System.Globalization.CultureInfo.InvariantCulture);
            else
            {
                var scale = m.Groups[7].Value.ToLowerInvariant() switch { "p" => 1, "n" => 1e3, _ => 1e6 };
                pf = double.Parse($"{m.Groups[6].Value}.{(m.Groups[8].Value.Length > 0 ? m.Groups[8].Value : "0")}", System.Globalization.CultureInfo.InvariantCulture) * scale;
            }
            c.Out("c", "Capacitance", pf * 1e-12, "F");
            var letter = raw.Trim().Length > code.Length ? raw.Trim()[code.Length..].Trim() : "";
            if (letter.Length == 1) c.Note($"Tolerance letter {letter.ToUpperInvariant()}: " + (letter.ToUpperInvariant() switch { "J" => "±5%", "K" => "±10%", "M" => "±20%", "Z" => "−20/+80%", "F" => "±1%", "G" => "±2%", _ => "see the datasheet" }));
            return;
        }
        var v = c.Opt("value") ?? throw new CalcNeedsInput("a code to decode, or a capacitance to encode");
        var p = v * 1e12;
        if (p < 10) { c.Steps.Add(new CalcStep("Code", "R marks the decimal point (pF)", "", $"{N(p).Replace('.', 'R')}{(N(p).Contains('.') ? "" : "R0")}")); c.Out("c", "Capacitance", v, "F"); return; }
        var exp = (int)Math.Floor(Math.Log10(p)) - 1;
        var two = (int)Math.Round(p / Math.Pow(10, exp));
        if (two >= 100) { two /= 10; exp++; }
        if (exp > 9) throw new ArgumentException("Too large for a 3-digit code (electrolytics print the value).");
        c.Steps.Add(new CalcStep("Code", "two significant digits + number of zeros (pF)", $"{two} × 10^{exp} pF", $"{two}{exp}"));
        c.Out("c", "Capacitance", v, "F", Std(v, "F", "E12"));
        c.Note($"Code: **{two}{exp}**");
    }

    private static void Zener(CalcContext c)
    {
        var vmin = c.Num("vinmin"); var vmax = c.Opt("vinmax") ?? vmin; var vz = c.Num("vz"); var il = c.Num("iload"); var izmin = c.Num("izmin");
        if (vmin <= vz) throw new ArgumentException("The minimum input must be above the Zener voltage.");
        var exact = c.Step("Rs", "(Vin,min − Vz) / (IL,max + Iz,min)", $"({N(vmin)} − {N(vz)}) / ({N(il)} + {N(izmin)})", (vmin - vz) / (il + izmin), "Ω");
        var rs = ESeries.Standard(exact, "E12", ESeries.Pick.Down);
        var iz = c.Step("Worst-case Zener current (max input, no load)", "(Vin,max − Vz) / Rs", $"({N(vmax)} − {N(vz)}) / {N(rs)}", (vmax - vz) / rs, "A");
        var pz = c.Step("Zener power", "Vz × Iz", $"{N(vz)} × {N(iz)}", vz * iz, "W");
        var pr = c.Step("Resistor power", "(Vin,max − Vz)² / Rs", $"({N(vmax)} − {N(vz)})² / {N(rs)}", Math.Pow(vmax - vz, 2) / rs, "W");
        c.Out("rs", "Series resistor", rs, "Ω", Std(exact, "Ω", "E12", ESeries.Pick.Down));
        c.Out("pz", "Zener dissipation", pz, "W");
        c.Out("pr", "Resistor dissipation", pr, "W", ResistorRating(pr));
        if (c.Opt("pz") is { } rating && pz > rating * 0.5) c.Warn($"The Zener dissipates {F(pz, "W")}, over half its {F(rating, "W")} rating. Use a bigger Zener, or a regulator.");
        if (pz > 0.5) c.Note("Zener regulators waste power at light load; an LDO is usually better above a few mA.");
    }

    private static void PullUp(CalcContext c)
    {
        var vdd = c.Num("vdd");
        if (c.Text("use") == "button")
        {
            var isink = c.Num("isink");
            var r = c.Step("Pull-up", "Vdd / I", $"{N(vdd)} / {N(isink)}", vdd / isink, "Ω");
            var std = ESeries.Standard(r, "E12");
            c.Out("r", "Pull-up resistor", std, "Ω", Std(r, "Ω", "E12"));
            c.Note("Most microcontrollers have internal pull-ups (INPUT_PULLUP, about 20–50 kΩ): enough for a button on a short wire. Use 4.7–10 kΩ externally on long wires.");
            return;
        }
        var cb = c.Num("cbus");
        var mode = c.Text("mode");
        var (tr, iol) = mode switch { "fast" => (300e-9, 0.003), "fastplus" => (120e-9, 0.02), _ => (1000e-9, 0.003) };
        c.Assume($"I²C {mode} mode: rise time ≤ {N(tr * 1e9)} ns, sink current {F(iol, "A")}, VOL = 0.4 V (I²C specification)");
        var rmin = c.Step("R minimum", "(Vdd − VOL) / IOL", $"({N(vdd)} − 0.4) / {N(iol)}", (vdd - 0.4) / iol, "Ω");
        var rmax = c.Step("R maximum", "tr / (0.8473 × Cb)", $"{N(tr)} / (0.8473 × {N(cb)})", tr / (0.8473 * cb), "Ω");
        if (rmax < rmin) { c.Warn("No resistor meets both limits: the bus capacitance is too high. Shorten the bus, use fewer modules or an I²C buffer."); return; }
        var pick = new[] { 4700.0, 2200, 10000, 3300, 1500, 1000 }.FirstOrDefault(v => v >= rmin && v <= rmax);
        if (pick == 0) pick = ESeries.Standard(Math.Sqrt(rmin * rmax), "E12");
        c.Out("rmin", "Minimum pull-up", rmin, "Ω");
        c.Out("rmax", "Maximum pull-up", rmax, "Ω");
        c.Out("r", "Recommended pull-up (SDA and SCL)", pick, "Ω", "E12");
        c.Note("Many breakout boards already have pull-ups (often 4.7–10 kΩ). Several in parallel lower the total; remove extras if it falls below the minimum.");
    }

    private static void CurrentSense(CalcContext c)
    {
        var imax = c.Num("imax"); var vfull = c.Num("vfull");
        var exact = c.Step("R", "Vfull / Imax", $"{N(vfull)} / {N(imax)}", vfull / imax, "Ω");
        var r = ESeries.Standard(exact, "E12", ESeries.Pick.Down);
        var p = c.Step("Power at full current", "I² × R", $"{N(imax)}² × {N(r)}", imax * imax * r, "W");
        c.Out("r", "Shunt resistor", r, "Ω", Std(exact, "Ω", "E12", ESeries.Pick.Down));
        c.Out("v", "Voltage at full current", imax * r, "V");
        c.Out("p", "Shunt dissipation", p, "W", ResistorRating(p));
        c.Note("Use a low-inductance current-sense resistor with Kelvin (4-wire) connections for accuracy.");
    }

    // ======================= Timing and filters =======================

    private static void RcFilter(CalcContext c)
    {
        double? r = c.Opt("r"), cap = c.Opt("c"), fc = c.Opt("fc");
        if (new[] { r, cap, fc }.Count(x => x is not null) < 2) throw new CalcNeedsInput("any two of R, C and cut-off frequency");
        if (r is null) { r = c.Step("R", "1 / (2π × fc × C)", $"1 / (2π × {N(fc!.Value)} × {N(cap!.Value)})", 1 / (2 * Math.PI * fc.Value * cap.Value), "Ω"); }
        else if (cap is null) { cap = c.Step("C", "1 / (2π × fc × R)", $"1 / (2π × {N(fc!.Value)} × {N(r.Value)})", 1 / (2 * Math.PI * fc.Value * r.Value), "F"); }
        else fc = c.Step("Cut-off frequency", "1 / (2π × R × C)", $"1 / (2π × {N(r.Value)} × {N(cap.Value)})", 1 / (2 * Math.PI * r.Value * cap.Value), "Hz");
        var tau = c.Step("Time constant τ", "R × C", $"{N(r!.Value)} × {N(cap!.Value)}", r.Value * cap.Value, "s");
        c.Out("r", "R", r.Value, "Ω", Std(r.Value, "Ω"));
        c.Out("c", "C", cap.Value, "F", Std(cap.Value, "F", "E12"));
        c.Out("fc", "Cut-off (−3 dB)", fc ?? 1 / (2 * Math.PI * tau), "Hz");
        c.Out("tau", "Time constant τ", tau, "s");
        c.Out("settle", "Settles to 99% (5τ)", 5 * tau, "s");
    }

    private static void RlTime(CalcContext c)
    {
        var r = c.Num("r"); var l = c.Num("l");
        var tau = c.Step("τ", "L / R", $"{N(l)} / {N(r)}", l / r, "s");
        var fc = c.Step("Cut-off", "R / (2π × L)", $"{N(r)} / (2π × {N(l)})", r / (2 * Math.PI * l), "Hz");
        c.Out("tau", "Time constant τ", tau, "s");
        c.Out("settle", "Current reaches 99% (5τ)", 5 * tau, "s");
        c.Out("fc", "Cut-off", fc, "Hz");
    }

    private static void Astable(CalcContext c)
    {
        var r1 = c.Num("r1"); var r2 = c.Num("r2"); var cap = c.Num("c");
        var th = c.Step("High time", "0.693 × (R1 + R2) × C", $"0.693 × ({N(r1)} + {N(r2)}) × {N(cap)}", 0.693 * (r1 + r2) * cap, "s");
        var tl = c.Step("Low time", "0.693 × R2 × C", $"0.693 × {N(r2)} × {N(cap)}", 0.693 * r2 * cap, "s");
        var f = c.Step("Frequency", "1.44 / ((R1 + 2·R2) × C)", $"1.44 / (({N(r1)} + 2×{N(r2)}) × {N(cap)})", 1.44 / ((r1 + 2 * r2) * cap), "Hz");
        var duty = c.Step("Duty cycle", "(R1 + R2) / (R1 + 2·R2)", $"({N(r1)} + {N(r2)}) / ({N(r1)} + 2×{N(r2)})", (r1 + r2) / (r1 + 2 * r2) * 100, "%");
        c.Out("f", "Frequency", f, "Hz"); c.Out("duty", "Duty cycle", duty, "%"); c.Out("th", "High time", th, "s"); c.Out("tl", "Low time", tl, "s");
        if (r1 < 1000) c.Warn("R1 below 1 kΩ lets a large current flow into the discharge pin; use at least 1 kΩ.");
        c.Note("The duty cycle is always above 50%; add a diode across R2 for duty cycles below 50%. Use the CMOS 7555/TLC555 at 3.3 V.");
    }

    private static void Monostable(CalcContext c)
    {
        var r = c.Num("r"); var cap = c.Num("c");
        var t = c.Step("Pulse length", "1.1 × R × C", $"1.1 × {N(r)} × {N(cap)}", 1.1 * r * cap, "s");
        c.Out("t", "Pulse length", t, "s");
        if (cap > 100e-6) c.Note("Large electrolytic capacitors leak; long delays are less accurate. A microcontroller timer is often simpler.");
    }

    private static void Pwm(CalcContext c)
    {
        var f = c.Num("f"); var duty = c.Num("duty");
        if (duty is < 0 or > 100) throw new ArgumentException("Duty cycle must be 0–100%.");
        var period = c.Step("Period", "1 / f", $"1 / {N(f)}", 1 / f, "s");
        var ton = c.Step("On time", "D × T", $"{N(duty / 100)} × {N(period)}", duty / 100 * period, "s");
        c.Out("period", "Period", period, "s"); c.Out("ton", "On time", ton, "s"); c.Out("toff", "Off time", period - ton, "s");
        if (c.Opt("v") is { } v) c.Out("vavg", "Average voltage", c.Step("Average voltage", "D × V", $"{N(duty / 100)} × {N(v)}", duty / 100 * v, "V"), "V");
        if (c.Opt("clock") is { } clk && c.Opt("bits") is { } bits)
        {
            var max = c.Step("Highest PWM frequency at this resolution", "clock / 2^bits", $"{N(clk)} / 2^{N(bits)}", clk / Math.Pow(2, bits), "Hz");
            c.Out("fmax", "Max frequency at this resolution", max, "Hz");
            if (f > max) c.Warn($"{F(f, "Hz")} is above what a {bits}-bit timer can do at {F(clk, "Hz")}; lower the resolution or the frequency.");
        }
        if (f < 20_000 && f > 300) c.Note("Motor PWM between about 300 Hz and 20 kHz can be audible as a whine; 20–25 kHz is silent if your driver supports it.");
    }

    private static void Debounce(CalcContext c)
    {
        var r = c.Num("r"); var t = c.Num("bounce"); var k = c.Num("threshold");
        if (k is <= 0 or >= 1) throw new ArgumentException("Threshold must be a fraction between 0 and 1.");
        var cap = c.Step("C", "t / (R × ln(1 / (1 − k)))", $"{N(t)} / ({N(r)} × ln(1 / (1 − {N(k)})))", t / (r * Math.Log(1 / (1 - k))), "F");
        c.Out("c", "Debounce capacitor", cap, "F", Std(cap, "F", "E6", ESeries.Pick.Up));
        c.Note("Software debounce (ignore changes for 10–50 ms with millis()) needs no parts and is usually enough.");
    }

    // ======================= Transistors and op-amps =======================

    private static void BjtSwitch(CalcContext c)
    {
        var ic = c.Num("ic"); var vctrl = c.Num("vctrl"); var vbe = c.Num("vbe"); var beta = c.Num("beta"); var pin = c.Num("pinmax");
        var ib = c.Step("Base current", "Ic / βforced", $"{N(ic)} / {N(beta)}", ic / beta, "A");
        var exact = c.Step("Rb", "(Vctrl − Vbe) / Ib", $"({N(vctrl)} − {N(vbe)}) / {N(ib)}", (vctrl - vbe) / ib, "Ω");
        var rb = ESeries.Standard(exact, "E12", ESeries.Pick.Down);
        var actual = (vctrl - vbe) / rb;
        c.Out("rb", "Base resistor", rb, "Ω", Std(exact, "Ω", "E12", ESeries.Pick.Down));
        c.Out("ib", "Base current", actual, "A");
        if (actual > pin) c.Warn($"Base current {F(actual, "A")} is above the pin limit {F(pin, "A")}. Use a Darlington, a logic-level MOSFET, or a second transistor.");
        if (ic > 0.5) c.Warn("Over 500 mA: small BJTs (2N2222, BC547) are not suitable; use a logic-level MOSFET.");
        c.Note("For relays, motors and solenoids add a flyback diode (e.g. 1N4007) across the load, cathode to +.");
    }

    private static void Mosfet(CalcContext c)
    {
        var id = c.Num("id"); var rds = c.Num("rds"); var duty = c.Num("duty") / 100;
        var p = c.Step("Conduction loss", "I² × Rds(on) × D", $"{N(id)}² × {N(rds)} × {N(duty)}", id * id * rds * duty, "W");
        c.Out("p", "Power loss", p, "W");
        c.Out("vds", "Voltage drop when on", id * rds, "V");
        if (c.Opt("rth") is { } rth)
        {
            var ta = c.Num("ta"); var tjmax = c.Num("tjmax");
            var tj = c.Step("Junction temperature", "Ta + P × Rθja", $"{N(ta)} + {N(p)} × {N(rth)}", ta + p * rth, "°C");
            c.Out("tj", "Junction temperature", tj, "°C");
            if (tj > tjmax * 0.8) c.Warn($"Junction reaches {F(tj, "°C")}, too close to {F(tjmax, "°C")}. Add a heat sink, use a lower-Rds(on) part or parallel two.");
        }
        else c.Note("Give the thermal resistance (Rθja from the datasheet) to check the temperature. Without a heat sink, small packages handle well under 1 W.");
        if (c.Opt("vgate") is { } vg && c.Opt("vgsrated") is { } vr && vg < vr)
            c.Warn($"The gate is driven at {F(vg, "V")}, but Rds(on) is only guaranteed at {F(vr, "V")}. The MOSFET may only half turn on and overheat. Use a logic-level MOSFET (rated at 2.5–4.5 V) or a gate driver.");
        c.Note("Add a 100–220 Ω gate resistor and a 10 kΩ pull-down from gate to source so the MOSFET stays off while the microcontroller boots.");
    }

    private static void OpAmp(CalcContext c)
    {
        var inverting = c.Text("mode") == "inverting";
        var rin = c.Num("rin");
        double rf;
        if (c.Opt("rf") is { } given) rf = given;
        else
        {
            var g = c.Opt("gain") ?? throw new CalcNeedsInput("Rf or a target gain");
            var exact = inverting
                ? c.Step("Rf", "|G| × Rin", $"{N(Math.Abs(g))} × {N(rin)}", Math.Abs(g) * rin, "Ω")
                : c.Step("Rf", "(G − 1) × Rin", $"({N(g)} − 1) × {N(rin)}", (g - 1) * rin, "Ω");
            if (exact <= 0) throw new ArgumentException("A non-inverting amplifier has a gain of at least 1.");
            rf = ESeries.Standard(exact, "E24");
        }
        var gain = inverting
            ? c.Step("Gain", "−Rf / Rin", $"−{N(rf)} / {N(rin)}", -rf / rin, "×")
            : c.Step("Gain", "1 + Rf / Rin", $"1 + {N(rf)} / {N(rin)}", 1 + rf / rin, "×");
        c.Out("rf", "Rf", rf, "Ω", Std(rf, "Ω"));
        c.Out("gain", "Gain", gain, "×");
        if (c.Opt("vin") is { } vin)
        {
            var vout = vin * gain;
            c.Out("vout", "Output voltage", vout, "V");
            if (c.Opt("vcc") is { } vcc && (Math.Abs(vout) > vcc - 1.5 || (vout < 0 && !inverting)))
                c.Warn($"The output ({F(vout, "V")}) is near or beyond the supply ({F(vcc, "V")}). Non-rail-to-rail op-amps like the LM358 only reach about Vcc − 1.5 V; negative outputs need a negative supply.");
        }
    }

    private static void Comparator(CalcContext c)
    {
        var vref = c.Num("vref"); var r1 = c.Num("r1"); var r2 = c.Num("r2"); var vcc = c.Num("vcc");
        var up = c.Step("Rising threshold", "Vref × (R1 + R2) / R2", $"{N(vref)} × ({N(r1)} + {N(r2)}) / {N(r2)}", vref * (r1 + r2) / r2, "V");
        var down = c.Step("Falling threshold", "(Vref × (R1 + R2) − Vcc × R1) / R2", $"({N(vref)} × ({N(r1)} + {N(r2)}) − {N(vcc)} × {N(r1)}) / {N(r2)}", (vref * (r1 + r2) - vcc * r1) / r2, "V");
        c.Out("up", "Turns on above", up, "V"); c.Out("down", "Turns off below", down, "V"); c.Out("hyst", "Hysteresis", up - down, "V");
        c.Note("Open-collector comparators (LM393) need a pull-up on the output, and the output high level is set by that pull-up.");
    }

    // ======================= Power =======================

    private static void LinearRegulator(CalcContext c)
    {
        var vin = c.Num("vin"); var vout = c.Num("vout"); var il = c.Num("iload"); var iq = c.Num("iq"); var drop = c.Num("dropout");
        var p = c.Step("Dissipation", "(Vin − Vout) × I + Vin × Iq", $"({N(vin)} − {N(vout)}) × {N(il)} + {N(vin)} × {N(iq)}", (vin - vout) * il + vin * iq, "W");
        var eff = c.Step("Efficiency", "Vout × I / (Vin × (I + Iq))", $"{N(vout)} × {N(il)} / ({N(vin)} × ({N(il)} + {N(iq)}))", vout * il / (vin * (il + iq)) * 100, "%");
        c.Out("p", "Heat in the regulator", p, "W"); c.Out("eff", "Efficiency", eff, "%"); c.Out("headroom", "Input headroom", vin - vout, "V");
        if (vin - vout < drop) c.Warn($"Only {F(vin - vout, "V")} headroom; this regulator needs at least {F(drop, "V")} (dropout). The output will sag. Use an LDO or a higher input.");
        if (c.Opt("rth") is { } rth)
        {
            var tj = c.Step("Junction temperature", "Ta + P × Rθja", $"{N(c.Num("ta"))} + {N(p)} × {N(rth)}", c.Num("ta") + p * rth, "°C");
            c.Out("tj", "Junction temperature", tj, "°C");
            if (tj > c.Num("tjmax")) c.Warn($"{F(tj, "°C")} exceeds the {F(c.Num("tjmax"), "°C")} limit: the regulator will shut down. Add a heat sink (see the heat-sink calculator) or use a buck converter.");
        }
        else if (p > 1) c.Warn($"{F(p, "W")} is a lot of heat for a linear regulator without a heat sink (a TO-220 alone manages about 1–1.5 W). Consider a buck converter.");
        if (eff < 50) c.Note("Below 50% efficiency a buck converter saves battery and heat.");
    }

    private static void Heatsink(CalcContext c)
    {
        var p = c.Num("p"); var rjc = c.Num("rjc"); var rcs = c.Num("rcs"); var tj = c.Num("tjmax"); var ta = c.Num("ta");
        var total = c.Step("Total allowed", "(Tj,max − Ta) / P", $"({N(tj)} − {N(ta)}) / {N(p)}", (tj - ta) / p, "°C/W");
        var rsa = c.Step("Heat sink Rθsa", "total − Rθjc − Rθcs", $"{N(total)} − {N(rjc)} − {N(rcs)}", total - rjc - rcs, "°C/W");
        c.Out("rsa", "Required heat sink (or better)", rsa, "°C/W");
        if (rsa <= 0) c.Warn("No heat sink can do this: reduce the power (more efficient part or converter) or allow a lower ambient.");
        else if (rsa < 2) c.Warn("Below 2 °C/W needs a large heat sink or a fan.");
    }

    private static void Buck(CalcContext c)
    {
        var vin = c.Num("vin"); var vout = c.Num("vout"); var io = c.Num("iout"); var f = c.Num("fsw"); var r = c.Num("ripple"); var eff = c.Num("eff") / 100;
        if (vout >= vin) throw new ArgumentException("A buck converter needs Vout below Vin; use a boost converter.");
        var d = c.Step("Duty cycle", "Vout / (Vin × η)", $"{N(vout)} / ({N(vin)} × {N(eff)})", vout / (vin * eff), "");
        var di = c.Step("Ripple current", "r × Iout", $"{N(r)} × {N(io)}", r * io, "A");
        var l = c.Step("Inductor", "(Vin − Vout) × D / (f × ΔI)", $"({N(vin)} − {N(vout)}) × {N(d)} / ({N(f)} × {N(di)})", (vin - vout) * d / (f * di), "H");
        var ipk = c.Step("Peak inductor current", "Iout + ΔI / 2", $"{N(io)} + {N(di)} / 2", io + di / 2, "A");
        var iin = c.Step("Input current", "Vout × Iout / (Vin × η)", $"{N(vout)} × {N(io)} / ({N(vin)} × {N(eff)})", vout * io / (vin * eff), "A");
        c.Out("d", "Duty cycle", d * 100, "%"); c.Out("l", "Inductor (minimum)", l, "H", Std(l, "H", "E6", ESeries.Pick.Up));
        c.Out("ipk", "Inductor saturation current needed (≥)", ipk, "A"); c.Out("iin", "Input current", iin, "A"); c.Out("pin", "Input power", vout * io / eff, "W");
        c.Note("Ready-made modules (LM2596, MP1584, XL4015) already contain the inductor: check their continuous current rating with margin.");
    }

    private static void Boost(CalcContext c)
    {
        var vin = c.Num("vin"); var vout = c.Num("vout"); var io = c.Num("iout"); var f = c.Num("fsw"); var r = c.Num("ripple"); var eff = c.Num("eff") / 100;
        if (vout <= vin) throw new ArgumentException("A boost converter needs Vout above Vin.");
        var d = c.Step("Duty cycle", "1 − Vin × η / Vout", $"1 − {N(vin)} × {N(eff)} / {N(vout)}", 1 - vin * eff / vout, "");
        var iin = c.Step("Input current", "Vout × Iout / (Vin × η)", $"{N(vout)} × {N(io)} / ({N(vin)} × {N(eff)})", vout * io / (vin * eff), "A");
        var di = c.Step("Ripple current", "r × Iin", $"{N(r)} × {N(iin)}", r * iin, "A");
        var l = c.Step("Inductor", "Vin × D / (f × ΔI)", $"{N(vin)} × {N(d)} / ({N(f)} × {N(di)})", vin * d / (f * di), "H");
        var ipk = c.Step("Peak switch current", "Iin + ΔI / 2", $"{N(iin)} + {N(di)} / 2", iin + di / 2, "A");
        c.Out("d", "Duty cycle", d * 100, "%"); c.Out("iin", "Input current", iin, "A"); c.Out("l", "Inductor (minimum)", l, "H", Std(l, "H", "E6", ESeries.Pick.Up));
        c.Out("ipk", "Peak switch current", ipk, "A");
        if (c.Opt("ilimit") is { } lim && ipk > lim * 0.8) c.Warn($"The peak switch current ({F(ipk, "A")}) is close to or over the converter's {F(lim, "A")} limit. MT3608 modules, for example, cannot give 1 A at 12 V from 3.7 V.");
        if (d > 0.85) c.Warn("Duty cycle above 85%: conversion ratio too high for one stage; efficiency and stability suffer.");
    }

    private static void Battery(CalcContext c)
    {
        var cap = c.Num("capacity"); var usable = c.Num("usable") / 100;
        double i;
        if (c.Opt("i") is { } given) i = given;
        else if (c.Opt("p") is { } p)
        {
            var v = c.Opt("v") ?? throw new CalcNeedsInput("battery voltage (to turn power into current)");
            i = c.Step("Average current", "P / V", $"{N(p)} / {N(v)}", p / v, "A");
        }
        else throw new CalcNeedsInput("average current or average power");
        var hours = c.Step("Run time", "Capacity × usable / I", $"{N(cap)} × {N(usable)} / {N(i)}", cap * usable / i, "h");
        var crate = c.Step("C-rate", "I / Capacity", $"{N(i)} / {N(cap)}", i / cap, "C");
        c.Out("hours", "Run time", hours, "h");
        c.Out("minutes", "Run time", hours * 60, "min");
        c.Out("crate", "Average C-rate", crate, "C");
        if (c.Opt("v") is { } bv) c.Out("wh", "Energy", cap * bv, "Wh");
        if (c.Opt("peak") is { } pk)
        {
            var cpk = pk / cap;
            c.Out("cpeak", "Peak C-rate", cpk, "C");
            if (c.Opt("maxc") is { } maxc && cpk > maxc) c.Warn($"Peak current needs {cpk:0.#}C but the battery is rated {maxc:0.#}C: voltage sag and heating. Use a higher-C or larger battery.");
        }
        if (c.Opt("maxc") is { } mc && crate > mc) c.Warn($"Average draw ({crate:0.#}C) exceeds the {mc:0.#}C rating.");
        c.Note("LiPo/Li-ion safety: use a balance charger, never charge unattended or a puffed/punctured pack, and cut off at 3.0–3.3 V per cell (FR-ESF1).");
    }

    [GeneratedRegex(@"^\s*(?<name>[^:=]+?)\s*[:=]\s*(?<value>.+?)\s*$")]
    private static partial Regex LoadLine();

    private static void PowerBudget(CalcContext c)
    {
        var v = c.Num("v");
        var total = 0.0;
        var parts = new List<string>();
        foreach (var line in c.Text("loads").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = LoadLine().Match(line);
            if (!m.Success || !Eng.TryParse(m.Groups["value"].Value, "A", out var a, out var err))
                throw new ArgumentException($"Load '{line}' should look like 'ESP32: 240mA'.");
            c.Out("load_" + parts.Count, m.Groups["name"].Value, a, "A");
            parts.Add(N(a));
            total += a;
        }
        if (parts.Count == 0) throw new CalcNeedsInput("loads, e.g. 'ESP32: 240mA, sensors: 30mA'");
        var sum = c.Step("Total current", "Σ loads", string.Join(" + ", parts), total, "A");
        c.Out("total", "Total current", sum, "A");
        c.Out("power", "Total power", sum * v, "W");
        var margin = c.Num("margin") / 100;
        var needed = c.Step("With design margin", "total × (1 + margin)", $"{N(sum)} × (1 + {N(margin)})", sum * (1 + margin), "A");
        c.Out("needed", "Supply rating needed", needed, "A");
        if (c.Opt("limit") is { } lim && needed > lim) c.Warn($"The rail needs {F(needed, "A")} with margin but the supply/regulator gives {F(lim, "A")}. Split loads across rails or use a bigger regulator.");
    }

    private static void CapEnergy(CalcContext c)
    {
        var cap = c.Num("c"); var v = c.Num("v");
        var e = c.Step("Energy", "½ × C × V²", $"0.5 × {N(cap)} × {N(v)}²", 0.5 * cap * v * v, "J");
        var q = c.Step("Charge", "C × V", $"{N(cap)} × {N(v)}", cap * v, "C");
        c.Out("e", "Stored energy", e, "J"); c.Out("q", "Charge", q, "C");
        if (c.Opt("rated") is { } rated && v > rated * 0.8) c.Warn($"Working at {v / rated * 100:0}% of the {F(rated, "V")} rating; use a capacitor rated at least 25–50% above the working voltage.");
        if (e > 1) c.Warn("More than 1 J can give a painful shock or weld a screwdriver tip: discharge through a resistor before touching.");
    }

    // ======================= Wiring and PCB =======================

    /// <summary>AWG → (chassis wiring A, conservative/bundled A). Typical published values; insulation rating matters.</summary>
    private static readonly SortedDictionary<int, (double Chassis, double Bundled)> Ampacity = new()
    {
        [10] = (55, 15), [12] = (41, 9.3), [14] = (32, 5.9), [16] = (22, 3.7), [18] = (16, 2.3), [20] = (11, 1.5),
        [22] = (7, 0.92), [24] = (3.5, 0.577), [26] = (2.2, 0.361), [28] = (1.4, 0.226), [30] = (0.86, 0.142),
    };

    internal static double AwgArea(int awg) { var d = 0.127e-3 * Math.Pow(92, (36 - awg) / 39.0); return Math.PI * d * d / 4; }

    private static void Wire(CalcContext c)
    {
        const double rho = 1.724e-8; // copper at 20 °C, Ω·m
        var i = c.Num("i"); var len = c.Num("length"); var v = c.Num("v"); var maxdrop = c.Num("maxdrop") / 100;
        int? awg = c.Opt("awg") is { } a ? (int)Math.Round(a) : null;
        double area;
        if (awg is { } g) area = c.Step($"Cross-section of {g} AWG", "π × d² / 4, d = 0.127 mm × 92^((36 − n)/39)", "", AwgArea(g) * 1e6, "mm²") / 1e6;
        else if (c.Opt("area") is { } mm2) area = mm2 * 1e-6;
        else throw new CalcNeedsInput("wire gauge (AWG) or cross-section (mm²)");
        var r = c.Step("Loop resistance (out and back)", "ρ × 2L / A", $"1.724e-8 × 2 × {N(len)} / {N(area)}", rho * 2 * len / area, "Ω");
        var drop = c.Step("Voltage drop", "I × R", $"{N(i)} × {N(r)}", i * r, "V");
        var loss = c.Step("Power lost in the wire", "I² × R", $"{N(i)}² × {N(r)}", i * i * r, "W");
        c.Out("r", "Wire resistance", r, "Ω"); c.Out("drop", "Voltage drop", drop, "V"); c.Out("droppct", "Drop", drop / v * 100, "%"); c.Out("loss", "Power loss", loss, "W");
        if (drop / v > maxdrop) c.Warn($"Drop is {drop / v * 100:0.#}%, over the {maxdrop * 100:0.#}% limit: use thicker wire or a shorter run.");
        if (awg is { } gg && Ampacity.TryGetValue(gg, out var amp))
        {
            c.Out("ampacity", $"{gg} AWG ampacity (chassis / bundled)", amp.Chassis, "A", $"{amp.Bundled} A bundled");
            if (i > amp.Chassis) c.Warn($"{F(i, "A")} is above the {amp.Chassis} A chassis rating of {gg} AWG: the wire will overheat.");
            else if (i > amp.Bundled) c.Note($"Above the conservative {amp.Bundled} A rating: fine for short, ventilated runs only.");
        }
        var suggest = Ampacity.Keys.Where(k => Ampacity[k].Chassis >= i * 1.25 && i * rho * 2 * len / AwgArea(k) / v <= maxdrop).DefaultIfEmpty(0).Max();
        if (suggest > 0) c.Out("suggest", "Thinnest suitable gauge", suggest, "AWG", $"{AwgArea(suggest) * 1e6:0.##} mm²");
        else c.Warn("No gauge from 10–30 AWG meets both the current and the drop limit; use 8 AWG or thicker, or raise the voltage.");
    }

    private static void TraceWidth(CalcContext c)
    {
        var i = c.Num("i"); var dt = c.Num("rise"); var oz = c.Num("oz");
        var k = c.Text("layer") == "internal" ? 0.024 : 0.048;
        var area = c.Step("Cross-section (mil²)", "(I / (k × ΔT^0.44))^(1/0.725)", $"({N(i)} / ({N(k)} × {N(dt)}^0.44))^(1/0.725)", Math.Pow(i / (k * Math.Pow(dt, 0.44)), 1 / 0.725), "");
        var widthMil = c.Step("Width (mil)", "A / (thickness × 1.378 mil/oz)", $"{N(area)} / ({N(oz)} × 1.378)", area / (oz * 1.378), "");
        c.Out("mm", "Minimum trace width", widthMil * 0.0254, "mm");
        c.Out("mil", "Minimum trace width", widthMil, "mil");
        if (widthMil * 0.0254 < 0.15) c.Note("Below 0.15 mm: most cheap PCB services have a 0.15–0.2 mm minimum; use 0.25 mm for signals anyway.");
        c.Note("IPC-2221 is conservative for short traces; for motors use wide pours or 2 oz copper, and add vias in parallel when changing layers.");
    }

    // ======================= Signals =======================

    private static void Adc(CalcContext c)
    {
        var bits = c.Num("bits"); var vref = c.Num("vref");
        var steps = Math.Pow(2, bits);
        var lsb = c.Step("Voltage per step (LSB)", "Vref / 2^n", $"{N(vref)} / {N(steps)}", vref / steps, "V");
        c.Out("lsb", "Voltage per step", lsb, "V"); c.Out("max", "Maximum code", steps - 1, "");
        if (c.Opt("code") is { } code) c.Out("vin", "Voltage for the reading", c.Step("Voltage", "code × Vref / 2^n", $"{N(code)} × {N(vref)} / {N(steps)}", code * vref / steps, "V"), "V");
        if (c.Opt("vin") is { } vin)
        {
            if (vin > vref) c.Warn($"{F(vin, "V")} is above the reference: the reading saturates, and above the supply it can damage the pin. Use a divider.");
            c.Out("code", "Expected reading", c.Step("Code", "floor(Vin × 2^n / Vref)", $"floor({N(vin)} × {N(steps)} / {N(vref)})", Math.Min(steps - 1, Math.Floor(vin * steps / vref)), ""), "");
        }
        c.Note("ESP32 ADCs are non-linear near 0 V and above ~3.1 V (11 dB attenuation); use the calibrated analogReadMilliVolts().");
    }

    private static void Dac(CalcContext c)
    {
        var bits = c.Num("bits"); var vref = c.Num("vref"); var code = c.Num("code");
        var steps = Math.Pow(2, bits);
        if (code < 0 || code >= steps) throw new ArgumentException($"Code must be 0–{steps - 1}.");
        c.Out("v", "Output voltage", c.Step("Vout", "code × Vref / 2^n", $"{N(code)} × {N(vref)} / {N(steps)}", code * vref / steps, "V"), "V");
    }

    private static void SensorScale(CalcContext c)
    {
        double raw = c.Num("raw"), r1 = c.Num("raw1"), v1 = c.Num("val1"), r2 = c.Num("raw2"), v2 = c.Num("val2");
        if (r1 == r2) throw new ArgumentException("The two calibration points need different raw readings.");
        var slope = c.Step("Slope", "(val2 − val1) / (raw2 − raw1)", $"({N(v2)} − {N(v1)}) / ({N(r2)} − {N(r1)})", (v2 - v1) / (r2 - r1), "");
        var value = c.Step("Value", "val1 + slope × (raw − raw1)", $"{N(v1)} + {N(slope)} × ({N(raw)} − {N(r1)})", v1 + slope * (raw - r1), "");
        c.Out("value", "Scaled value", value, ""); c.Out("slope", "Slope", slope, ""); c.Out("offset", "Offset", v1 - slope * r1, "");
        if (raw < Math.Min(r1, r2) || raw > Math.Max(r1, r2)) c.Note("The reading is outside the calibration points (extrapolated).");
    }

    private static void BaudError(CalcContext c)
    {
        var clk = c.Num("clock"); var baud = c.Num("baud"); var div = c.Text("doublespeed") == "yes" ? 8 : 16;
        var ubrr = Math.Round(clk / (div * baud) - 1);
        c.Steps.Add(new CalcStep("Divisor", $"round(f / ({div} × baud) − 1)", $"round({N(clk)} / ({div} × {N(baud)}) − 1)", N(ubrr)));
        var actual = c.Step("Actual baud", $"f / ({div} × (UBRR + 1))", $"{N(clk)} / ({div} × ({N(ubrr)} + 1))", clk / (div * (ubrr + 1)), "baud");
        var err = c.Step("Error", "(actual − baud) / baud", $"({N(actual)} − {N(baud)}) / {N(baud)}", (actual - baud) / baud * 100, "%");
        c.Out("ubrr", "Divisor (UBRR)", ubrr, ""); c.Out("actual", "Actual baud", actual, "baud"); c.Out("error", "Error", err, "%");
        if (Math.Abs(err) > 2) c.Warn($"{err:0.##}% error is too high (keep within ±2%): expect garbled data. {(div == 16 ? "Try double speed, " : "")}a different baud or a UART-friendly crystal (e.g. 14.7456 MHz).");
    }

    // ======================= Robotics =======================

    private static void WheelSpeed(CalcContext c)
    {
        var d = c.Num("diameter");
        var circ = c.Step("Circumference", "π × d", $"π × {N(d)}", Math.PI * d, "m");
        if (c.Opt("rpm") is { } rpm) c.Out("speed", "Linear speed", c.Step("Speed", "rpm × π × d / 60", $"{N(rpm)} × {N(circ)} / 60", rpm * circ / 60, "m/s"), "m/s");
        else if (c.Opt("speed") is { } v) c.Out("rpm", "Wheel speed", c.Step("rpm", "v × 60 / (π × d)", $"{N(v)} × 60 / {N(circ)}", v * 60 / circ, "rpm"), "rpm");
        else throw new CalcNeedsInput("wheel speed (rpm) or linear speed (m/s)");
        c.Out("circ", "Distance per wheel turn", circ, "m");
    }

    private static void DriveTorque(CalcContext c)
    {
        var m = c.Num("mass"); var r = c.Num("diameter") / 2; var n = Math.Max(1, c.Num("motors")); var slope = c.Num("slope") * Math.PI / 180;
        var a = c.Num("accel"); var crr = c.Num("crr"); var eff = c.Num("eff") / 100; var sf = c.Num("sf"); var mu = c.Num("mu");
        var froll = c.Step("Rolling resistance", "Crr × m × g × cos θ", $"{N(crr)} × {N(m)} × 9.81 × cos {N(c.Num("slope"))}°", crr * m * G * Math.Cos(slope), "N");
        var fslope = c.Step("Slope force", "m × g × sin θ", $"{N(m)} × 9.81 × sin {N(c.Num("slope"))}°", m * G * Math.Sin(slope), "N");
        var facc = c.Step("Acceleration force", "m × a", $"{N(m)} × {N(a)}", m * a, "N");
        var f = c.Step("Total tractive force", "F_roll + F_slope + F_acc", $"{N(froll)} + {N(fslope)} + {N(facc)}", froll + fslope + facc, "N");
        var tWheel = c.Step("Torque per motor (at the wheel)", "F × r / (n × η) × SF", $"{N(f)} × {N(r)} / ({N(n)} × {N(eff)}) × {N(sf)}", f * r / (n * eff) * sf, "N·m");
        c.Out("force", "Total tractive force", f, "N");
        c.Out("torque", "Required torque per motor", tWheel, "N·m", $"{Eng.Format(tWheel / 0.0980665, "kg·cm")}");
        var traction = c.Step("Maximum traction (all wheels driven)", "μ × m × g × cos θ", $"{N(mu)} × {N(m)} × 9.81 × cos {N(c.Num("slope"))}°", mu * m * G * Math.Cos(slope), "N");
        if (f > traction) c.Warn($"The robot needs {F(f, "N")} of thrust but the tyres can only grip {F(traction, "N")}: the wheels will slip. Reduce the slope/acceleration or use grippier tyres.");
        if (c.Opt("speed") is { } v)
        {
            var rpm = c.Step("Wheel speed", "v × 60 / (2π × r)", $"{N(v)} × 60 / (2π × {N(r)})", v * 60 / (2 * Math.PI * r), "rpm");
            var p = c.Step("Mechanical power per motor", "F × v / (n × η)", $"{N(f)} × {N(v)} / ({N(n)} × {N(eff)})", f * v / (n * eff), "W");
            c.Out("rpm", "Wheel speed needed", rpm, "rpm"); c.Out("power", "Power per motor", p, "W");
        }
        if (c.Opt("motortorque") is { } mt)
        {
            var margin = (mt / tWheel - 1) * 100;
            c.Out("margin", "Chosen motor margin", margin, "%", margin >= 0 ? "PASS" : "FAIL");
            if (margin < 0) c.Warn($"The chosen motor gives {F(mt, "N·m")}, {(-margin):0}% short of the {F(tWheel, "N·m")} needed (with safety factor). Use a higher gear ratio or a stronger motor.");
        }
        c.Note("Compare with the motor's rated (not stall) torque after the gearbox. Running near stall overheats motors and drivers.");
    }

    private static void GearRatio(CalcContext c)
    {
        var rpm = c.Num("rpm"); var eff = c.Num("eff") / 100;
        double ratio;
        if (c.Opt("ratio") is { } given) ratio = given;
        else if (c.Opt("target") is { } t) ratio = c.Step("Gear ratio", "motor rpm / target rpm", $"{N(rpm)} / {N(t)}", rpm / t, "");
        else throw new CalcNeedsInput("gear ratio or target output speed");
        c.Out("ratio", "Gear ratio", ratio, "", $"{ratio:0.##}:1");
        c.Out("rpm", "Output speed", c.Step("Output speed", "motor rpm / ratio", $"{N(rpm)} / {N(ratio)}", rpm / ratio, "rpm"), "rpm");
        if (c.Opt("torque") is { } tq)
        {
            var tout = c.Step("Output torque", "T × ratio × η", $"{N(tq)} × {N(ratio)} × {N(eff)}", tq * ratio * eff, "N·m");
            c.Out("torque", "Output torque", tout, "N·m", Eng.Format(tout / 0.0980665, "kg·cm"));
        }
    }

    private static void MotorPower(CalcContext c)
    {
        var t = c.Num("torque"); var rpm = c.Num("rpm"); var eff = c.Num("eff") / 100;
        var w = c.Step("Angular speed", "rpm × 2π / 60", $"{N(rpm)} × 2π / 60", rpm * 2 * Math.PI / 60, "rad/s");
        var p = c.Step("Mechanical power", "T × ω", $"{N(t)} × {N(w)}", t * w, "W");
        c.Out("p", "Mechanical power", p, "W");
        if (c.Opt("v") is { } v) c.Out("i", "Supply current", c.Step("Current", "P / (V × η)", $"{N(p)} / ({N(v)} × {N(eff)})", p / (v * eff), "A"), "A");
    }

    private static void Stepper(CalcContext c)
    {
        var steps = c.Num("steps"); var micro = c.Num("micro");
        var perRev = c.Step("Microsteps per revolution", "steps × microstepping", $"{N(steps)} × {N(micro)}", steps * micro, "");
        double mmPerRev;
        if (c.Opt("lead") is { } lead) mmPerRev = lead;
        else if (c.Opt("teeth") is { } teeth && c.Opt("pitch") is { } pitch) mmPerRev = c.Step("Travel per revolution", "teeth × pitch", $"{N(teeth)} × {N(pitch)} mm", teeth * pitch, "mm");
        else throw new CalcNeedsInput("lead screw lead, or pulley teeth and belt pitch");
        var spm = c.Step("Steps per mm", "microsteps per rev / travel per rev", $"{N(perRev)} / {N(mmPerRev)}", perRev / mmPerRev, "");
        c.Out("spm", "Steps per mm", spm, ""); c.Out("res", "Resolution", 1000 / spm, "", "µm per microstep");
        if (micro > 16) c.Note("Microstepping above 1/16 improves smoothness, not accuracy: torque per microstep falls sharply.");
    }

    private static void Encoder(CalcContext c)
    {
        var cpr = c.Num("cpr"); var gear = c.Num("gear"); var quad = c.Num("quad"); var d = c.Num("diameter");
        var perWheel = c.Step("Counts per wheel revolution", "CPR × gear × decoding", $"{N(cpr)} × {N(gear)} × {N(quad)}", cpr * gear * quad, "");
        var mmPer = c.Step("Distance per count", "π × d / counts", $"π × {N(d * 1000)} mm / {N(perWheel)}", Math.PI * d * 1000 / perWheel, "mm");
        c.Out("counts", "Counts per wheel revolution", perWheel, ""); c.Out("mm", "Distance per count", mmPer, "mm");
        if (c.Opt("counts") is { } n) c.Out("distance", "Distance travelled", c.Step("Distance", "counts × distance per count", $"{N(n)} × {N(mmPer)}", n * mmPer / 1000, "m"), "m");
    }

    private static void ServoTorque(CalcContext c)
    {
        var load = c.Num("load"); var len = c.Num("length"); var arm = c.Num("armmass"); var sf = c.Num("sf");
        var t = c.Step("Holding torque", "(m_load × L + m_arm × L/2) × g", $"({N(load)} × {N(len)} + {N(arm)} × {N(len)}/2) × 9.81", (load * len + arm * len / 2) * G, "N·m");
        var need = c.Step("With safety factor", "T × SF", $"{N(t)} × {N(sf)}", t * sf, "N·m");
        var kgcm = need / 0.0980665;
        c.Out("torque", "Torque needed (with SF)", need, "N·m", Eng.Format(kgcm, "kg·cm"));
        if (c.Opt("rating") is { } rating)
        {
            var margin = (rating / kgcm - 1) * 100;
            c.Out("margin", "Servo margin", margin, "%", margin >= 0 ? "PASS" : "FAIL");
            if (margin < 0) c.Warn($"The servo is rated {Eng.Format(rating, "kg·cm")} but {Eng.Format(kgcm, "kg·cm")} is needed. Shorten the arm, lighten the load or use a stronger servo.");
        }
        c.Note("Servo torque ratings are stall values at a stated voltage; continuous holding should stay well below them.");
    }

    private static void PidZn(CalcContext c)
    {
        var ku = c.Num("ku"); var tu = c.Num("tu"); var type = c.Text("type");
        var (kpF, tiF, tdF) = type switch { "p" => (0.5, 0.0, 0.0), "pi" => (0.45, 1 / 1.2, 0.0), "nobounce" => (0.2, 0.5, 1 / 3.0), _ => (0.6, 0.5, 0.125) };
        var kp = c.Step("Kp", $"{N(kpF)} × Ku", $"{N(kpF)} × {N(ku)}", kpF * ku, "");
        c.Out("kp", "Kp", kp, "");
        if (tiF > 0)
        {
            var ti = tiF * tu;
            c.Out("ki", "Ki", c.Step("Ki", "Kp / Ti, Ti = " + N(tiF) + " × Tu", $"{N(kp)} / {N(ti)}", kp / ti, ""), "");
        }
        if (tdF > 0)
        {
            var td = tdF * tu;
            c.Out("kd", "Kd", c.Step("Kd", "Kp × Td, Td = " + N(tdF) + " × Tu", $"{N(kp)} × {N(td)}", kp * td, ""), "");
        }
        c.Note("Ziegler–Nichols gives aggressive starting values. Find Ku by raising Kp (Ki = Kd = 0) until steady oscillation; Tu is its period. Then reduce Kp ~20% if it overshoots.");
    }
}
