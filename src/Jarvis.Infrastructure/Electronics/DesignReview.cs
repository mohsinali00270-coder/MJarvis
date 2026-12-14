using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Electronics;

public enum Severity { Error, Warning, Info }

public sealed record Finding(Severity Severity, string Rule, string Message, string Fix, IReadOnlyList<string> Refs);

public sealed record RailBudget(string Rail, double Voltage, double TypicalA, double PeakA, double? MaxA, IReadOnlyList<(string Ref, string Name, double TypA, double PeakA)> Loads,
    double? RunTimeHours, double? RegulatorHeatW);

public sealed record ReviewResult(IReadOnlyList<Finding> Findings, IReadOnlyList<RailBudget> Budget)
{
    public int Errors => Findings.Count(f => f.Severity == Severity.Error);
    public int Warnings => Findings.Count(f => f.Severity == Severity.Warning);

    public string ToMarkdown()
    {
        var sb = new StringBuilder($"## Design review: {Errors} error(s), {Warnings} warning(s)\n");
        foreach (var group in Findings.OrderBy(f => f.Severity).GroupBy(f => f.Severity))
        {
            sb.AppendLine($"\n### {(group.Key == Severity.Error ? "✖ Errors" : group.Key == Severity.Warning ? "⚠ Warnings" : "ℹ Notes")}");
            foreach (var f in group) sb.AppendLine($"- **{f.Message}**{(f.Refs.Count > 0 ? $" ({string.Join(", ", f.Refs)})" : "")}  \n  Fix: {f.Fix}");
        }
        if (Findings.Count == 0) sb.AppendLine("\nNo problems found by the rule checks.");
        if (Budget.Count > 0)
        {
            sb.AppendLine("\n## Power budget\n\n| Rail | Voltage | Typical | Peak | Supply limit | Run time |\n|---|---|---|---|---|---|");
            foreach (var r in Budget)
                sb.AppendLine($"| {r.Rail} | {r.Voltage:0.##} V | {Eng.Format(r.TypicalA, "A")} | {Eng.Format(r.PeakA, "A")} | {(r.MaxA is { } m ? Eng.Format(m, "A") : "—")} | {(r.RunTimeHours is { } h ? $"{h:0.#} h" : "—")} |");
            foreach (var r in Budget.Where(b => b.Loads.Count > 0))
                sb.AppendLine($"\n**{r.Rail}:** " + string.Join(", ", r.Loads.Select(l => $"{l.Ref} {l.Name} {Eng.Format(l.TypA, "A")} (peak {Eng.Format(l.PeakA, "A")})")));
        }
        sb.AppendLine($"\n_{CalcResult.DatasheetNote}_");
        return sb.ToString();
    }
}

/// <summary>FR-ED4/ED5/ESF: rule checks on a design. Heuristic by nature: it flags likely problems and says why.</summary>
public static partial class DesignReview
{
    [GeneratedRegex(@"^(vcc|vin|v\+|vdd|vm|vmot|vs|\+|red|bat\+|b\+|in\+|5v|3v3|3\.3v|12v|vbus|vsys|v_in|power|pwr|p\+|out\+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PowerPin();
    [GeneratedRegex(@"^(gnd|−|-|vss|brown|black|bat-|b-|in-|out-|p-|0v|ground)$", RegexOptions.IgnoreCase)]
    private static partial Regex GroundPin();
    [GeneratedRegex(@"^(sig|signal|pwm|ctrl|in|orange|yellow|white|s|data|dat)$", RegexOptions.IgnoreCase)]
    private static partial Regex SignalPin();
    [GeneratedRegex(@"^(vm|vmot|vs|12v|v\+|b\+|vin|vbat|\+)$", RegexOptions.IgnoreCase)]
    private static partial Regex MotorSupplyPin();
    /// <summary>Pins that are outputs of the part (so the controller does not drive them).</summary>
    [GeneratedRegex(@"^(tx|txd|out|echo|d0|do|a0|int|irq|miso|so|sdo|state|a|b)$", RegexOptions.IgnoreCase)]
    private static partial Regex PartOutputPin();
    [GeneratedRegex(@"^(\d+)v(\d*)$", RegexOptions.IgnoreCase)]
    private static partial Regex VoltName();
    [GeneratedRegex(@"\b(mains|230\s?v|240\s?v|220\s?v|120\s?v|110\s?v|vac|ac\s+wall)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Mains();

    public static ReviewResult Run(HwDesign d)
    {
        var f = new List<Finding>();
        void Add(Severity s, string rule, string msg, string fix, params string[] refs) => f.Add(new Finding(s, rule, msg, fix, refs));
        var board = d.BoardInfo;
        var ctrl = d.Controller;

        // ---- structure ----
        foreach (var net in d.Nets)
            foreach (var node in net.Nodes.Where(n => d.Part(HwNode.RefOf(n)) is null))
                Add(Severity.Error, "unknown-part", $"Net {net.Name} refers to {node}, but there is no part {HwNode.RefOf(node)}", "Add the part or remove the connection.", HwNode.RefOf(node));
        foreach (var dup in d.Nets.SelectMany(n => n.Nodes.Select(x => (Net: n.Name, Node: x))).GroupBy(x => x.Node, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(x => x.Net).Distinct().Count() > 1))
            Add(Severity.Error, "node-on-two-nets", $"{dup.Key} is on several nets ({string.Join(", ", dup.Select(x => x.Net))}) — they are effectively shorted together", "Keep each pin on exactly one net.", HwNode.RefOf(dup.Key));
        if (ctrl is null) Add(Severity.Info, "no-controller", "No microcontroller in the design", "Add a controller part (uno, nano, esp32, pico…) to get pin checks and firmware.");

        // ---- ground ----
        var groundNets = d.Nets.Where(n => HwDesign.IsGround(n.Name)).ToList();
        var grounded = groundNets.SelectMany(n => n.Nodes).Select(HwNode.RefOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (groundNets.Count == 0 && d.Parts.Count > 1) Add(Severity.Error, "no-ground", "There is no ground net (GND)", "Create a GND net and connect every module's GND to it.");
        else
        {
            foreach (var p in d.Parts.Where(p => p.Info?.Category is "controller" or "motor-driver" or "sensor" or "communication" or "display" or "power" or "battery" or "interface"))
                if (!grounded.Contains(p.Ref))
                    Add(Severity.Error, "no-common-ground", $"{p.Ref} ({p.DisplayName}) has no ground connection — without a common ground its signals are meaningless", $"Connect {p.Ref}.GND to the common GND net.", p.Ref);
            if (groundNets.Count > 1)
                Add(Severity.Warning, "split-ground", $"Several ground nets ({string.Join(", ", groundNets.Select(g => g.Name))})", "Make sure they are joined at one point (star ground), or merge them with rename_net.");
        }

        // ---- net voltages ----
        double? NetV(HwNet net)
        {
            if (d.Power.FirstOrDefault(p => p.Name.Equals(net.Name, StringComparison.OrdinalIgnoreCase)) is { } rail) return rail.Voltage;
            if (VoltName().Match(net.Name) is { Success: true } m) return double.Parse($"{m.Groups[1].Value}.{(m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : "0")}", CultureInfo.InvariantCulture);
            if (ctrl is not null && board is not null)
                foreach (var node in net.Nodes.Where(x => HwNode.RefOf(x).Equals(ctrl.Ref, StringComparison.OrdinalIgnoreCase)))
                {
                    var pin = HwNode.PinOf(node).ToUpperInvariant();
                    if (pin is "5V" or "VBUS" or "VU") return 5;
                    if (pin is "3V3" or "3.3V") return 3.3;
                }
            return null;
        }
        // Motor terminals (+/−) on driver outputs are not supplies: only non-actuator power pins count.
        bool IsPowerNet(HwNet net) => !HwDesign.IsGround(net.Name) && (NetV(net) is not null ||
            net.Nodes.Any(x => PowerPin().IsMatch(HwNode.PinOf(x)) && d.Part(HwNode.RefOf(x))?.Info?.Category is not ("actuator" or null)));
        bool CtrlPowerNode(string node) => ctrl is not null && HwNode.RefOf(node).Equals(ctrl.Ref, StringComparison.OrdinalIgnoreCase) && board?.IsPowerPin(HwNode.PinOf(node)) == true;

        // ---- pin map ----
        if (board is not null && ctrl is not null)
        {
            var wifi = (d.Description + " " + string.Join(" ", d.Requirements)).Contains("wi-fi", StringComparison.OrdinalIgnoreCase)
                       || (d.Description + string.Join(" ", d.Requirements)).Contains("wifi", StringComparison.OrdinalIgnoreCase);
            foreach (var group in d.Pins.GroupBy(p => p.Pin, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                Add(Severity.Error, "pin-reused", $"{group.Key} is assigned twice ({string.Join(", ", group.Select(g => g.Function))})", "Give each function its own pin.");
            foreach (var pin in d.Pins)
            {
                var bp = board.Pin(pin.Pin);
                if (bp is null) { Add(Severity.Error, "pin-missing", $"{board.Name} has no pin {pin.Pin} ({pin.Function})", "Choose a pin from the board's pinout."); continue; }
                var mode = pin.Mode.ToLowerInvariant();
                if (bp.Has(PinCap.InputOnly) && mode is "output" or "pwm" or "servo" or "dac")
                    Add(Severity.Error, "input-only-pin", $"{bp.Name} is input-only but is used as {mode} ({pin.Function})", "Move this function to an output-capable pin.");
                if (bp.Has(PinCap.InputOnly) && board.Key == "esp32" && mode == "input_pullup")
                    Add(Severity.Error, "no-internal-pullup", $"{bp.Name} has no internal pull-up ({pin.Function})", "Add an external 10 kΩ pull-up or use another pin.");
                if (mode is "pwm" or "servo" && !bp.Has(PinCap.Pwm))
                    Add(Severity.Error, "no-pwm", $"{bp.Name} cannot do PWM ({pin.Function})", $"Use a PWM pin: {string.Join(", ", board.Pins.Where(p => p.Has(PinCap.Pwm)).Take(8).Select(p => p.Name))}.");
                if (mode == "adc" && !bp.Has(PinCap.Adc))
                    Add(Severity.Error, "no-adc", $"{bp.Name} is not an analog input ({pin.Function})", $"Use an ADC pin: {string.Join(", ", board.Pins.Where(p => p.Has(PinCap.Adc)).Take(8).Select(p => p.Name))}.");
                if (mode == "dac" && !bp.Has(PinCap.Dac))
                    Add(Severity.Error, "no-dac", $"{bp.Name} has no DAC ({pin.Function})", "Use a DAC pin or PWM + RC filter.");
                if (mode == "interrupt" && !bp.Has(PinCap.Interrupt))
                    Add(Severity.Error, "no-interrupt", $"{bp.Name} does not support external interrupts ({pin.Function})", board.Key is "uno" or "nano" ? "On the Uno/Nano use D2 or D3 (or pin-change interrupts)." : "Pick an interrupt-capable pin.");
                if (bp.Has(PinCap.Reserved)) Add(Severity.Warning, "reserved-pin", $"{bp.Name} is reserved ({bp.Note}) but used for {pin.Function}", "Use another pin unless you know the side effects.");
                if (bp.Has(PinCap.Strapping)) Add(Severity.Warning, "strapping-pin", $"{bp.Name} is a boot strapping pin ({bp.Note}); used for {pin.Function}", "Avoid pull-ups/downs or loads that change its level at reset, or move it.");
                if (bp.Note?.Contains("Serial", StringComparison.Ordinal) == true && board.Key is "uno" or "nano" or "mega" && bp.Number <= 1)
                    Add(Severity.Warning, "serial-pin", $"{bp.Name} is shared with USB serial ({pin.Function})", "Uploads and Serial.print will interfere. Use SoftwareSerial on other pins, or disconnect while uploading.");
                if (wifi && board.Key == "esp32" && bp.Note?.Contains("ADC2") == true && mode == "adc")
                    Add(Severity.Error, "adc2-wifi", $"{bp.Name} is on ADC2, which does not work while Wi-Fi is on ({pin.Function})", "Use an ADC1 pin (GPIO32–39).");
                if (pin.Net is { } nn && d.Net(nn) is { } net && !net.Nodes.Any(x => x.Equals($"{ctrl.Ref}.{bp.Name}", StringComparison.OrdinalIgnoreCase)))
                    Add(Severity.Warning, "pin-map-mismatch", $"The pin map says {bp.Name} is on {nn}, but the netlist does not connect it", "Re-assign the pin so the netlist and the pin map agree.");
            }
            // Signals wired to the controller but missing from the pin map.
            foreach (var net in d.Nets.Where(n => !IsPowerNet(n) && !HwDesign.IsGround(n.Name)))
                foreach (var node in net.Nodes.Where(x => HwNode.RefOf(x).Equals(ctrl.Ref, StringComparison.OrdinalIgnoreCase)))
                    if (d.Pins.All(p => !p.Pin.Equals(board.Pin(HwNode.PinOf(node))?.Name ?? HwNode.PinOf(node), StringComparison.OrdinalIgnoreCase)))
                        Add(Severity.Warning, "pin-not-mapped", $"{node} is wired to {net.Name} but not in the pin map", "Assign the pin (assign_pin) so firmware and diagrams know what it does.", ctrl.Ref);
        }

        // ---- logic levels ----
        if (board is not null && ctrl is not null)
            foreach (var net in d.Nets.Where(n => !IsPowerNet(n) && !HwDesign.IsGround(n.Name)))
            {
                var ctrlNodes = net.Nodes.Where(x => HwNode.RefOf(x).Equals(ctrl.Ref, StringComparison.OrdinalIgnoreCase)).ToList();
                if (ctrlNodes.Count == 0) continue;
                var hasResistor = net.Nodes.Any(x => d.Part(HwNode.RefOf(x))?.Info?.Key is "resistor" or "level-shifter");
                foreach (var node in net.Nodes.Except(ctrlNodes))
                {
                    var part = d.Part(HwNode.RefOf(node));
                    var info = part?.Info;
                    if (info is null) continue;
                    // OutputV 0 = the output swings to the part's own supply (e.g. TCRT5000 module on 5 V).
                    var supplyV = d.NetsOf(part!.Ref).Where(n => n.Nodes.Any(x => HwNode.RefOf(x) == part.Ref && PowerPin().IsMatch(HwNode.PinOf(x)))).Select(NetV).FirstOrDefault(v => v is not null);
                    var drives5V = info.OutputV == 5 || (info.OutputV == 0 && supplyV >= 4.5) || (info.OutputV is null && info.LogicV == 5 && info.Category is "sensor" or "communication");
                    foreach (var cn in ctrlNodes)
                    {
                        var bp = board.Pin(HwNode.PinOf(cn));
                        var tolerant = bp?.Has(PinCap.FiveVTolerant) == true || board.LogicV >= 5;
                        // A line the controller itself drives (TRIG, IN1…) carries the controller's level, not the part's.
                        var ctrlDrives = d.Pins.Any(p => p.Pin.Equals(bp?.Name ?? HwNode.PinOf(cn), StringComparison.OrdinalIgnoreCase) && p.Mode is "output" or "pwm" or "servo" or "dac");
                        if (drives5V && !tolerant && !hasResistor && !ctrlDrives)
                            Add(Severity.Error, "logic-level", $"{node} ({info.Name}) outputs 5 V into {cn}, but {board.Name} pins are 3.3 V and not 5 V tolerant",
                                "Add a divider (e.g. 1 kΩ in series, 2 kΩ to GND) or a level shifter.", part!.Ref, ctrl.Ref);
                    }
                    if (board.LogicV >= 5 && info.LogicV is < 4 && !info.FiveVTolerant && !hasResistor && info.Category is not ("controller" or "power" or "passive"))
                    {
                        var partOutput = PartOutputPin().IsMatch(HwNode.PinOf(node));
                        var drivenByCtrl = !partOutput && d.Pins.Any(p => p.Net?.Equals(net.Name, StringComparison.OrdinalIgnoreCase) == true && p.Mode is "output" or "pwm" or "uart" or "spi" or "servo");
                        if (drivenByCtrl)
                            Add(Severity.Error, "logic-level-in", $"{board.Name} drives 5 V into {node} ({info.Name}), a 3.3 V input that is not 5 V tolerant",
                                "Add a divider (1 kΩ series, 2 kΩ to GND) or a level shifter on this line.", part!.Ref, ctrl.Ref);
                    }
                    if (board.LogicV < 5 && info.LogicV == 5 && !info.FiveVTolerant && info.Key is "relay-module")
                        Add(Severity.Warning, "logic-level-high", $"{part!.Ref} ({info.Name}) expects 5 V logic; a 3.3 V output may not switch an active-LOW input fully off",
                            "Use a 3.3 V-compatible relay module, a transistor, or a level shifter.", part.Ref);
                }
            }

        // ---- supplies to parts ----
        foreach (var p in d.Parts)
        {
            var info = p.Info;
            if (info?.MaxSupplyV is not { } max) continue;
            foreach (var net in d.NetsOf(p.Ref).Where(IsPowerNet))
                if (NetV(net) is { } v && v > max && net.Nodes.Any(x => HwNode.RefOf(x) == p.Ref && PowerPin().IsMatch(HwNode.PinOf(x))))
                    Add(Severity.Error, "over-voltage", $"{p.Ref} ({info.Name}) is powered from {net.Name} = {v} V but accepts at most {max} V", "Power it from 3.3 V (with a bulk capacitor at the module).", p.Ref);
        }

        // ---- inductive loads: flyback, GPIO, controller rails ----
        foreach (var p in d.Parts.Where(p => p.Info is { Inductive: true }))
        {
            var info = p.Info!;
            var nets = d.NetsOf(p.Ref).ToList();
            var powerNodes = nets.SelectMany(n => n.Nodes.Where(x => HwNode.RefOf(x) == p.Ref).Select(x => (Net: n, Pin: HwNode.PinOf(x))))
                .Where(x => !SignalPin().IsMatch(x.Pin)).ToList();
            foreach (var (net, pin) in powerNodes)
            {
                if (ctrl is not null && net.Nodes.Any(x => HwNode.RefOf(x) == ctrl.Ref && !CtrlPowerNode(x)) && !HwDesign.IsGround(net.Name))
                    Add(Severity.Error, "load-on-gpio", $"{p.Ref} ({info.Name}) pin {pin} is wired straight to a controller I/O pin ({net.Name})",
                        "Drive motors, coils and buzzers through a driver, transistor or MOSFET — a GPIO gives only ~20 mA.", p.Ref);
                if (!HwDesign.IsGround(net.Name) && net.Nodes.Any(CtrlPowerNode) && info.Category == "actuator" && info.PeakmA >= 300)
                    Add(Severity.Error, "motor-on-logic-rail", $"{p.Ref} ({info.Name}) is powered from the controller's {net.Name} pin (peak {info.PeakmA:0} mA)",
                        "Use a separate supply (battery or buck converter) for motors and servos, with the grounds joined — otherwise expect brown-out resets.", p.Ref);
            }
            if (info.Flyback || info.Category == "actuator" && info.Key is "sg90" or "mg996r") continue; // modules with diodes; servos have their own driver
            var switched = nets.Any(n => n.Nodes.Any(x => d.Part(HwNode.RefOf(x))?.Info?.Category == "transistor"));
            var drivenByModule = nets.Any(n => n.Nodes.Any(x => d.Part(HwNode.RefOf(x))?.Info is { Category: "motor-driver", Flyback: true }));
            if (switched && !drivenByModule)
            {
                var pNets = nets.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var diode = d.Parts.Any(x => x.Info?.Category == "diode" && x.Info.Key != "led" && d.NetsOf(x.Ref).Count(n => pNets.Contains(n.Name)) >= 2);
                if (!diode)
                    Add(Severity.Error, "flyback", $"{p.Ref} ({info.Name}) is switched by a transistor but has no flyback diode",
                        "Put a diode (1N4007, or 1N5819 for PWM) across the load, cathode to the + supply.", p.Ref);
            }
        }

        // ---- LEDs without resistors ----
        foreach (var led in d.Parts.Where(p => p.Info?.Key == "led"))
            foreach (var net in d.NetsOf(led.Ref))
                if (ctrl is not null && net.Nodes.Any(x => HwNode.RefOf(x) == ctrl.Ref && !CtrlPowerNode(x)) || IsPowerNet(net))
                    if (!net.Nodes.Any(x => d.Part(HwNode.RefOf(x))?.Info?.Key == "resistor") && !HwDesign.IsGround(net.Name))
                    {
                        // A cathode-side resistor sits on the LED's other net — never on GND or a supply rail.
                        var other = d.NetsOf(led.Ref).Where(n => n != net && !HwDesign.IsGround(n.Name) && !IsPowerNet(n)).SelectMany(n => n.Nodes).Any(x => d.Part(HwNode.RefOf(x))?.Info?.Key == "resistor");
                        if (!other) Add(Severity.Error, "led-resistor", $"{led.Ref} has no series resistor", "Add a resistor in series (use the led_resistor calculator, e.g. 220 Ω at 5 V).", led.Ref);
                    }

        // ---- decoupling and bulk capacitors ----
        var caps = d.Parts.Where(p => p.Info?.Key is "ceramic-capacitor" or "electrolytic-capacitor").ToList();
        bool CapAcross(HwNet supply, string kind) => caps.Any(c => (kind == "any" || c.Info!.Key == kind) && d.NetsOf(c.Ref).Any(n => n == supply) && d.NetsOf(c.Ref).Any(n => HwDesign.IsGround(n.Name)));
        foreach (var p in d.Parts.Where(p => p.Info is { NeedsDecoupling: true }))
            foreach (var supply in d.NetsOf(p.Ref).Where(n => IsPowerNet(n) && n.Nodes.Any(x => HwNode.RefOf(x) == p.Ref)))
                if (!CapAcross(supply, "any"))
                    Add(Severity.Warning, "decoupling", $"{p.Ref} ({p.DisplayName}) has no decoupling capacitor on {supply.Name}",
                        p.Info!.Key == "nrf24l01" ? "Add 10–100 µF (plus 100 nF) right at the module's VCC/GND." : "Add a 100 nF ceramic capacitor between its supply pin and GND, close to the pin.", p.Ref);
        foreach (var supply in d.Nets.Where(IsPowerNet))
        {
            // Motor supply pins of drivers (VM/VS/VMOT…) and power pins of servos/motors — not the drivers' logic VCC.
            var motors = supply.Nodes.Where(x => d.Part(HwNode.RefOf(x))?.Info is { } i &&
                    (i.Category == "motor-driver" && MotorSupplyPin().IsMatch(HwNode.PinOf(x)) || i is { Category: "actuator", PeakmA: >= 300 } && PowerPin().IsMatch(HwNode.PinOf(x))))
                .Select(x => d.Part(HwNode.RefOf(x))).Distinct().ToList();
            if (motors.Count > 0 && !CapAcross(supply, "electrolytic-capacitor"))
                Add(Severity.Warning, "bulk-capacitor", $"{supply.Name} feeds motors/servos ({string.Join(", ", motors.Select(m => m!.Ref))}) without a bulk capacitor",
                    "Add 100–470 µF electrolytic (voltage rating ≥ 1.5 × rail) across the motor supply near the driver.", motors.Select(m => m!.Ref).ToArray());
        }

        // ---- I²C ----
        var i2cNets = d.Nets.Where(n => Regex.IsMatch(n.Name, "^(i2c_)?(sda|scl)", RegexOptions.IgnoreCase)
                                        || (board is not null && ctrl is not null && n.Nodes.Any(x => HwNode.RefOf(x) == ctrl.Ref && (board.Pin(HwNode.PinOf(x)) is { } bp && (bp.Has(PinCap.Sda) || bp.Has(PinCap.Scl))) && d.Pins.Any(p => p.Mode == "i2c" && p.Pin == bp.Name)))).ToList();
        foreach (var net in i2cNets)
        {
            var devices = net.Nodes.Select(x => d.Part(HwNode.RefOf(x))).Where(p => p is not null && p != ctrl).Distinct().ToList();
            var pullup = devices.Any(p => p!.Info?.OnboardPullups == true) || devices.Any(p => p!.Info?.Key == "resistor" && d.NetsOf(p.Ref).Any(IsPowerNet))
                         || board?.Key == "rpi";
            if (!pullup && devices.Count > 0)
                Add(Severity.Warning, "i2c-pullup", $"I²C net {net.Name} has no pull-up resistor", "Add 4.7 kΩ from SDA and SCL to the logic supply (see the pull-up calculator).");
            if (Regex.IsMatch(net.Name, "sda", RegexOptions.IgnoreCase))
            {
                var fixedAddr = devices.Where(p => p!.Info is { I2c.Count: > 0 }).GroupBy(p => p!.Info!.I2c[0]).Where(g => g.Count() > 1);
                foreach (var g in fixedAddr)
                {
                    var adjustable = g.First()!.Info!.I2c.Count > 1;
                    Add(adjustable ? Severity.Warning : Severity.Error, "i2c-address", $"{g.Count()} devices at I²C address {g.Key} on {net.Name}: {string.Join(", ", g.Select(p => p!.Ref))}",
                        adjustable ? $"Set the address pin on one of them (possible: {string.Join(", ", g.First()!.Info!.I2c)})." : "Use a TCA9548A I²C multiplexer or a second bus.", g.Select(p => p!.Ref).ToArray());
                }
            }
        }

        // ---- floating inputs ----
        foreach (var sw in d.Parts.Where(p => p.Info?.Key == "pushbutton"))
            foreach (var net in d.NetsOf(sw.Ref).Where(n => !IsPowerNet(n) && !HwDesign.IsGround(n.Name)))
            {
                var pinOk = ctrl is not null && net.Nodes.Any(x => HwNode.RefOf(x) == ctrl.Ref) &&
                            d.Pins.Any(p => p.Net?.Equals(net.Name, StringComparison.OrdinalIgnoreCase) == true && p.Mode == "input_pullup");
                var resistor = net.Nodes.Any(x => d.Part(HwNode.RefOf(x))?.Info?.Key == "resistor");
                if (!pinOk && !resistor) Add(Severity.Warning, "floating-input", $"{sw.Ref} on {net.Name} leaves the input floating when released", "Use INPUT_PULLUP (button to GND) or add a 10 kΩ pull-up/pull-down.", sw.Ref);
            }

        // ---- protection and safety ----
        var batteries = d.Power.Where(p => p.Kind == "battery").ToList();
        if (batteries.Count > 0 && !d.Parts.Any(p => p.Info?.Key == "fuse"))
            Add(Severity.Warning, "no-fuse", "The battery has no fuse", "Fit a fuse (or polyfuse) right at the battery + terminal, rated below the wire's ampacity.");
        if (batteries.Count > 0 && !d.Parts.Any(p => p.Info?.Category is "diode" && p.Info.Key is "1n5819" or "1n4007" && (p.Notes ?? "").Contains("polarity", StringComparison.OrdinalIgnoreCase) || p.Props.ContainsKey("reverse-protection")))
            Add(Severity.Info, "reverse-polarity", "No reverse-polarity protection", "Use a keyed connector (XT30/XT60/JST), and/or a series Schottky diode or a P-MOSFET ideal diode.");
        if (batteries.Any(b => b.Chemistry is "lipo" or "li-ion") || d.Parts.Any(p => p.Info?.Safety is "lipo" or "lithium"))
        {
            Add(Severity.Info, "lithium-safety", "Lithium battery safety", ElectronicsSafety.Lithium);
            foreach (var b in batteries.Where(b => b.Chemistry is "lipo" or "li-ion"))
                if (!d.Parts.Any(p => p.Info?.Key == "bms") && b.Cells > 1 && b.Chemistry == "li-ion")
                    Add(Severity.Warning, "no-bms", $"{b.Name} is a {b.Cells}S Li-ion pack without a BMS", "Add a BMS rated above the motor peak current.");
        }
        if (d.Power.Any(p => p.Kind == "mains" || p.Voltage >= 50) || Mains().IsMatch(d.Description + " " + d.Notes + " " + string.Join(" ", d.Parts.Select(p => p.Notes + " " + p.Value))))
            Add(Severity.Error, "mains", "Mains or high voltage in the design", ElectronicsSafety.Mains);

        // ---- wires ----
        var budget = Budget(d, NetV);
        foreach (var net in d.Nets.Where(n => n.Awg is not null))
            if (budget.FirstOrDefault(b => b.Rail.Equals(net.Name, StringComparison.OrdinalIgnoreCase)) is { } rb)
            {
                var r = Calculators.Get("wire")!.Evaluate(new Dictionary<string, string?> { ["i"] = rb.PeakA.ToString(CultureInfo.InvariantCulture), ["length"] = "0.3", ["awg"] = net.Awg.ToString(), ["v"] = rb.Voltage.ToString(CultureInfo.InvariantCulture) });
                foreach (var w in r.Warnings.Where(w => w.Contains("overheat"))) Add(Severity.Error, "wire-gauge", $"{net.Name}: {w}", "Use thicker wire for this rail.");
            }

        // ---- power budget ----
        foreach (var r in budget)
        {
            if (r.MaxA is { } max && r.PeakA > max) Add(Severity.Error, "rail-overload", $"{r.Rail} peaks at {Eng.Format(r.PeakA, "A")} but the supply gives {Eng.Format(max, "A")}", "Use a bigger regulator/battery or move loads (motors, servos) to their own rail.");
            else if (r.MaxA is { } max2 && r.TypicalA > max2 * 0.8) Add(Severity.Warning, "rail-margin", $"{r.Rail} runs at {r.TypicalA / max2 * 100:0}% of its {Eng.Format(max2, "A")} limit", "Leave 20–30% headroom.");
            if (r.RegulatorHeatW is > 1) Add(Severity.Warning, "regulator-heat", $"The linear regulator for {r.Rail} dissipates about {r.RegulatorHeatW:0.#} W", "Use a buck converter or a heat sink (see linear_regulator and heatsink calculators).");
        }
        foreach (var reg in d.Power.Where(p => p.Kind == "regulator" && p.Linear && p.From is not null))
            if (d.Power.FirstOrDefault(p => p.Name == reg.From) is { } src && src.Voltage - reg.Voltage < 1.2)
                Add(Severity.Warning, "dropout", $"{reg.Name} ({reg.Voltage} V) from {src.Name} ({src.Voltage} V) has only {src.Voltage - reg.Voltage:0.##} V headroom", "Linear regulators need their dropout voltage (1.1–2 V); the rail will sag as the battery empties.");

        f.Add(new Finding(Severity.Info, "verify", "Verify every value against the datasheets before building", CalcResult.DatasheetNote, []));
        return new ReviewResult(f, budget);
    }

    /// <summary>FR-ED3: current per rail (typical and peak), regulator heat and battery run time.</summary>
    public static List<RailBudget> Budget(HwDesign d) => Budget(d, _ => null);

    private static List<RailBudget> Budget(HwDesign d, Func<HwNet, double?> netV)
    {
        var rails = d.Power.Select(p => p.Name).ToList();
        var loads = new Dictionary<string, List<(string, string, double, double)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rails) loads[r] = [];
        foreach (var p in d.Parts)
        {
            var info = p.Info;
            var typ = (p.CurrentmA ?? info?.CurrentmA ?? 0) / 1000 * p.Qty;
            var peak = (p.PeakmA ?? info?.PeakmA ?? p.CurrentmA ?? info?.CurrentmA ?? 0) / 1000 * p.Qty;
            if (typ == 0 && peak == 0) continue;
            var rail = p.Rail ?? d.NetsOf(p.Ref).FirstOrDefault(n => loads.ContainsKey(n.Name) && n.Nodes.Any(x => HwNode.RefOf(x) == p.Ref && PowerPin().IsMatch(HwNode.PinOf(x))))?.Name;
            if (rail is not null && loads.TryGetValue(rail, out var list)) list.Add((p.Ref, p.DisplayName, typ, peak));
        }
        // Rails fed by a regulator draw from their parent (converted by power for switchers, equal current for linear).
        var result = new Dictionary<string, RailBudget>(StringComparer.OrdinalIgnoreCase);
        RailBudget Compute(HwPower rail, int depth = 0)
        {
            if (result.TryGetValue(rail.Name, out var done)) return done;
            var own = loads[rail.Name];
            double typ = own.Sum(l => l.Item3), peak = own.Sum(l => l.Item4);
            var children = new List<(string, string, double, double)>();
            if (depth < 8)
                foreach (var child in d.Power.Where(p => p.From?.Equals(rail.Name, StringComparison.OrdinalIgnoreCase) == true))
                {
                    var cb = Compute(child, depth + 1);
                    var factor = child.Linear ? 1 : child.Voltage / Math.Max(rail.Voltage, 0.1) / 0.85;
                    children.Add((child.Part ?? child.Name, $"{child.Name} rail", cb.TypicalA * factor, cb.PeakA * factor));
                    typ += cb.TypicalA * factor;
                    peak += cb.PeakA * factor;
                }
            double? hours = rail.Kind == "battery" && rail.CapacityAh is { } cap && typ > 0 ? cap * 0.8 / typ : null;
            double? heat = null;
            if (rail.Linear && rail.From is not null && d.Power.FirstOrDefault(p => p.Name == rail.From) is { } src) heat = (src.Voltage - rail.Voltage) * typ;
            var b = new RailBudget(rail.Name, rail.Voltage, typ, peak, rail.MaxCurrentA, own.Concat(children).ToList(), hours, heat);
            result[rail.Name] = b;
            return b;
        }
        foreach (var r in d.Power) Compute(r);
        return d.Power.Select(r => result[r.Name]).ToList();
    }
}
