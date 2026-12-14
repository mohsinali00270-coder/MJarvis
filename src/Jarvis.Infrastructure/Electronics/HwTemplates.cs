namespace Jarvis.Infrastructure.Electronics;

/// <summary>FR-EP5: complete starting designs (parts, nets, pin map, power) that pass the rule checks.</summary>
public static class HwTemplates
{
    public sealed record Template(string Id, string Name, string Summary, Func<HwDesign> Build);

    public static IReadOnlyList<Template> All { get; } =
    [
        new("line-follower", "Line follower (ESP32)", "2-wheel line follower: ESP32, TB6612FNG, two N20 motors, two IR sensors, 2S LiPo with buck converter and battery monitor.", LineFollower),
        new("obstacle-avoider", "Obstacle avoider (Arduino Uno)", "Uno, L298N, two TT motors, HC-SR04 on a servo, 2S LiPo; servo on its own 5 V buck.", ObstacleAvoider),
        new("bluetooth-car", "Bluetooth car (Arduino Uno)", "Phone-controlled 2WD car: Uno, L298N, HC-05 (with RX divider), two TT motors, 2S LiPo.", BluetoothCar),
        new("smart-home", "Smart home controller (ESP32)", "Wi-Fi relay controller with DHT22, push button and status LED, powered from USB.", SmartHome),
        new("robotic-arm", "4-servo robotic arm (Arduino Uno)", "Uno driving four MG996R servos from a separate 6 V 10 A supply, with four control potentiometers.", RoboticArm),
        new("self-balancing", "Self-balancing robot (ESP32)", "ESP32, MPU6050 IMU, TB6612FNG, two N20 encoder motors, 2S LiPo with buck converter.", SelfBalancing),
    ];

    public static Template? Get(string id) => All.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private sealed class B(string name, string description)
    {
        public HwDesign D { get; } = new() { Name = name, Description = description };
        private string _ctrl = "U1";

        public B Part(string reference, string part, string? value = null, string? rail = null)
        {
            D.Parts.Add(new HwPart { Ref = reference, Part = part, Value = value, Rail = rail });
            if (ComponentLibrary.Get(part)?.Board is { } board) { D.Board = board; _ctrl = reference; }
            return this;
        }

        public B Net(string name, params string[] nodes) { foreach (var n in nodes) HwEdits.Connect(D, name, n); return this; }

        public B Pin(string pin, string function, string mode, string net, string? part = null, string? symbol = null)
        {
            var bp = D.BoardInfo!.Pin(pin) ?? throw new InvalidOperationException($"{pin} missing on {D.Board}");
            D.Pins.Add(new HwPin { Pin = bp.Name, Function = function, Mode = mode, Net = net, Part = part, Symbol = symbol ?? "PIN_" + System.Text.RegularExpressions.Regex.Replace(function.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_') });
            HwEdits.Connect(D, net, $"{_ctrl}.{bp.Name}");
            return this;
        }

        public B Power(string name, double v, string kind, string? part = null, string? from = null, double? maxA = null, double? capacityAh = null, string? chemistry = null, int? cells = null, bool linear = false)
        {
            D.Power.Add(new HwPower { Name = name, Voltage = v, Kind = kind, Part = part, From = from, MaxCurrentA = maxA, CapacityAh = capacityAh, Chemistry = chemistry, Cells = cells, Linear = linear });
            return this;
        }

        public B Need(string text) { D.Requirements.Add(text); return this; }
    }

    private static HwDesign LineFollower() => new B("Line follower", "Two-wheel line follower with an ESP32 and a TB6612FNG, powered by a 2S LiPo.")
        .Need("Follow a black line on a white floor at up to 0.5 m/s").Need("Run at least 20 minutes on one charge")
        .Part("BT1", "lipo-2s", "1000 mAh 20C").Part("F1", "fuse", "3 A").Part("U1", "esp32", rail: "5V").Part("U2", "tb6612fng", rail: "3V3")
        .Part("U3", "mp1584", "set to 5.0 V").Part("M1", "n20-motor", "6 V 300 rpm (left)", "VBAT").Part("M2", "n20-motor", "6 V 300 rpm (right)", "VBAT")
        .Part("U4", "tcrt5000", "left", "3V3").Part("U5", "tcrt5000", "right", "3V3")
        .Part("R1", "resistor", "10k").Part("R2", "resistor", "4.7k").Part("C1", "electrolytic-capacitor", "220uF 16V").Part("C2", "ceramic-capacitor", "100nF")
        .Power("VBAT", 7.4, "battery", "BT1", maxA: 20, capacityAh: 1.0, chemistry: "lipo", cells: 2)
        .Power("5V", 5, "regulator", "U3", "VBAT", maxA: 2).Power("3V3", 3.3, "regulator", "U1", "5V", maxA: 0.6, linear: true)
        .Net("BATT_RAW", "BT1.+", "F1.1").Net("VBAT", "F1.2", "U2.VM", "U3.IN+", "R1.1", "C1.+")
        .Net("5V", "U3.OUT+", "U1.VIN").Net("3V3", "U1.3V3", "U2.VCC", "U4.VCC", "U5.VCC", "C2.1")
        .Net("GND", "BT1.-", "U1.GND", "U2.GND", "U3.GND", "U4.GND", "U5.GND", "R2.2", "C1.-", "C2.2")
        .Net("MOTA_1", "U2.AO1", "M1.+").Net("MOTA_2", "U2.AO2", "M1.-").Net("MOTB_1", "U2.BO1", "M2.+").Net("MOTB_2", "U2.BO2", "M2.-")
        .Net("PWMA", "U2.PWMA").Net("AIN1", "U2.AIN1").Net("AIN2", "U2.AIN2").Net("PWMB", "U2.PWMB").Net("BIN1", "U2.BIN1").Net("BIN2", "U2.BIN2").Net("STBY", "U2.STBY")
        .Net("SENSE_L", "U4.D0").Net("SENSE_R", "U5.D0").Net("VBAT_SENSE", "R1.2", "R2.1")
        .Pin("GPIO25", "Left motor PWM", "pwm", "PWMA", "U2").Pin("GPIO26", "Left motor IN1", "output", "AIN1", "U2").Pin("GPIO27", "Left motor IN2", "output", "AIN2", "U2")
        .Pin("GPIO13", "Right motor PWM", "pwm", "PWMB", "U2").Pin("GPIO4", "Right motor IN1", "output", "BIN1", "U2").Pin("GPIO16", "Right motor IN2", "output", "BIN2", "U2")
        .Pin("GPIO17", "Motor driver standby", "output", "STBY", "U2")
        .Pin("GPIO34", "Left line sensor", "input", "SENSE_L", "U4").Pin("GPIO35", "Right line sensor", "input", "SENSE_R", "U5")
        .Pin("GPIO32", "Battery voltage", "adc", "VBAT_SENSE", "R1").D;

    private static HwDesign ObstacleAvoider() => new B("Obstacle avoider", "2WD robot that scans with an ultrasonic sensor on a servo and turns away from obstacles.")
        .Need("Stop and turn before hitting obstacles closer than 20 cm")
        .Part("BT1", "lipo-2s", "1500 mAh 20C").Part("F1", "fuse", "5 A").Part("U1", "uno", rail: "5V").Part("U2", "l298n", rail: "VBAT")
        .Part("U3", "hc-sr04", rail: "5V").Part("U4", "lm2596", "set to 5.0 V").Part("M1", "tt-motor", "left", "VBAT").Part("M2", "tt-motor", "right", "VBAT")
        .Part("M3", "sg90", "sensor scan servo", "5V_SERVO").Part("C1", "electrolytic-capacitor", "470uF 16V").Part("C2", "electrolytic-capacitor", "220uF 10V")
        .Power("VBAT", 7.4, "battery", "BT1", maxA: 30, capacityAh: 1.5, chemistry: "lipo", cells: 2)
        .Power("5V", 5, "regulator", "U1", "VBAT", maxA: 0.5, linear: true).Power("5V_SERVO", 5, "regulator", "U4", "VBAT", maxA: 2)
        .Net("BATT_RAW", "BT1.+", "F1.1").Net("VBAT", "F1.2", "U2.VS", "U1.VIN", "U4.IN+", "C1.+")
        .Net("5V", "U1.5V", "U3.VCC").Net("5V_SERVO", "U4.OUT+", "M3.VCC", "C2.+")
        .Net("GND", "BT1.-", "U1.GND", "U2.GND", "U3.GND", "U4.IN-", "M3.GND", "C1.-", "C2.-")
        .Net("OUT1", "U2.OUT1", "M1.+").Net("OUT2", "U2.OUT2", "M1.-").Net("OUT3", "U2.OUT3", "M2.+").Net("OUT4", "U2.OUT4", "M2.-")
        .Net("ENA", "U2.ENA").Net("IN1", "U2.IN1").Net("IN2", "U2.IN2").Net("ENB", "U2.ENB").Net("IN3", "U2.IN3").Net("IN4", "U2.IN4")
        .Net("TRIG", "U3.TRIG").Net("ECHO", "U3.ECHO").Net("SERVO", "M3.SIG")
        .Pin("D5", "Left motor speed", "pwm", "ENA", "U2").Pin("D7", "Left motor IN1", "output", "IN1", "U2").Pin("D8", "Left motor IN2", "output", "IN2", "U2")
        .Pin("D6", "Right motor speed", "pwm", "ENB", "U2").Pin("D4", "Right motor IN3", "output", "IN3", "U2").Pin("D2", "Right motor IN4", "output", "IN4", "U2")
        .Pin("D12", "Ultrasonic trigger", "output", "TRIG", "U3").Pin("D11", "Ultrasonic echo", "input", "ECHO", "U3")
        .Pin("D10", "Scan servo", "servo", "SERVO", "M3").D;

    private static HwDesign BluetoothCar() => new B("Bluetooth car", "Phone-controlled 2WD car over Bluetooth Classic (HC-05).")
        .Need("Drive forward/back/left/right from an Android app").Need("Stop if the Bluetooth link is lost")
        .Part("BT1", "lipo-2s", "1500 mAh 20C").Part("F1", "fuse", "5 A").Part("U1", "uno", rail: "5V").Part("U2", "l298n", rail: "VBAT")
        .Part("U3", "hc-05", rail: "5V").Part("M1", "tt-motor", "left", "VBAT").Part("M2", "tt-motor", "right", "VBAT")
        .Part("R1", "resistor", "1k").Part("R2", "resistor", "2k").Part("C1", "electrolytic-capacitor", "470uF 16V")
        .Power("VBAT", 7.4, "battery", "BT1", maxA: 30, capacityAh: 1.5, chemistry: "lipo", cells: 2).Power("5V", 5, "regulator", "U1", "VBAT", maxA: 0.5, linear: true)
        .Net("BATT_RAW", "BT1.+", "F1.1").Net("VBAT", "F1.2", "U2.VS", "U1.VIN", "C1.+").Net("5V", "U1.5V", "U3.VCC")
        .Net("GND", "BT1.-", "U1.GND", "U2.GND", "U3.GND", "R2.2", "C1.-")
        .Net("OUT1", "U2.OUT1", "M1.+").Net("OUT2", "U2.OUT2", "M1.-").Net("OUT3", "U2.OUT3", "M2.+").Net("OUT4", "U2.OUT4", "M2.-")
        .Net("ENA", "U2.ENA").Net("IN1", "U2.IN1").Net("IN2", "U2.IN2").Net("ENB", "U2.ENB").Net("IN3", "U2.IN3").Net("IN4", "U2.IN4")
        .Net("BT_TX", "U3.TXD").Net("BT_RX_5V", "R1.1").Net("BT_RX", "R1.2", "R2.1", "U3.RXD")
        .Pin("D5", "Left motor speed", "pwm", "ENA", "U2").Pin("D7", "Left motor IN1", "output", "IN1", "U2").Pin("D8", "Left motor IN2", "output", "IN2", "U2")
        .Pin("D6", "Right motor speed", "pwm", "ENB", "U2").Pin("D4", "Right motor IN3", "output", "IN3", "U2").Pin("D12", "Right motor IN4", "output", "IN4", "U2")
        .Pin("D2", "Bluetooth RX (from HC-05 TX)", "uart", "BT_TX", "U3", "PIN_BT_RX").Pin("D3", "Bluetooth TX (to HC-05 RX via divider)", "uart", "BT_RX_5V", "U3", "PIN_BT_TX").D;

    private static HwDesign SmartHome() => new B("Smart home controller", "ESP32 Wi-Fi controller that switches a 12 V pump or LED strip with a relay and reports temperature and humidity.")
        .Need("Switch one low-voltage DC load from a phone over Wi-Fi").Need("Report temperature and humidity every minute")
        .Part("U1", "esp32", rail: "5V").Part("K1", "relay-module", "switches the 12 V load", "5V").Part("U2", "dht22", rail: "3V3")
        .Part("SW1", "pushbutton", "manual toggle").Part("D1", "led", "green status").Part("R1", "resistor", "10k").Part("R2", "resistor", "220")
        .Power("5V", 5, "usb", maxA: 1.0).Power("3V3", 3.3, "regulator", "U1", "5V", maxA: 0.6, linear: true)
        .Net("5V", "U1.VIN", "K1.VCC").Net("3V3", "U1.3V3", "U2.VCC", "R1.1").Net("GND", "U1.GND", "K1.GND", "U2.GND", "SW1.2", "D1.K")
        .Net("RELAY", "K1.IN").Net("DHT_DATA", "U2.DATA", "R1.2").Net("BUTTON", "SW1.1").Net("LED", "R2.1").Net("LED_A", "R2.2", "D1.A")
        .Pin("GPIO26", "Relay", "output", "RELAY", "K1").Pin("GPIO4", "DHT22 data", "input", "DHT_DATA", "U2")
        .Pin("GPIO27", "Button", "input_pullup", "BUTTON", "SW1").Pin("GPIO18", "Status LED", "output", "LED", "D1").D;

    private static HwDesign RoboticArm() => new B("Robotic arm", "4-DOF desktop arm (base, shoulder, elbow, gripper) with MG996R servos controlled by four potentiometers.")
        .Need("Lift 100 g at 15 cm reach").Need("Manual control with knobs; record and replay later")
        .Part("U1", "uno", rail: "USB5V").Part("PS1", "6 V 10 A DC power supply").Part("F1", "fuse", "10 A")
        .Part("M1", "mg996r", "base", "6V").Part("M2", "mg996r", "shoulder", "6V").Part("M3", "mg996r", "elbow", "6V").Part("M4", "mg996r", "gripper", "6V")
        .Part("RV1", "potentiometer", "10k base").Part("RV2", "potentiometer", "10k shoulder").Part("RV3", "potentiometer", "10k elbow").Part("RV4", "potentiometer", "10k gripper")
        .Part("C1", "electrolytic-capacitor", "1000uF 10V").Part("C2", "ceramic-capacitor", "100nF")
        .Power("USB5V", 5, "usb", "U1", maxA: 0.5).Power("6V", 6, "bench", "PS1", maxA: 10)
        .Net("6V_RAW", "PS1.+", "F1.1").Net("6V", "F1.2", "M1.VCC", "M2.VCC", "M3.VCC", "M4.VCC", "C1.+", "C2.1")
        .Net("5V", "U1.5V", "RV1.1", "RV2.1", "RV3.1", "RV4.1")
        .Net("GND", "PS1.-", "U1.GND", "M1.GND", "M2.GND", "M3.GND", "M4.GND", "C1.-", "C2.2", "RV1.3", "RV2.3", "RV3.3", "RV4.3")
        .Net("SERVO_BASE", "M1.SIG").Net("SERVO_SHOULDER", "M2.SIG").Net("SERVO_ELBOW", "M3.SIG").Net("SERVO_GRIP", "M4.SIG")
        .Net("POT_BASE", "RV1.2").Net("POT_SHOULDER", "RV2.2").Net("POT_ELBOW", "RV3.2").Net("POT_GRIP", "RV4.2")
        .Pin("D3", "Base servo", "servo", "SERVO_BASE", "M1").Pin("D5", "Shoulder servo", "servo", "SERVO_SHOULDER", "M2")
        .Pin("D6", "Elbow servo", "servo", "SERVO_ELBOW", "M3").Pin("D9", "Gripper servo", "servo", "SERVO_GRIP", "M4")
        .Pin("A0", "Base knob", "adc", "POT_BASE", "RV1").Pin("A1", "Shoulder knob", "adc", "POT_SHOULDER", "RV2")
        .Pin("A2", "Elbow knob", "adc", "POT_ELBOW", "RV3").Pin("A3", "Gripper knob", "adc", "POT_GRIP", "RV4").D;

    private static HwDesign SelfBalancing() => new B("Self-balancing robot", "Two-wheel inverted-pendulum robot: MPU6050 for tilt, encoder N20 motors, PID on an ESP32.")
        .Need("Stay upright on a flat floor and recover from a light push")
        .Part("BT1", "lipo-2s", "1000 mAh 20C").Part("F1", "fuse", "3 A").Part("U1", "esp32", rail: "5V").Part("U2", "tb6612fng", rail: "3V3").Part("U3", "mp1584", "set to 5.0 V")
        .Part("U4", "mpu6050", rail: "3V3").Part("M1", "n20-motor", "6 V 500 rpm (left)", "VBAT").Part("M2", "n20-motor", "6 V 500 rpm (right)", "VBAT")
        .Part("E1", "encoder", "left motor encoder", "3V3").Part("E2", "encoder", "right motor encoder", "3V3")
        .Part("C1", "electrolytic-capacitor", "220uF 16V").Part("C2", "ceramic-capacitor", "100nF")
        .Power("VBAT", 7.4, "battery", "BT1", maxA: 20, capacityAh: 1.0, chemistry: "lipo", cells: 2)
        .Power("5V", 5, "regulator", "U3", "VBAT", maxA: 2).Power("3V3", 3.3, "regulator", "U1", "5V", maxA: 0.6, linear: true)
        .Net("BATT_RAW", "BT1.+", "F1.1").Net("VBAT", "F1.2", "U2.VM", "U3.IN+", "C1.+").Net("5V", "U3.OUT+", "U1.VIN")
        .Net("3V3", "U1.3V3", "U2.VCC", "U4.VCC", "E1.VCC", "E2.VCC", "C2.1")
        .Net("GND", "BT1.-", "U1.GND", "U2.GND", "U3.GND", "U4.GND", "E1.GND", "E2.GND", "C1.-", "C2.2")
        .Net("MOTA_1", "U2.AO1", "M1.+").Net("MOTA_2", "U2.AO2", "M1.-").Net("MOTB_1", "U2.BO1", "M2.+").Net("MOTB_2", "U2.BO2", "M2.-")
        .Net("PWMA", "U2.PWMA").Net("AIN1", "U2.AIN1").Net("AIN2", "U2.AIN2").Net("PWMB", "U2.PWMB").Net("BIN1", "U2.BIN1").Net("BIN2", "U2.BIN2").Net("STBY", "U2.STBY")
        .Net("SDA", "U4.SDA").Net("SCL", "U4.SCL").Net("ENC_L_A", "E1.A").Net("ENC_R_A", "E2.A")
        .Pin("GPIO25", "Left motor PWM", "pwm", "PWMA", "U2").Pin("GPIO26", "Left motor IN1", "output", "AIN1", "U2").Pin("GPIO27", "Left motor IN2", "output", "AIN2", "U2")
        .Pin("GPIO13", "Right motor PWM", "pwm", "PWMB", "U2").Pin("GPIO32", "Right motor IN1", "output", "BIN1", "U2").Pin("GPIO33", "Right motor IN2", "output", "BIN2", "U2")
        .Pin("GPIO17", "Motor driver standby", "output", "STBY", "U2")
        .Pin("GPIO21", "IMU SDA", "i2c", "SDA", "U4").Pin("GPIO22", "IMU SCL", "i2c", "SCL", "U4")
        .Pin("GPIO18", "Left encoder A", "interrupt", "ENC_L_A", "E1").Pin("GPIO19", "Right encoder A", "interrupt", "ENC_R_A", "E2").D;
}
