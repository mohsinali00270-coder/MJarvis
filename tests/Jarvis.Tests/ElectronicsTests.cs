using System.Text.Json.Nodes;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Electronics;
using Xunit.Abstractions;

namespace Jarvis.Tests;

public class UnitsAndSeriesTests
{
    [Theory]
    [InlineData("4.7k", "Ω", 4700)]
    [InlineData("4k7", "Ω", 4700)]
    [InlineData("4.7 kΩ", "Ω", 4700)]
    [InlineData("100nF", "F", 100e-9)]
    [InlineData("100 µF", "F", 100e-6)]
    [InlineData("10u", "F", 10e-6)]
    [InlineData("20 mA", "A", 0.02)]
    [InlineData("2200mAh", "Ah", 2.2)]
    [InlineData("3.3", "V", 3.3)]
    [InlineData("65mm", "m", 0.065)]
    [InlineData("12 kg·cm", "N·m", 1.176798)]
    [InlineData("300 rpm", "rpm", 300)]
    [InlineData("1MHz", "Hz", 1e6)]
    [InlineData("0,5", "A", 0.5)]
    public void Parses_engineering_values(string text, string unit, double expected) =>
        Assert.Equal(expected, Eng.Parse(text, unit), 6);

    [Theory]
    [InlineData("5 V", "A")]
    [InlineData("abc", "V")]
    [InlineData("2200mAh", "Wh")]
    public void Rejects_wrong_units(string text, string unit) => Assert.False(Eng.TryParse(text, unit, out _, out _));

    [Theory]
    [InlineData(4700, "4.7 kΩ")]
    [InlineData(0.0000001, "100 nF")]
    [InlineData(0.02, "20 mA")]
    public void Formats_with_prefixes(double v, string expected) =>
        Assert.Equal(expected, Eng.Format(v, expected.Split(' ')[1][^1..] == "Ω" ? "Ω" : expected.EndsWith('F') ? "F" : "A"));

    [Theory]
    [InlineData(4600, "E12", ESeries.Pick.Nearest, 4700)]
    [InlineData(4600, "E12", ESeries.Pick.Up, 4700)]
    [InlineData(4600, "E12", ESeries.Pick.Down, 3900)]
    [InlineData(150, "E12", ESeries.Pick.Up, 150)]
    [InlineData(10_200, "E96", ESeries.Pick.Nearest, 10_200)]
    [InlineData(1.04, "E24", ESeries.Pick.Nearest, 1.0)]
    [InlineData(9.9, "E24", ESeries.Pick.Up, 10)]
    public void Standard_values(double v, string series, ESeries.Pick pick, double expected) => Assert.Equal(expected, ESeries.Standard(v, series, pick), 6);
}

public class CalculatorTests(ITestOutputHelper output)
{
    private static CalcResult Run(string id, params (string, string)[] inputs) =>
        Calculators.Get(id)!.Evaluate(inputs.ToDictionary(i => i.Item1, i => (string?)i.Item2));

    [Fact]
    public void Every_calculator_has_unique_id_and_runs_on_its_required_inputs_or_asks()
    {
        Assert.Equal(Calculators.All.Count, Calculators.All.Select(c => c.Id).Distinct().Count());
        foreach (var c in Calculators.All)
        {
            var empty = c.Evaluate(new Dictionary<string, string?>());
            Assert.True(empty.Missing.Count > 0 || empty.Errors.Count > 0 || empty.Ok, c.Id);
            Assert.DoesNotContain("Working", empty.Ok ? "" : empty.ToMarkdown());
        }
    }

    [Fact]
    public void Led_resistor_rounds_up_and_shows_working()
    {
        var r = Run("led_resistor", ("vs", "5V"), ("vf", "2V"), ("if", "20mA"));
        Assert.True(r.Ok);
        Assert.Equal(150, r["r"]);
        Assert.Equal(0.02, r["i"]!.Value, 6);
        var md = r.ToMarkdown();
        output.WriteLine(md);
        Assert.Contains("(Vs − n × Vf) / I", md);
        Assert.Contains("3 / 0.02", md);
        Assert.Contains("150 Ω", md);
        Assert.Contains("datasheets", md);
        // Defaults are stated as assumptions (FR-EC6).
        var withDefaults = Run("led_resistor", ("vs", "3.3"));
        Assert.Contains(withDefaults.Assumptions, a => a.StartsWith("LED forward voltage = 2 V"));
        Assert.Contains(withDefaults.Assumptions, a => a.StartsWith("LED current = 15 mA"));
        Assert.Equal(["Supply voltage (V)"], Run("led_resistor").Missing);
        Assert.Contains(Run("led_resistor", ("vs", "3.3"), ("vf", "3.2"), ("if", "20mA"), ("pinmax", "12mA")).Warnings, w => w.Contains("Less than 0.5 V"));
        Assert.False(Run("led_resistor", ("vs", "3V"), ("vf", "3.2V")).Ok);
    }

    [Fact]
    public void Ohms_law_needs_two_values_and_solves_any_pair()
    {
        Assert.NotEmpty(Run("ohms_law", ("v", "12")).Missing);
        var r = Run("ohms_law", ("p", "2W"), ("r", "8"));
        Assert.Equal(4, r["v"]!.Value, 6);
        Assert.Equal(0.5, r["i"]!.Value, 6);
    }

    [Fact]
    public void Divider_design_picks_standard_values_and_warns_on_error()
    {
        var r = Run("voltage_divider", ("vin", "8.4"), ("r2", "4.7k"), ("vout", "2.7"));
        Assert.Equal(10_000, r["r1"]);
        Assert.Equal(2.686, r["vout"]!.Value, 3);
        var loaded = Run("voltage_divider", ("vin", "5"), ("r1", "10k"), ("r2", "10k"), ("rload", "10k"));
        Assert.Equal(1.667, loaded["vout"]!.Value, 3);
    }

    [Fact]
    public void Colour_and_capacitor_codes_round_trip()
    {
        var decode = Run("resistor_color", ("bands", "yellow violet red gold"));
        Assert.Equal(4700, decode["r"]);
        Assert.Equal(5, decode["tol"]);
        var encode = Run("resistor_color", ("value", "4.7k"));
        Assert.Contains("yellow violet red gold", encode.ToMarkdown());
        Assert.Contains("yellow violet black brown gold", encode.ToMarkdown());
        Assert.Equal(1e-7, Run("capacitor_code", ("code", "104"))["c"]!.Value, 12);
        Assert.Equal(4.7e-12, Run("capacitor_code", ("code", "4R7"))["c"]!.Value, 15);
        Assert.Contains("**473**", Run("capacitor_code", ("value", "47nF")).ToMarkdown());
        Assert.False(Run("resistor_color", ("bands", "yellow pink red")).Ok);
    }

    [Fact]
    public void Timing_power_and_wiring_formulas()
    {
        var a = Run("timer555_astable", ("r1", "1k"), ("r2", "10k"), ("c", "10uF"));
        Assert.Equal(6.857, a["f"]!.Value, 2);
        Assert.Equal(52.38, a["duty"]!.Value, 1);
        var rc = Run("rc_filter", ("r", "1k"), ("c", "100nF"));
        Assert.Equal(1591.5, rc["fc"]!.Value, 0);
        var reg = Run("linear_regulator", ("vin", "12"), ("vout", "5"), ("iload", "0.5"), ("rth", "50"));
        Assert.Equal(3.56, reg["p"]!.Value, 2);
        Assert.Contains(reg.Warnings, w => w.Contains("shut down"));
        var bat = Run("battery_runtime", ("capacity", "2200mAh"), ("i", "1.1A"), ("peak", "40A"), ("maxc", "10"));
        Assert.Equal(1.6, bat["hours"]!.Value, 3);
        Assert.Contains(bat.Warnings, w => w.Contains("Peak current needs"));
        var wire = Run("wire", ("i", "10A"), ("length", "1m"), ("awg", "22"), ("v", "12"));
        Assert.Contains(wire.Warnings, w => w.Contains("overheat"));
        Assert.True(wire["suggest"] <= 16);
        var trace = Run("trace_width", ("i", "1A"));
        Assert.InRange(trace["mm"]!.Value, 0.25, 0.35);
        var baud = Run("baud_error", ("clock", "16MHz"), ("baud", "115200"));
        Assert.Contains(baud.Warnings, w => w.Contains("error is too high"));
        var i2c = Run("pullup", ("vdd", "3.3"), ("use", "i2c"), ("mode", "fast"));
        Assert.InRange(i2c["r"]!.Value, i2c["rmin"]!.Value, i2c["rmax"]!.Value);
    }

    [Fact]
    public void Robotics_formulas_and_pass_fail()
    {
        var t = Run("drive_torque", ("mass", "1.5kg"), ("diameter", "65mm"), ("slope", "10"), ("motortorque", "0.05"));
        var needed = t["torque"]!.Value;
        output.WriteLine(t.ToMarkdown());
        // F = 1.5×9.80665×(0.02×cos10° + sin10°) + 1.5×0.5 = 3.594 N; T = 3.594 × 0.0325 / (2 × 0.8) × 1.5 = 0.1095 N·m
        Assert.Equal(0.1095, needed, 4);
        Assert.Contains(t.Warnings, w => w.Contains("short of"));
        Assert.Equal("FAIL", t.Outputs.Single(o => o.Name == "margin").Standard);
        Assert.Equal(0.0, Run("wheel_speed", ("diameter", "65mm"), ("rpm", "300"))["speed"]!.Value - 1.0210, 3);
        Assert.Equal(400, Run("stepper", ("lead", "8mm"))["spm"]!.Value, 6); // 200 × 16 / 8 mm
        Assert.Equal(80, Run("stepper", ("teeth", "20"), ("pitch", "2mm"))["spm"]!.Value, 6);
        var servo = Run("servo_torque", ("load", "0.1kg"), ("length", "15cm"), ("rating", "9.4kg·cm"));
        Assert.Equal("PASS", servo.Outputs.Single(o => o.Name == "margin").Standard);
        var pid = Run("pid_zn", ("ku", "20"), ("tu", "0.5s"));
        Assert.Equal(12, pid["kp"]!.Value, 6);
        Assert.Equal(48, pid["ki"]!.Value, 6);
        Assert.Equal(0.75, pid["kd"]!.Value, 6);
    }

    [Fact]
    public void Kirchhoff_solver_balances_energy()
    {
        var r = Run("circuit_solve", ("netlist", "V1 in 0 9\nR1 in mid 1k\nR2 mid 0 2k\nR3 mid 0 2k\nI1 0 mid 1m"));
        Assert.True(r.Ok, string.Join(";", r.Errors));
        // mid: (9 − V)/1k + 1m = V/1k  → V = 5 V
        Assert.Equal(5, r["v_mid"]!.Value, 6);
        Assert.Equal(0.004, r["i_r1"]!.Value, 9);
        Assert.Contains(r.Steps, s => s.Result == "balanced");
        Assert.Contains("floating", Run("circuit_solve", ("netlist", "V1 a 0 5\nR1 b c 1k")).Errors.Single());
    }
}

public class ComponentLibraryTests
{
    [Fact]
    public void Kb_loads_and_finds_parts_by_alias_and_words()
    {
        Assert.True(ComponentLibrary.All.Count >= 70);
        Assert.Equal("hc-sr04", ComponentLibrary.Get("HC-SR04")!.Key);
        Assert.Equal("hc-sr04", ComponentLibrary.Search("ultrasonic sensor")[0].Key);
        Assert.Equal("esp32", ComponentLibrary.Get("ESP-WROOM-32")!.Key);
        Assert.Contains(ComponentLibrary.Search("stepper driver"), c => c.Key == "a4988");
        foreach (var c in ComponentLibrary.All.Where(c => c.Board is not null)) Assert.NotNull(Board.Get(c.Board));
        var md = ComponentLibrary.Get("lipo")!.ToMarkdown();
        Assert.Contains("balance", md);
        var cmp = ComponentLibrary.Compare([ComponentLibrary.Get("l298n")!, ComponentLibrary.Get("tb6612fng")!, ComponentLibrary.Get("drv8833")!]);
        Assert.Contains("| Logic level |", cmp);
        Assert.Contains("TB6612FNG", cmp);
    }
}

public class HardwareDesignTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("line-follower")]
    [InlineData("obstacle-avoider")]
    [InlineData("bluetooth-car")]
    [InlineData("smart-home")]
    [InlineData("robotic-arm")]
    [InlineData("self-balancing")]
    public void Templates_have_no_rule_errors_and_produce_every_export(string id)
    {
        var d = HwTemplates.Get(id)!.Build();
        var review = DesignReview.Run(d);
        output.WriteLine(review.ToMarkdown());
        Assert.True(review.Errors == 0, string.Join("\n", review.Findings.Where(f => f.Severity == Severity.Error).Select(f => f.Message)));
        Assert.DoesNotContain(review.Findings, f => f.Rule is "pin-not-mapped" or "pin-map-mismatch" or "no-common-ground");
        Assert.NotEmpty(HwExports.Bom(d));
        Assert.NotEmpty(HwExports.Wiring(d));
        Assert.StartsWith("<svg", HwExports.SchematicSvg(d));
        Assert.StartsWith("<svg", HwExports.PinoutSvg(d));
        Assert.StartsWith("flowchart LR", HwExports.BlockDiagramMermaid(d));
        Assert.Contains("(export (version \"E\")", HwExports.KicadNetlist(d));
        Assert.Contains("\"parts\"", HwExports.WokwiDiagram(d).Json);
        Assert.Contains("SELFTEST DONE", Firmware.SelfTest(d));
        Assert.Contains("constexpr uint8_t", Firmware.PinsHeader(d));
        Assert.Contains("[env:", Firmware.PlatformIoIni(d));
        Assert.Contains("motorsStop", Firmware.StarterApp(d));
        Assert.Contains("## 4. Test points", TestPlan.Markdown(d));
        Assert.Equal(d.ToJson(), HwDesign.Parse(d.ToJson()).ToJson());
    }

    [Fact]
    public void Rules_catch_the_classic_mistakes()
    {
        var d = new HwDesign { Name = "bad" };
        var ops = JsonNode.Parse("""
        [
          {"op":"add_part","part":"esp32","ref":"U1"},
          {"op":"add_part","part":"hc-sr04","ref":"U2"},
          {"op":"add_part","part":"tt-motor","ref":"M1"},
          {"op":"add_part","part":"2n2222","ref":"Q1"},
          {"op":"add_part","part":"led","ref":"D1"},
          {"op":"add_part","part":"mpu6050","ref":"U3"},
          {"op":"add_part","part":"mpu6050","ref":"U4"},
          {"op":"add_part","part":"sg90","ref":"M2"},
          {"op":"add_part","part":"nrf24l01","ref":"U5"},
          {"op":"add_part","part":"pushbutton","ref":"SW1"},
          {"op":"set_power","name":"VBAT","voltage":7.4,"kind":"battery","chemistry":"lipo","cells":2,"capacityAh":1},
          {"op":"connect","net":"GND","nodes":["U1.GND","U2.GND","Q1.E","D1.K","U3.GND","U4.GND","M2.GND"]},
          {"op":"connect","net":"5V","nodes":["U1.VIN","U2.VCC","M2.VCC","U5.VCC"]},
          {"op":"assign_pin","pin":"GPIO5","function":"Echo","mode":"input","net":"ECHO"},
          {"op":"connect","net":"ECHO","nodes":["U2.ECHO"]},
          {"op":"assign_pin","pin":"GPIO34","function":"Trigger","mode":"output","net":"TRIG"},
          {"op":"connect","net":"TRIG","nodes":["U2.TRIG"]},
          {"op":"connect","net":"MOT_LOW","nodes":["M1.-","Q1.C"]},
          {"op":"connect","net":"VBAT","nodes":["M1.+"]},
          {"op":"assign_pin","pin":"GPIO18","function":"LED","mode":"output","net":"LED"},
          {"op":"connect","net":"LED","nodes":["D1.A"]},
          {"op":"assign_pin","pin":"GPIO21","function":"SDA","mode":"i2c","net":"SDA"},
          {"op":"connect","net":"SDA","nodes":["U3.SDA","U4.SDA"]},
          {"op":"assign_pin","pin":"GPIO35","function":"Battery","mode":"adc","net":"BAT"},
          {"op":"assign_pin","pin":"GPIO23","function":"Button","mode":"input","net":"BTN"},
          {"op":"connect","net":"BTN","nodes":["SW1.1"]},
          {"op":"assign_pin","pin":"GPIO12","function":"Servo","mode":"servo","net":"SERVO"},
          {"op":"connect","net":"SERVO","nodes":["M2.SIG"]}
        ]
        """)!.AsArray();
        var (bad, summary) = HwEdits.Apply(d, ops);
        Assert.Equal("esp32", bad.Board);
        Assert.Equal(28, summary.Count);
        var review = DesignReview.Run(bad);
        output.WriteLine(review.ToMarkdown());
        var rules = review.Findings.Select(f => f.Rule).ToHashSet();
        foreach (var expected in new[] { "logic-level", "input-only-pin", "flyback", "led-resistor", "i2c-address", "motor-on-logic-rail", "over-voltage", "floating-input", "strapping-pin", "no-fuse", "lithium-safety", "no-common-ground" })
            Assert.Contains(expected, rules);
        Assert.Contains(review.Findings, f => f.Rule == "i2c-address" && f.Severity == Severity.Warning); // MPU6050 address is selectable
    }

    [Fact]
    public void Edits_keep_netlist_and_pin_map_in_sync_and_diff_shows_changes()
    {
        var before = HwTemplates.Get("line-follower")!.Build();
        var ops = JsonNode.Parse("""
        [
          {"op":"add_part","part":"electrolytic-capacitor","value":"100uF 16V","connect":{"+":"VBAT","-":"GND"}},
          {"op":"update_part","ref":"R2","set":{"value":"3.3k"}},
          {"op":"unassign_pin","pin":"GPIO35"},
          {"op":"assign_pin","pin":"GPIO39","function":"Right line sensor","mode":"input","net":"SENSE_R","part":"U5"}
        ]
        """)!.AsArray();
        var (after, summary) = HwEdits.Apply(before, ops);
        Assert.Equal("Added C3 (Electrolytic capacitor 100uF 16V): +→VBAT, -→GND", summary[0]);
        Assert.Contains("C3.+", after.Net("VBAT")!.Nodes);
        Assert.DoesNotContain(after.Nets.SelectMany(n => n.Nodes), n => n == "U1.GPIO35");
        Assert.Contains("U1.GPIO39", after.Net("SENSE_R")!.Nodes);
        var diff = HwEdits.Diff(before, after);
        output.WriteLine(diff);
        Assert.Contains("+ part C3", diff);
        Assert.Contains("~ part R2: value 4.7k → 3.3k", diff);
        Assert.Contains("− pin GPIO35", diff);
        Assert.Contains("+ pin GPIO39", diff);
        Assert.Equal(0, DesignReview.Run(after).Errors);
        // Invalid edits are refused with a reason; the original design is untouched.
        Assert.Throws<ToolException>(() => HwEdits.Apply(before, JsonNode.Parse("""[{"op":"assign_pin","pin":"GPIO25","function":"x"}]""")!.AsArray()));
        Assert.Throws<ToolException>(() => HwEdits.Apply(before, JsonNode.Parse("""[{"op":"connect","net":"X","nodes":["Z9.1"]}]""")!.AsArray()));
        Assert.Throws<ToolException>(() => HwEdits.Apply(before, JsonNode.Parse("""[{"op":"assign_pin","pin":"GPIO99","function":"x"}]""")!.AsArray()));
        Assert.DoesNotContain(before.Parts, p => p.Ref == "C3");
    }

    [Fact]
    public void Power_budget_and_divider_test_points_come_from_the_design()
    {
        var d = HwTemplates.Get("line-follower")!.Build();
        var budget = DesignReview.Budget(d);
        var vbat = budget.Single(b => b.Rail == "VBAT");
        Assert.NotNull(vbat.RunTimeHours);
        Assert.True(vbat.PeakA > 2, $"peak {vbat.PeakA}"); // two N20 stall currents dominate
        var tp = TestPlan.Points(d);
        var divider = tp.Single(t => t.Where.Contains("VBAT_SENSE"));
        Assert.Equal(7.4 * 4.7 / 14.7, divider.Nominal!.Value, 3);
        var bat = Firmware.BatteryMonitor(d)!;
        Assert.Equal(14.7 / 4.7, bat.Ratio, 3);
        Assert.Contains("BATTERY_DIVIDER = 3.1277f", Firmware.PinsHeader(d));
        var plan = TestPlan.Markdown(d);
        Assert.Contains("current limit", plan);
        Assert.Contains("Lithium batteries", plan);
    }

    [Fact]
    public void Firmware_uses_the_pin_map_and_driver_roles()
    {
        var d = HwTemplates.Get("line-follower")!.Build();
        var pins = Firmware.PinsHeader(d);
        Assert.Contains("constexpr uint8_t PIN_LEFT_MOTOR_PWM = 25;", pins);
        var self = Firmware.SelfTest(d);
        output.WriteLine(self);
        Assert.Contains("digitalWrite(PIN_LEFT_MOTOR_IN1, speed > 0); digitalWrite(PIN_LEFT_MOTOR_IN2, speed < 0); analogWrite(PIN_LEFT_MOTOR_PWM, abs(speed)); digitalWrite(PIN_MOTOR_DRIVER_STANDBY, HIGH);", self);
        Assert.Contains("analogReadMilliVolts(PIN_BATTERY_VOLTAGE)", self);
        var uno = HwTemplates.Get("obstacle-avoider")!.Build();
        var unoSelf = Firmware.SelfTest(uno);
        Assert.Contains("pulseIn(PIN_ULTRASONIC_ECHO, HIGH, 30000UL)", unoSelf);
        Assert.Contains("#include <Servo.h>", unoSelf);
        Assert.Contains("arduino-libraries/Servo", Firmware.PlatformIoIni(uno));
        var (lines, done) = Firmware.ParseResults("SELFTEST START\nTEST blink MANUAL the LED blinked\nTEST i2c_u4 FAIL no answer\nnoise\nTEST battery PASS 7.91 V\nSELFTEST DONE passed=1 failed=1 manual=1\n");
        Assert.True(done);
        Assert.Equal(["blink MANUAL", "i2c_u4 FAIL", "battery PASS"], lines.Select(l => $"{l.Name} {l.Status}"));
        Assert.Equal("RAM 15.2% (48.7 KB of 320 KB) · Flash 20.1% (258.8 KB of 1280 KB)",
            Firmware.UsageSummary("RAM:   [==        ]  15.2% (used 49876 bytes from 327680 bytes)\nFlash: [==        ]  20.1% (used 265001 bytes from 1310720 bytes)"));
    }

    [Fact]
    public void Exports_map_pins_for_kicad_spice_and_wokwi()
    {
        var d = HwTemplates.Get("smart-home")!.Build();
        var kicad = HwExports.KicadNetlist(d);
        Assert.Contains("(comp (ref \"R2\") (value \"220\")", kicad);
        Assert.Contains("(node (ref \"D1\") (pin \"2\"))", kicad); // LED anode = pad 2
        var (spice, skipped) = HwExports.SpiceNetlist(d);
        Assert.Contains("RR1 3V3 DHT_DATA 10000", spice);
        Assert.Contains(skipped, s => s.StartsWith("U1"));
        var (wokwi, wskip) = HwExports.WokwiDiagram(d);
        Assert.Contains("wokwi-esp32-devkit-v1", wokwi);
        Assert.Contains("\"esp32-devkit-v1:D18\"", wokwi);
        Assert.Contains("\"d1:A\"", wokwi);
        var bom = HwExports.BomRows(d);
        Assert.Equal("Estimated total", bom[^1][1]);
        var wiring = HwExports.Wiring(d);
        Assert.Contains(wiring, w => w.Net == "GND" && w.Colour == "black");
    }
}
