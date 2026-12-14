namespace Jarvis.Infrastructure.Electronics;

/// <summary>What a controller pin can do.</summary>
[Flags]
public enum PinCap
{
    None = 0, Digital = 1, Pwm = 2, Adc = 4, Dac = 8, Interrupt = 16, InputOnly = 32, Sda = 64, Scl = 128,
    Mosi = 256, Miso = 512, Sck = 1024, Ss = 2048, Tx = 4096, Rx = 8192, Strapping = 16384, Led = 32768, Touch = 65536, FiveVTolerant = 131072, Reserved = 262144,
}

public sealed record BoardPin(string Name, int Number, PinCap Caps, string? Note = null)
{
    public bool Has(PinCap c) => (Caps & c) == c;
}

/// <summary>A microcontroller board: logic level, pin capabilities and current limits (typical values; check the datasheet).</summary>
public sealed record Board(
    string Key, string Name, double LogicV, double PinMaxmA, double TotalMaxmA, string Supply, string[] PowerPins,
    IReadOnlyList<BoardPin> Pins, string PioBoard, string PioPlatform, string Framework, string? Wokwi, string Language = "cpp")
{
    public BoardPin? Pin(string name)
    {
        var n = name.Trim();
        return Pins.FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
               ?? Pins.FirstOrDefault(p => Alias(p).Any(a => a.Equals(n, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>"13", "D13", "GPIO13", "IO13", "GP13" all name the same pin where that makes sense.</summary>
    private IEnumerable<string> Alias(BoardPin p)
    {
        yield return p.Number.ToString();
        yield return "GPIO" + p.Number;
        yield return "IO" + p.Number;
        yield return "GP" + p.Number;
        yield return "D" + p.Number;
    }

    public bool IsPowerPin(string name) => PowerPins.Any(p => p.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>How the pin is written in generated code (Arduino pin number, A0, PA5, BCM number…).</summary>
    public string CodeName(BoardPin p) => Key switch
    {
        "uno" or "nano" or "mega" => p.Name.StartsWith('A') ? p.Name : p.Number.ToString(),
        "bluepill" => p.Name,
        _ => p.Number.ToString(),
    };

    public static IReadOnlyList<Board> All { get; } = Build();
    public static Board? Get(string? key) => key is null ? null : All.FirstOrDefault(b => b.Key.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase));

    private static List<Board> Build()
    {
        const PinCap D = PinCap.Digital | PinCap.Interrupt;
        var avrPins = new List<BoardPin>
        {
            new("D0", 0, D | PinCap.Rx, "Serial RX: shared with USB; avoid"), new("D1", 1, D | PinCap.Tx, "Serial TX: shared with USB; avoid"),
            new("D2", 2, D, "external interrupt INT0"), new("D3", 3, D | PinCap.Pwm, "INT1, PWM (490 Hz)"),
            new("D4", 4, PinCap.Digital), new("D5", 5, PinCap.Digital | PinCap.Pwm, "PWM 980 Hz"), new("D6", 6, PinCap.Digital | PinCap.Pwm, "PWM 980 Hz"),
            new("D7", 7, PinCap.Digital), new("D8", 8, PinCap.Digital), new("D9", 9, PinCap.Digital | PinCap.Pwm, "PWM (Timer1; Servo library uses it)"),
            new("D10", 10, PinCap.Digital | PinCap.Pwm | PinCap.Ss, "PWM, SPI SS (keep as output when using SPI)"), new("D11", 11, PinCap.Digital | PinCap.Pwm | PinCap.Mosi, "PWM, SPI MOSI"),
            new("D12", 12, PinCap.Digital | PinCap.Miso, "SPI MISO"), new("D13", 13, PinCap.Digital | PinCap.Sck | PinCap.Led, "SPI SCK, on-board LED"),
            new("A0", 14, PinCap.Digital | PinCap.Adc), new("A1", 15, PinCap.Digital | PinCap.Adc), new("A2", 16, PinCap.Digital | PinCap.Adc),
            new("A3", 17, PinCap.Digital | PinCap.Adc), new("A4", 18, PinCap.Digital | PinCap.Adc | PinCap.Sda, "I²C SDA"), new("A5", 19, PinCap.Digital | PinCap.Adc | PinCap.Scl, "I²C SCL"),
        };
        var nanoPins = avrPins.Concat([new BoardPin("A6", 20, PinCap.Adc | PinCap.InputOnly, "analog input only"), new BoardPin("A7", 21, PinCap.Adc | PinCap.InputOnly, "analog input only")]).ToList();

        var megaPins = new List<BoardPin>();
        for (var i = 0; i <= 53; i++)
        {
            var caps = PinCap.Digital;
            string? note = null;
            if (i is >= 2 and <= 13 or >= 44 and <= 46) caps |= PinCap.Pwm;
            if (i is 2 or 3 or 18 or 19 or 20 or 21) caps |= PinCap.Interrupt;
            switch (i)
            {
                case 0: caps |= PinCap.Rx; note = "Serial RX (USB): avoid"; break;
                case 1: caps |= PinCap.Tx; note = "Serial TX (USB): avoid"; break;
                case 14: caps |= PinCap.Tx; note = "Serial3 TX"; break;
                case 15: caps |= PinCap.Rx; note = "Serial3 RX"; break;
                case 16: caps |= PinCap.Tx; note = "Serial2 TX"; break;
                case 17: caps |= PinCap.Rx; note = "Serial2 RX"; break;
                case 18: caps |= PinCap.Tx; note = "Serial1 TX"; break;
                case 19: caps |= PinCap.Rx; note = "Serial1 RX"; break;
                case 20: caps |= PinCap.Sda; note = "I²C SDA"; break;
                case 21: caps |= PinCap.Scl; note = "I²C SCL"; break;
                case 50: caps |= PinCap.Miso; note = "SPI MISO"; break;
                case 51: caps |= PinCap.Mosi; note = "SPI MOSI"; break;
                case 52: caps |= PinCap.Sck; note = "SPI SCK"; break;
                case 53: caps |= PinCap.Ss; note = "SPI SS (keep as output)"; break;
                case 13: caps |= PinCap.Led; note = "on-board LED"; break;
            }
            megaPins.Add(new BoardPin("D" + i, i, caps, note));
        }
        for (var i = 0; i <= 15; i++) megaPins.Add(new BoardPin("A" + i, 54 + i, PinCap.Digital | PinCap.Adc));

        var esp32 = new List<BoardPin>();
        void E(int n, PinCap extra, string? note = null)
        {
            var caps = n is >= 34 and <= 39 ? PinCap.InputOnly | PinCap.Digital | PinCap.Interrupt : PinCap.Digital | PinCap.Pwm | PinCap.Interrupt;
            esp32.Add(new BoardPin("GPIO" + n, n, caps | extra, note));
        }
        E(0, PinCap.Strapping | PinCap.Touch | PinCap.Adc, "strapping (BOOT button): must be HIGH at boot; ADC2 (not with Wi-Fi)");
        E(1, PinCap.Tx | PinCap.Reserved, "UART0 TX (USB serial): avoid");
        E(2, PinCap.Strapping | PinCap.Touch | PinCap.Adc | PinCap.Led, "strapping: LOW/floating at boot; on-board LED on many boards; ADC2");
        E(3, PinCap.Rx | PinCap.Reserved, "UART0 RX (USB serial): avoid");
        E(4, PinCap.Touch | PinCap.Adc, "ADC2 (not with Wi-Fi)");
        E(5, PinCap.Strapping | PinCap.Ss, "strapping (HIGH at boot), VSPI SS");
        E(12, PinCap.Strapping | PinCap.Touch | PinCap.Adc, "strapping: must be LOW at boot (flash voltage); avoid pull-ups");
        E(13, PinCap.Touch | PinCap.Adc, "ADC2");
        E(14, PinCap.Touch | PinCap.Adc, "ADC2; outputs PWM at boot");
        E(15, PinCap.Strapping | PinCap.Touch | PinCap.Adc, "strapping; outputs PWM at boot; ADC2");
        E(16, PinCap.Rx, "UART2 RX (not free on WROVER modules with PSRAM)");
        E(17, PinCap.Tx, "UART2 TX (not free on WROVER modules with PSRAM)");
        E(18, PinCap.Sck, "VSPI SCK");
        E(19, PinCap.Miso, "VSPI MISO");
        E(21, PinCap.Sda, "I²C SDA (default)");
        E(22, PinCap.Scl, "I²C SCL (default)");
        E(23, PinCap.Mosi, "VSPI MOSI");
        E(25, PinCap.Dac | PinCap.Adc, "DAC1, ADC2");
        E(26, PinCap.Dac | PinCap.Adc, "DAC2, ADC2");
        E(27, PinCap.Touch | PinCap.Adc, "ADC2");
        E(32, PinCap.Touch | PinCap.Adc, "ADC1 (works with Wi-Fi)");
        E(33, PinCap.Touch | PinCap.Adc, "ADC1 (works with Wi-Fi)");
        E(34, PinCap.Adc, "input only, no internal pull-up, ADC1");
        E(35, PinCap.Adc, "input only, no internal pull-up, ADC1");
        E(36, PinCap.Adc, "VP: input only, no pull-up, ADC1");
        E(39, PinCap.Adc, "VN: input only, no pull-up, ADC1");

        var esp8266 = new List<BoardPin>
        {
            new("D0", 16, PinCap.Digital, "GPIO16: no PWM, no interrupt; wake from deep sleep (connect to RST)"),
            new("D1", 5, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Scl, "GPIO5: I²C SCL"),
            new("D2", 4, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Sda, "GPIO4: I²C SDA"),
            new("D3", 0, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Strapping, "GPIO0: FLASH button; boot fails if pulled LOW"),
            new("D4", 2, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Strapping | PinCap.Led, "GPIO2: must be HIGH at boot; on-board LED (active LOW)"),
            new("D5", 14, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Sck, "GPIO14: SPI SCK"),
            new("D6", 12, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Miso, "GPIO12: SPI MISO"),
            new("D7", 13, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Mosi, "GPIO13: SPI MOSI"),
            new("D8", 15, PinCap.Digital | PinCap.Pwm | PinCap.Interrupt | PinCap.Strapping | PinCap.Ss, "GPIO15: must be LOW at boot"),
            new("RX", 3, PinCap.Digital | PinCap.Rx | PinCap.Reserved, "GPIO3: serial RX"),
            new("TX", 1, PinCap.Digital | PinCap.Tx | PinCap.Reserved, "GPIO1: serial TX"),
            new("A0", 17, PinCap.Adc | PinCap.InputOnly, "ADC: 0–3.3 V on NodeMCU boards (0–1 V on the bare chip)"),
        };

        var pico = new List<BoardPin>();
        for (var i = 0; i <= 28; i++)
        {
            if (i is 23 or 24) continue; // internal
            var caps = PinCap.Digital | PinCap.Pwm | PinCap.Interrupt;
            string? note = null;
            switch (i)
            {
                case 0: caps |= PinCap.Tx; note = "UART0 TX"; break;
                case 1: caps |= PinCap.Rx; note = "UART0 RX"; break;
                case 4: caps |= PinCap.Sda; note = "I2C0 SDA (default)"; break;
                case 5: caps |= PinCap.Scl; note = "I2C0 SCL (default)"; break;
                case 16: caps |= PinCap.Miso; note = "SPI0 RX/MISO"; break;
                case 17: caps |= PinCap.Ss; note = "SPI0 CSn"; break;
                case 18: caps |= PinCap.Sck; note = "SPI0 SCK"; break;
                case 19: caps |= PinCap.Mosi; note = "SPI0 TX/MOSI"; break;
                case 25: caps = PinCap.Digital | PinCap.Led | PinCap.Reserved; note = "on-board LED (Pico; on Pico W the LED is on the Wi-Fi chip)"; break;
                case 26: caps |= PinCap.Adc; note = "ADC0"; break;
                case 27: caps |= PinCap.Adc; note = "ADC1"; break;
                case 28: caps |= PinCap.Adc; note = "ADC2"; break;
            }
            pico.Add(new BoardPin("GP" + i, i, caps, note));
        }

        var bluepill = new List<BoardPin>();
        void B(string name, int n, PinCap extra, string? note = null) =>
            bluepill.Add(new BoardPin(name, n, PinCap.Digital | PinCap.Interrupt | extra, note));
        for (var i = 0; i <= 7; i++) B("PA" + i, i, PinCap.Adc | (i is 0 or 1 or 2 or 3 or 6 or 7 ? PinCap.Pwm : 0) | (i == 5 ? PinCap.Sck : 0) | (i == 6 ? PinCap.Miso : 0) | (i == 7 ? PinCap.Mosi : 0) | (i == 4 ? PinCap.Ss : 0), "analog-capable: NOT 5 V tolerant");
        B("PA8", 8, PinCap.Pwm | PinCap.FiveVTolerant); B("PA9", 9, PinCap.Pwm | PinCap.Tx | PinCap.FiveVTolerant, "USART1 TX"); B("PA10", 10, PinCap.Pwm | PinCap.Rx | PinCap.FiveVTolerant, "USART1 RX");
        B("PA11", 11, PinCap.Reserved | PinCap.FiveVTolerant, "USB D−"); B("PA12", 12, PinCap.Reserved | PinCap.FiveVTolerant, "USB D+");
        B("PA15", 15, PinCap.FiveVTolerant, "JTDI (free when using SWD only)");
        B("PB0", 16, PinCap.Adc | PinCap.Pwm, "NOT 5 V tolerant"); B("PB1", 17, PinCap.Adc | PinCap.Pwm, "NOT 5 V tolerant");
        B("PB3", 19, PinCap.FiveVTolerant, "JTDO"); B("PB4", 20, PinCap.FiveVTolerant, "JNTRST"); B("PB5", 21, PinCap.FiveVTolerant);
        B("PB6", 22, PinCap.Pwm | PinCap.Scl | PinCap.FiveVTolerant, "I2C1 SCL"); B("PB7", 23, PinCap.Pwm | PinCap.Sda | PinCap.FiveVTolerant, "I2C1 SDA");
        B("PB8", 24, PinCap.Pwm | PinCap.FiveVTolerant); B("PB9", 25, PinCap.Pwm | PinCap.FiveVTolerant);
        B("PB10", 26, PinCap.Tx | PinCap.FiveVTolerant, "USART3 TX"); B("PB11", 27, PinCap.Rx | PinCap.FiveVTolerant, "USART3 RX");
        B("PB12", 28, PinCap.FiveVTolerant); B("PB13", 29, PinCap.FiveVTolerant); B("PB14", 30, PinCap.FiveVTolerant); B("PB15", 31, PinCap.FiveVTolerant);
        B("PC13", 45, PinCap.Led, "on-board LED (active LOW); weak pin, sink 3 mA max");

        var rpi = new List<BoardPin>();
        foreach (var (n, caps, note) in new (int, PinCap, string?)[]
        {
            (2, PinCap.Sda, "I²C1 SDA (1.8 kΩ pull-up fitted)"), (3, PinCap.Scl, "I²C1 SCL (1.8 kΩ pull-up fitted)"), (4, 0, null), (5, 0, null), (6, 0, null),
            (7, PinCap.Ss, "SPI0 CE1"), (8, PinCap.Ss, "SPI0 CE0"), (9, PinCap.Miso, "SPI0 MISO"), (10, PinCap.Mosi, "SPI0 MOSI"), (11, PinCap.Sck, "SPI0 SCLK"),
            (12, PinCap.Pwm, "hardware PWM0"), (13, PinCap.Pwm, "hardware PWM1"), (14, PinCap.Tx, "UART TXD"), (15, PinCap.Rx, "UART RXD"), (16, 0, null), (17, 0, null),
            (18, PinCap.Pwm, "hardware PWM0"), (19, PinCap.Pwm, "hardware PWM1"), (20, 0, null), (21, 0, null), (22, 0, null), (23, 0, null), (24, 0, null), (25, 0, null), (26, 0, null), (27, 0, null),
        })
            rpi.Add(new BoardPin("GPIO" + n, n, PinCap.Digital | PinCap.Interrupt | caps, note));

        return
        [
            new("uno", "Arduino Uno (ATmega328P)", 5.0, 20, 200, "USB 5 V, or 7–12 V on VIN/barrel jack (on-board 5 V regulator)", ["5V", "3V3", "VIN", "GND", "AREF", "IOREF", "RESET"],
                avrPins, "uno", "atmelavr", "arduino", "wokwi-arduino-uno"),
            new("nano", "Arduino Nano (ATmega328P)", 5.0, 20, 200, "USB 5 V, or 7–12 V on VIN", ["5V", "3V3", "VIN", "GND", "AREF", "RESET"],
                nanoPins, "nanoatmega328", "atmelavr", "arduino", "wokwi-arduino-nano"),
            new("mega", "Arduino Mega 2560", 5.0, 20, 200, "USB 5 V, or 7–12 V on VIN/barrel jack", ["5V", "3V3", "VIN", "GND", "AREF", "IOREF", "RESET"],
                megaPins, "megaatmega2560", "atmelavr", "arduino", "wokwi-arduino-mega"),
            new("esp32", "ESP32 DevKit V1 (ESP32-WROOM-32)", 3.3, 20, 1200, "USB 5 V or 5 V on VIN (on-board 3.3 V LDO); Wi-Fi bursts need ≥ 500 mA", ["3V3", "VIN", "5V", "GND", "EN"],
                esp32, "esp32dev", "espressif32", "arduino", "wokwi-esp32-devkit-v1"),
            new("esp8266", "NodeMCU v2/v3 (ESP8266 ESP-12E)", 3.3, 12, 200, "USB 5 V or 5 V on VIN (on-board 3.3 V LDO)", ["3V3", "VIN", "VU", "GND", "RST", "EN"],
                esp8266, "nodemcuv2", "espressif8266", "arduino", null),
            new("pico", "Raspberry Pi Pico (RP2040)", 3.3, 12, 50, "USB 5 V (VBUS) or 1.8–5.5 V on VSYS", ["VBUS", "VSYS", "3V3", "3V3_EN", "GND", "RUN", "ADC_VREF"],
                pico, "pico", "raspberrypi", "arduino", "wokwi-pi-pico"),
            new("bluepill", "STM32 Blue Pill (STM32F103C8)", 3.3, 8, 150, "USB 5 V or 5 V pin (on-board 3.3 V regulator), or 3.3 V", ["3V3", "5V", "GND", "VBAT", "NRST"],
                bluepill, "bluepill_f103c8", "ststm32", "arduino", null),
            new("rpi", "Raspberry Pi 4/5 (40-pin header)", 3.3, 16, 50, "5 V 3 A USB-C supply (5 A for Pi 5)", ["5V", "3V3", "GND"],
                rpi, "", "", "python", null, "python"),
        ];
    }
}
