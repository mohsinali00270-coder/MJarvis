using System.Globalization;
using System.Text;

namespace Jarvis.Infrastructure.Electronics;

public sealed record TestPoint(string Id, string Where, string Instrument, string Expected, double? Nominal, double? Min, double? Max, string Unit, string? Note = null);

/// <summary>
/// FR-ET1/ET2/ESF4: a test plan generated from the design — inspection, power-off checks, current-limited first power-on,
/// a test-point table with expected values and ranges, module tests (with the self-test firmware) and a system test.
/// </summary>
public static class TestPlan
{
    public static List<TestPoint> Points(HwDesign d)
    {
        var points = new List<TestPoint>();
        var budget = DesignReview.Budget(d);
        var n = 1;
        foreach (var r in d.Power)
        {
            var (min, max) = r.Kind == "battery" ? BatteryRange(r) : (r.Voltage * 0.95, r.Voltage * 1.05);
            points.Add(new TestPoint($"TP{n++}", $"{r.Name} to GND", "multimeter (DC V)", $"{r.Voltage:0.##} V", r.Voltage, min, max, "V",
                r.Kind == "battery" ? "depends on charge" : "±5%"));
        }
        foreach (var (net, v) in DividerVoltages(d))
            points.Add(new TestPoint($"TP{n++}", $"net {net} to GND", "multimeter (DC V)", $"{v:0.###} V", v, v * 0.95, v * 1.05, "V", "resistor divider (±5% resistor tolerance)"));
        var total = budget.Where(b => d.Power.FirstOrDefault(p => p.Name == b.Rail)?.Kind is "battery" or "bench" or "usb").Sum(b => b.TypicalA);
        if (total > 0)
            points.Add(new TestPoint($"TP{n++}", "supply current, motors idle", "bench supply / multimeter (DC A) in series", $"≈ {Eng.Format(total, "A")}", total, 0, total * 1.5, "A",
                "much more than this at power-on = short or reversed part: switch off"));
        var board = d.BoardInfo;
        if (board is not null)
            foreach (var pin in d.Pins.Where(p => p.Mode == "pwm"))
                points.Add(new TestPoint($"TP{n++}", $"{pin.Pin} ({pin.Function})", "oscilloscope or logic analyzer", "PWM square wave, 0 V / " + board.LogicV + " V", null, null, null, "",
                    "duty cycle follows the commanded speed"));
        if (d.Pins.Any(p => p.Mode == "i2c"))
            points.Add(new TestPoint($"TP{n++}", "SDA and SCL at idle", "multimeter (DC V)", $"≈ {board?.LogicV ?? 3.3} V (pulled up)", board?.LogicV, (board?.LogicV ?? 3.3) * 0.9, (board?.LogicV ?? 3.3) * 1.05, "V",
                "0 V = missing pull-up or a shorted line"));
        return points;
    }

    private static (double, double) BatteryRange(HwPower r) => r.Chemistry switch
    {
        "lipo" or "li-ion" when r.Cells is { } c => (c * 3.3, c * 4.2),
        "nimh" when r.Cells is { } c => (c * 1.0, c * 1.45),
        "alkaline" when r.Cells is { } c => (c * 1.0, c * 1.6),
        _ => (r.Voltage * 0.8, r.Voltage * 1.15),
    };

    /// <summary>Expected voltages of nets formed only by resistors between rails (dividers), solved with Kirchhoff's laws.</summary>
    public static List<(string Net, double Volts)> DividerVoltages(HwDesign d)
    {
        var ctrl = d.Controller?.Ref;
        bool Passive(HwNet net) => net.Nodes.All(x =>
        {
            var r = HwNode.RefOf(x);
            if (d.Part(r)?.Info?.Key == "resistor") return true;
            return r == ctrl && d.Pins.Any(p => p.Net == net.Name && p.Mode is "adc" or "input");
        });
        var railV = d.Power.ToDictionary(p => p.Name, p => p.Voltage, StringComparer.OrdinalIgnoreCase);
        var elements = new List<CircuitSolver.Element>();
        foreach (var res in d.Parts.Where(p => p.Info?.Key == "resistor"))
        {
            var nets = d.NetsOf(res.Ref).ToList();
            if (nets.Count != 2 || res.Value is null || !Eng.TryParse(res.Value.Split(' ')[0], "Ω", out var ohms, out _)) continue;
            if (!nets.All(n => HwDesign.IsGround(n.Name) || railV.ContainsKey(n.Name) || Passive(n))) continue;
            elements.Add(new CircuitSolver.Element(res.Ref, 'R', Node(nets[0].Name), Node(nets[1].Name), ohms));
        }
        if (elements.Count == 0) return [];
        foreach (var rail in railV.Where(r => elements.Any(e => e.A == Node(r.Key) || e.B == Node(r.Key))))
            elements.Add(new CircuitSolver.Element("V_" + rail.Key, 'V', Node(rail.Key), "0", rail.Value));
        try
        {
            var s = CircuitSolver.Solve(elements);
            return s.NodeVoltages.Where(kv => !railV.Keys.Any(r => Node(r) == kv.Key))
                .Select(kv => (d.Nets.First(n => Node(n.Name) == kv.Key).Name, kv.Value)).ToList();
        }
        catch (ArgumentException) { return []; } // a resistor left floating: no expected value
    }

    private static string Node(string net) => HwDesign.IsGround(net) ? "0" : net.ToLowerInvariant();

    public static string Markdown(HwDesign d)
    {
        var sb = new StringBuilder($"# Test plan: {d.Name}\n\n⚠ {ElectronicsSafety.FirstPower}\n");
        if (d.Power.Any(p => p.Chemistry is "lipo" or "li-ion")) sb.AppendLine($"\n⚠ {ElectronicsSafety.Lithium}");
        sb.AppendLine("\n## 1. Visual inspection (power OFF)");
        foreach (var item in Inspection(d)) sb.AppendLine($"- [ ] {item}");
        sb.AppendLine("\n## 2. Continuity and short checks (power OFF, battery disconnected)");
        foreach (var r in d.Power) sb.AppendLine($"- [ ] Resistance {r.Name} → GND: must NOT be ~0 Ω (a beep means a short). It may rise slowly as capacitors charge.");
        sb.AppendLine("- [ ] Every GND point to the controller GND: ~0 Ω (common ground).");
        foreach (var w in HwExports.Wiring(d).Where(w => !HwDesign.IsGround(w.Net)).Take(40)) sb.AppendLine($"- [ ] Continuity {w.From} ↔ {w.To} ({w.Net})");
        sb.AppendLine("\n## 3. First power-on (current-limited)");
        var limit = DesignReview.Budget(d).Where(b => d.Power.FirstOrDefault(p => p.Name == b.Rail)?.Kind is "battery" or "bench" or "usb").Sum(b => b.TypicalA);
        sb.AppendLine($"- [ ] Disconnect motors/servos. Set the bench supply current limit to about {Eng.Format(Math.Max(0.1, limit * 1.2), "A")}, or fit a small fuse.");
        sb.AppendLine("- [ ] Switch on and watch the current: if it jumps to the limit, switch off and check for shorts or reversed parts.");
        sb.AppendLine("- [ ] Feel for hot parts (regulators, drivers) in the first 30 seconds.");
        sb.AppendLine("\n## 4. Test points\n\n| # | Where to probe | Instrument | Expected | Acceptable range | Measured | Pass |\n|---|---|---|---|---|---|---|");
        foreach (var tp in Points(d))
            sb.AppendLine($"| {tp.Id} | {tp.Where} | {tp.Instrument} | {tp.Expected} | {(tp.Min is { } lo && tp.Max is { } hi ? $"{Num(lo)}–{Num(hi)} {tp.Unit}" : tp.Note ?? "")} | | |");
        sb.AppendLine("\n## 5. Module tests (upload the self-test firmware and open the serial monitor at 115200 baud)");
        foreach (var t in ModuleTests(d)) sb.AppendLine($"- [ ] {t}");
        sb.AppendLine("\n## 6. Full system test");
        sb.AppendLine("- [ ] Reconnect motors, wheels off the ground first. Run the main firmware at low speed.");
        sb.AppendLine("- [ ] Check the fail-safe: remove the remote/signal or press stop — motors must stop.");
        sb.AppendLine("- [ ] Run on the floor; log battery voltage and motor current during the run.");
        sb.AppendLine("\n## How to measure");
        sb.AppendLine("- **Voltage:** multimeter on V DC, black probe on GND, red probe on the point.");
        sb.AppendLine("- **Current:** move the red lead to the A/mA socket and put the meter IN SERIES with the supply. Never across a supply (that blows the meter fuse).");
        sb.AppendLine("- **Continuity/resistance:** only with the power OFF.");
        sb.AppendLine("- **PWM and buses:** oscilloscope, or a cheap logic analyzer with sigrok/PulseView (decodes I²C, SPI and UART).");
        sb.AppendLine($"\n_{CalcResult.DatasheetNote}_");
        return sb.ToString();
    }

    private static string Num(double v) => Eng.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static IEnumerable<string> Inspection(HwDesign d)
    {
        yield return "No solder bridges between neighbouring pins; no loose strands of wire.";
        if (d.Parts.Any(p => p.Info?.Key == "electrolytic-capacitor")) yield return "Electrolytic capacitors: stripe (−) on the GND side.";
        if (d.Parts.Any(p => p.Info?.Category == "diode")) yield return "Diodes and LEDs: stripe/flat side = cathode, as on the schematic.";
        if (d.Power.Any(p => p.Kind == "battery")) yield return "Battery connector polarity: red = +, black = −; measure before plugging in.";
        if (d.Parts.Any(p => p.Info?.Category is "power")) yield return "Converter modules: IN and OUT not swapped; output voltage set BEFORE connecting the load.";
        yield return "Modules plugged in the right way round (check pin 1 / labels).";
    }

    public static IEnumerable<string> ModuleTests(HwDesign d)
    {
        if (d.BoardInfo is { } b) yield return $"Controller ({b.Name}): blink test — the LED blinks and \"TEST blink PASS\" prints.";
        var i2c = d.Parts.Where(p => p.Info is { I2c.Count: > 0 }).ToList();
        if (i2c.Count > 0) yield return $"I²C scan finds: {string.Join(", ", i2c.Select(p => $"{p.Ref} at {p.Info!.I2c[0]}"))}.";
        foreach (var p in d.Parts)
        {
            switch (p.Info?.Key)
            {
                case "hc-sr04" or "vl53l0x": yield return $"{p.Ref} distance: hold a book 20 cm away, the reading is 18–22 cm."; break;
                case "tb6612fng" or "l298n" or "drv8833" or "bts7960": yield return $"{p.Ref} motor spin test: each motor turns forward then backward at 50% (wheels in the air)."; break;
                case "encoder": yield return $"{p.Ref} encoder: counts rise when the wheel turns forward and fall backward."; break;
                case "sg90" or "mg996r": yield return $"{p.Ref} servo sweep 0° → 90° → 180° without jitter or resets."; break;
                case "pushbutton": yield return $"{p.Ref} button: pressing it prints PRESSED."; break;
                case "relay-module": yield return $"{p.Ref} relay clicks on and off (no load connected)."; break;
                case "mpu6050" or "bno055": yield return $"{p.Ref} IMU: tilting the board changes the angle; flat ≈ 0°."; break;
                case "dht22" or "ds18b20": yield return $"{p.Ref} temperature reads close to room temperature."; break;
            }
        }
        foreach (var pin in d.Pins.Where(p => p.Mode == "adc" && p.Function.Contains("batt", StringComparison.OrdinalIgnoreCase)))
            yield return $"Battery voltage via {pin.Pin}: the printed voltage matches the multimeter within 2%.";
    }
}
