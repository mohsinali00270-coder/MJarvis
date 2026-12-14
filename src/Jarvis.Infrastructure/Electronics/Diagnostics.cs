using System.Text.RegularExpressions;
using System.Text;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig;

namespace Jarvis.Infrastructure.Electronics;

// Section 9.9: fault knowledge, serial-log diagnostics and the datasheet reader.

public sealed record Fault(string Id, string Title, string[] Symptoms, double Prior, (string Measure, string Expect, string IfNot)[] Checks, string[] Fixes, Func<HwDesign, bool>? DesignHint = null);

public sealed record RankedFault(Fault Fault, double Score, string Why);

public static class Faults
{
    public static IReadOnlyList<Fault> All { get; } = Array.AsReadOnly(new Fault[17]
    {
        new Fault("brownout", "Brown-out: the supply dips when motors start", new string[12]
        {
            "reset", "resets", "reboot", "restart", "brownout", "motor", "start", "servo", "freeze", "random",
            "wifi", "crash"
        }, 0.25, new (string, string, string)[2]
        {
            ("Supply voltage at the controller's 3.3/5 V pin while the motors start (oscilloscope, or multimeter MIN mode)", "stays within 5% of nominal", "it dips: the motor current is pulling the rail down"),
            ("Battery voltage under load", "above 3.5 V per cell (LiPo)", "battery is flat or too weak (C rating)")
        }, new string[4] { "Power motors from their own regulator or directly from the battery, not the controller's 5 V pin", "Add 470–1000 µF across the motor supply and 100 µF + 100 nF at the controller", "Ramp motor PWM up over 100–200 ms instead of jumping to full speed", "Use a battery with a higher C rating" }, (HwDesign d) => HasMotors(d) && SharedRail(d)),
        new Fault("no-common-ground", "Missing common ground", new string[11]
        {
            "nothing", "random", "erratic", "garbage", "noise", "doesn't respond", "no response", "sometimes", "weird", "jitter",
            "spins randomly"
        }, 0.15, new (string, string, string)[1] { ("Continuity (power off) between the controller GND and each module's GND", "beep / ~0 Ω", "that module has no ground reference: its signals float") }, new string[1] { "Connect every GND (battery −, drivers, sensors, controller) to one point" }),
        new Fault("wrong-pin", "Wrong pin or pin number in the code", new string[9] { "doesn't work", "not working", "nothing", "no output", "wrong", "does nothing", "dead", "led not", "motor not" }, 0.15, new (string, string, string)[2]
        {
            ("Compare the wire's controller pin with the pin map / pins.h", "same pin", "the code drives a different pin"),
            ("Measure the pin while the code sets it HIGH", "≈ logic voltage", "wrong pin, or the pin is damaged")
        }, new string[2] { "Regenerate pins.h from the pin map and include it", "Remember ESP32 'D5' labels mean GPIO5; NodeMCU 'D1' is GPIO5" }),
        new Fault("logic-level", "3.3 V / 5 V logic mismatch", new string[11]
        {
            "esp32", "3.3", "5v", "echo", "sensor reads 0", "hot", "burnt", "damaged pin", "no reading", "hc-sr04",
            "level"
        }, 0.1, new (string, string, string)[1] { ("Voltage on the signal line when HIGH", "≤ 3.3 V into 3.3 V boards", "5 V into a 3.3 V pin: add a divider/level shifter (the pin may already be damaged)") }, new string[2] { "Divider (1 kΩ + 2 kΩ) on 5 V outputs into 3.3 V inputs", "Bidirectional level shifter for I²C" }, (HwDesign d) =>
        {
            Board? boardInfo = d.BoardInfo;
            return (object)boardInfo != null && boardInfo.LogicV < 5.0 && d.Parts.Any((HwPart p) =>
            {
                ComponentInfo? info = p.Info;
                return info != null && info.OutputV == 5.0;
            });
        }),
        new Fault("hot-driver", "Motor driver overheating or current limiting", new string[9] { "hot", "overheat", "slow", "weak", "stalls", "stops after", "thermal", "smell", "burn" }, 0.1, new (string, string, string)[2]
        {
            ("Motor current while running and at stall (meter in series)", "below the driver's continuous rating", "driver overloaded: motor too big or stalled"),
            ("Driver temperature after 1 minute", "warm, touchable", "too hot: heat sink, bigger driver, or less load")
        }, new string[3] { "Use a MOSFET driver (TB6612FNG, DRV8833, BTS7960) instead of the L298N", "Gear down so the motor runs away from stall", "Add a heat sink and airflow" }),
        new Fault("i2c", "I²C problem (address conflict, missing pull-ups, wiring)", new string[10] { "i2c", "not found", "scanner", "address", "mpu6050", "oled", "display", "sensor not detected", "nack", "0x" }, 0.1, new (string, string, string)[2]
        {
            ("Run the I²C scanner self-test", "every expected address appears", "missing device: check power, SDA/SCL swap, pull-ups"),
            ("SDA and SCL voltage at idle", "≈ logic voltage", "0 V: missing pull-up or short")
        }, new string[3] { "Add 4.7 kΩ pull-ups to the logic supply", "Change the address pin of one of two identical devices", "Keep I²C wires short (< 30 cm)" }),
        new Fault("floating-input", "Floating input (no pull-up/down)", new string[7] { "random", "button", "triggers by itself", "touch", "phantom", "flicker", "toggles" }, 0.08, new (string, string, string)[1] { ("Voltage on the input with nothing pressed", "solid 0 V or logic voltage", "drifts: input is floating") }, new string[2] { "pinMode(pin, INPUT_PULLUP) with the switch to GND", "Or a 10 kΩ pull-up/down resistor" }),
        new Fault("cold-joint", "Cold solder joint or loose wire", new string[8] { "intermittent", "sometimes", "tap", "touch", "wiggle", "loose", "vibration", "bumps" }, 0.08, new (string, string, string)[1] { ("Wiggle each wire/joint while watching the symptom", "no change", "the fault follows a joint: reflow it or replace the wire") }, new string[2] { "Reflow dull or cracked joints", "Replace breadboard jumpers with soldered connections on moving robots" }),
        new Fault("reversed-part", "Reversed diode, electrolytic or module", new string[8] { "smoke", "hot", "short", "current limit", "pop", "bulged", "nothing powers", "fuse" }, 0.06, new (string, string, string)[1] { ("Check orientation of electrolytics, diodes and modules against the schematic (power off)", "stripe/− and arrows as drawn", "reversed part: replace it (it may be damaged)") }, new string[2] { "Replace the reversed part", "Use a current-limited supply at first power-on" }),
        new Fault("blown-fuse", "Blown fuse or tripped protection", new string[6] { "dead", "no power", "nothing", "led off", "completely dead", "suddenly stopped" }, 0.06, new (string, string, string)[1] { ("Continuity across the fuse (power off)", "~0 Ω", "fuse blown: find the short before replacing it") }, new string[1] { "Find and fix the short, then replace the fuse with the same rating" }),
        new Fault("dead-battery", "Flat or weak battery", new string[8] { "slow", "weak", "dies", "short run", "turns off", "battery", "after a few minutes", "low" }, 0.08, new (string, string, string)[1] { ("Battery voltage at rest and under load", "LiPo 3.7–4.2 V/cell at rest, < 0.3 V sag under load", "flat or worn out") }, new string[3] { "Charge it (balance charger)", "Replace cells that sag badly", "Add a low-battery cut-off in the firmware" }),
        new Fault("noise", "Electrical noise from motors", new string[8] { "noise", "glitch", "reset", "sensor jumps", "interference", "radio", "garbage serial", "spikes" }, 0.08, new (string, string, string)[1] { ("Ripple on the logic supply with motors running (oscilloscope)", "< 100 mV", "motor noise on the supply") }, new string[3] { "100 nF ceramic capacitor across each motor's terminals (and to the case)", "Twist motor wires; keep them away from signal wires", "Separate motor and logic supplies; star ground" }, HasMotors),
        new Fault("upload", "Upload fails (port, driver, boot mode)", new string[9] { "upload", "flash", "programmer", "port", "avrdude", "timed out", "failed to connect", "com", "not responding" }, 0.1, new (string, string, string)[2]
        {
            ("Is the port listed (serial_read without a port lists them)?", "listed", "install the CH340/CP210x driver or use a data (not charge-only) cable"),
            ("Close other serial monitors", "port free", "the port is busy")
        }, new string[3] { "ESP32: hold BOOT while the upload starts", "Pick the right board/bootloader (Nano: old bootloader)", "Nothing on D0/D1 during upload" }),
        new Fault("boot-strapping", "ESP32/ESP8266 will not boot (strapping pins)", new string[8] { "boot loop", "won't boot", "esp32", "flash voltage", "invalid header", "rst:", "only works when", "unplug" }, 0.06, new (string, string, string)[1] { ("What is connected to GPIO0, 2, 5, 12, 15 (ESP8266: D3, D4, D8)?", "nothing that pulls them the wrong way at reset", "move those connections to other pins") }, new string[2] { "Avoid strapping pins for buttons, relays and pull-ups", "GPIO12 must be LOW at boot on most ESP32 modules" }, (HwDesign d) =>
        {
            string? text = d.BoardInfo?.Key;
            bool flag = ((text == "esp32" || text == "esp8266") ? true : false);
            return flag && d.Pins.Any((HwPin p) => d.BoardInfo!.Pin(p.Pin)?.Has(PinCap.Strapping) ?? false);
        }),
        new Fault("servo-jitter", "Servo jitter or weak servo", new string[6] { "servo", "jitter", "shake", "twitch", "buzz", "weak" }, 0.06, new (string, string, string)[1] { ("Servo supply voltage while moving", "4.8–6 V, steady", "supply too weak: separate 5–6 V regulator with ≥ 1 A per servo") }, new string[3] { "Separate servo supply with a big capacitor", "Common ground with the controller", "Don't share the timer used by the Servo library with analogWrite on the same pins" }),
        new Fault("one-direction", "Motor only turns one way or not at all", new string[6] { "one direction", "only forward", "won't reverse", "one motor", "doesn't spin", "hum" }, 0.05, new (string, string, string)[2]
        {
            ("Direction pin levels (IN1/IN2) for forward and reverse", "they swap", "wrong pins or code"),
            ("Enable/standby pin (ENA jumper / STBY)", "HIGH or PWM", "driver disabled")
        }, new string[2] { "Check IN1/IN2 wiring and code", "Remove the ENA jumper when using PWM on ENA; set TB6612 STBY HIGH" }),
        new Fault("ultrasonic-zero", "Ultrasonic sensor always reads 0 or max", new string[7] { "distance", "ultrasonic", "hc-sr04", "always 0", "reads 0", "max range", "no echo" }, 0.05, new (string, string, string)[2]
        {
            ("HC-SR04 VCC", "5 V", "it needs 5 V (3.3 V gives no echo)"),
            ("ECHO pulse on a scope/logic analyzer", "pulse 150 µs–25 ms", "no echo: TRIG not pulsing or the target absorbs sound")
        }, new string[3] { "Power it from 5 V, divider on ECHO for 3.3 V boards", "Wait ≥ 60 ms between pings", "Use a hard flat target" })
    });

    private static bool HasMotors(HwDesign d)
    {
        return d.Parts.Any((HwPart p) =>
        {
            ComponentInfo? info = p.Info;
            if (info != null)
            {
                string category = info.Category;
                if (category == "actuator" || category == "motor-driver")
                {
                    return true;
                }
            }
            return false;
        });
    }

    private static bool SharedRail(HwDesign d)
    {
        return d.Parts.Where((HwPart p) =>
        {
            string? text = p.Info?.Category;
            return (text == "actuator" || text == "motor-driver") ? true : false;
        }).Any((HwPart m) =>
        {
            string? r = m.Rail;
            return r != null && d.Parts.Any((HwPart c) => c.Info?.Category == "controller" && (c.Rail == r || d.Power.Any((HwPower pw) => pw.Name == c.Rail && pw.From == r && pw.Linear)));
        });
    }

    public static List<RankedFault> Rank(string symptom, HwDesign? design = null, int max = 5)
    {
        string text = symptom.ToLowerInvariant();
        List<RankedFault> list = new List<RankedFault>();
        foreach (Fault item in All)
        {
            List<string> list2 = item.Symptoms.Where((string s) => text.Contains(s)).ToList();
            double num = item.Prior * ((list2.Count == 0) ? 0.05 : ((double)(1 + list2.Count)));
            string text2 = ((list2.Count > 0) ? ("matches: " + string.Join(", ", list2)) : "common cause");
            if (design != null)
            {
                Func<HwDesign, bool>? designHint = item.DesignHint;
                if (designHint != null && designHint(design))
                {
                    num *= 2.0;
                    text2 += "; your design makes this more likely";
                }
            }
            list.Add(new RankedFault(item, num, text2));
        }
        double total = list.Sum((RankedFault r) => r.Score);
        return (from r in list.OrderByDescending((RankedFault r) => r.Score).Take(max)
            select r with
            {
                Score = r.Score / total
            }).ToList();
    }

    public static string Markdown(string symptom, IReadOnlyList<RankedFault> ranked)
    {
        StringBuilder stringBuilder = new StringBuilder("## Likely causes of \"" + symptom + "\"\n\nMost likely first (rough likelihood from the symptom and your design):\n");
        int num = 1;
        foreach (RankedFault item4 in ranked)
        {
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder3 = stringBuilder2;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(26, 4, stringBuilder2);
            handler.AppendLiteral("\n### ");
            handler.AppendFormatted(num++);
            handler.AppendLiteral(". ");
            handler.AppendFormatted(item4.Fault.Title);
            handler.AppendLiteral(" — ");
            handler.AppendFormatted(item4.Score * 100.0, "0");
            handler.AppendLiteral("%\n_");
            handler.AppendFormatted(item4.Why);
            handler.AppendLiteral("_\n\n**Check:**");
            stringBuilder3.AppendLine(ref handler);
            (string, string, string)[] checks = item4.Fault.Checks;
            for (int i = 0; i < checks.Length; i++)
            {
                (string, string, string) tuple = checks[i];
                string item = tuple.Item1;
                string item2 = tuple.Item2;
                string item3 = tuple.Item3;
                stringBuilder2 = stringBuilder;
                StringBuilder stringBuilder4 = stringBuilder2;
                handler = new StringBuilder.AppendInterpolatedStringHandler(23, 3, stringBuilder2);
                handler.AppendLiteral("- ");
                handler.AppendFormatted(item);
                handler.AppendLiteral(" → expect ");
                handler.AppendFormatted(item2);
                handler.AppendLiteral("; if not, ");
                handler.AppendFormatted(item3);
                handler.AppendLiteral(".");
                stringBuilder4.AppendLine(ref handler);
            }
            stringBuilder.AppendLine("\n**Fix:** " + string.Join(" · ", item4.Fault.Fixes));
        }
        RankedFault? rankedFault = ranked.FirstOrDefault();
        (string, string, string)? tuple2 = (((object)rankedFault != null) ? new (string, string, string)?(rankedFault.Fault.Checks.FirstOrDefault()) : (((string, string, string)?)null));
        if (tuple2.HasValue)
        {
            (string, string, string) valueOrDefault = tuple2.GetValueOrDefault();
            if (true)
            {
                StringBuilder stringBuilder2 = stringBuilder;
                StringBuilder stringBuilder5 = stringBuilder2;
                StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(76, 1, stringBuilder2);
                handler.AppendLiteral("\n**Next measurement:** ");
                handler.AppendFormatted(valueOrDefault.Item1);
                handler.AppendLiteral(". Tell me what you measure and I will narrow it down.");
                stringBuilder5.AppendLine(ref handler);
            }
        }
        stringBuilder.AppendLine("\nAfter any fix, re-run the test plan's module tests. First power-on: use a bench supply with a current limit (or a fuse), start with the limit low, and keep a hand near the switch.");
        return stringBuilder.ToString();
    }
}

public static class SerialDiagnostics
{
    private static readonly (Regex Pattern, string Meaning, string Fix)[] Known = new (Regex, string, string)[19]
    {
        (new Regex("Brownout detector was triggered", RegexOptions.IgnoreCase), "The ESP32 supply dropped below about 2.4–2.8 V and the chip reset itself.", "Stronger 5 V/3.3 V supply, big capacitor at the board, separate motor power (see the brown-out fault)."),
        (new Regex("rst:0x1 \\(POWERON_RESET\\)"), "Normal power-on reset.", "Nothing to fix (unless it repeats: then the power is dropping out)."),
        (new Regex("rst:0xc \\(SW_CPU_RESET\\)"), "The software restarted the chip (ESP.restart() or a panic handler).", "Look just above for a panic message."),
        (new Regex("rst:0x(8|7) \\((TG1WDT_SYS_RESET|TG0WDT_SYS_RESET)\\)"), "A hardware watchdog reset: the code blocked for too long.", "Remove long delay()/while loops; call yield() or feed the watchdog."),
        (new Regex("Task watchdog got triggered", RegexOptions.IgnoreCase), "A FreeRTOS task (often loop()) did not yield in time.", "Avoid blocking loops; add delay(1) inside busy-waits."),
        (new Regex("Guru Meditation Error: Core\\s+\\d panic'ed \\((LoadProhibited|StoreProhibited)\\)"), "The code read or wrote invalid memory (often a null or dangling pointer, or an array out of bounds).", "Decode the backtrace (PlatformIO: monitor_filters = esp32_exception_decoder) and check pointers/array indices."),
        (new Regex("Guru Meditation Error: Core\\s+\\d panic'ed \\((IllegalInstruction|InstrFetchProhibited)\\)"), "Jumped to invalid code: stack overflow, bad function pointer or memory corruption.", "Increase the task stack, check callbacks, decode the backtrace."),
        (new Regex("Stack canary watchpoint triggered"), "A task overflowed its stack.", "Make large arrays static/global or increase the stack size."),
        (new Regex("invalid header: 0x[0-9a-f]+", RegexOptions.IgnoreCase), "The ESP32 found no valid program in flash, or booted in the wrong mode.", "Re-upload; check nothing holds GPIO0/GPIO2/GPIO12 in the wrong state at boot."),
        (new Regex("Failed to connect to ESP32.*(Timed out|Wrong boot mode)", RegexOptions.IgnoreCase), "The uploader could not put the ESP32 into download mode.", "Hold BOOT while uploading starts; try another USB cable/port; check the CP210x/CH340 driver."),
        (new Regex("stk500_(recv|getsync)\\(\\)", RegexOptions.IgnoreCase), "avrdude got no answer from the Arduino bootloader.", "Wrong board/port or (Nano) old bootloader; disconnect things on D0/D1; press reset just before upload."),
        (new Regex("ser_open\\(\\): can't open device", RegexOptions.IgnoreCase), "The serial port is busy or does not exist.", "Close other serial monitors; pick the right COM port."),
        (new Regex("rst cause:(2|4), boot mode:\\(3,\\d\\)"), "ESP8266 watchdog or exception reset while running.", "Avoid blocking code; add yield(); check the exception code above."),
        (new Regex("Exception \\((\\d+)\\)"), "ESP8266 CPU exception (28/29 = bad memory access, 3 = load/store error, 0 = illegal instruction).", "Decode with the ESP8266 exception decoder; check pointers and strings in flash."),
        (new Regex("Soft WDT reset", RegexOptions.IgnoreCase), "ESP8266 software watchdog: loop() blocked too long.", "Call yield()/delay(0) in long loops."),
        (new Regex("E \\(\\d+\\) wifi", RegexOptions.IgnoreCase), "ESP-IDF Wi-Fi error.", "Check SSID/password and signal; Wi-Fi bursts need a strong supply."),
        (new Regex("Sketch uses (\\d+) bytes \\((\\d+)%\\).*Global variables use (\\d+) bytes \\((\\d+)%\\)", RegexOptions.Singleline), "Flash and RAM usage after compiling.", "Above ~75% RAM on an AVR, expect instability: use F(\"...\") strings and smaller buffers."),
        (new Regex("Low memory available, stability problems may occur", RegexOptions.IgnoreCase), "RAM almost full on an AVR.", "Move strings to flash with F(), shrink arrays, avoid String concatenation."),
        (new Regex("TEST (\\S+) FAIL"), "A JARVIS self-test failed.", "See the detail on that line and the troubleshooting steps for that module.")
    };

    public static List<(string Line, string Meaning, string Fix)> Explain(string log)
    {
        List<(string, string, string)> list = new List<(string, string, string)>();
        (Regex, string, string)[] known = Known;
        for (int i = 0; i < known.Length; i++)
        {
            var (regex, item, item2) = known[i];
            foreach (Match item3 in regex.Matches(log))
            {
                list.Add(((item3.Value.Length > 160) ? item3.Value.Substring(0, 160) : item3.Value, item, item2));
                if (list.Count > 30)
                {
                    return list;
                }
            }
        }
        return list;
    }
}

public static class DatasheetReader
{
    public sealed record Page(int Number, string Text);

    public static readonly (string Section, string[] Headings)[] Sections = new (string, string[])[5]
    {
        ("Pinout", new string[6] { "pin configuration", "pin description", "pin assignment", "pinout", "pin functions", "terminal functions" }),
        ("Absolute maximum ratings", new string[2] { "absolute maximum ratings", "absolute maximum" }),
        ("Recommended operating conditions", new string[2] { "recommended operating conditions", "operating conditions" }),
        ("Electrical characteristics", new string[2] { "electrical characteristics", "dc characteristics" }),
        ("Typical application", new string[4] { "typical application", "application circuit", "application information", "typical circuit" })
    };

    public static List<Page> Pages(string path, int maxPages = 200)
    {
        PdfDocument? val = PdfDocument.Open(path);
        try
        {
            return (from p in val.GetPages().Take(maxPages)
                select new Page(p.Number, Regex.Replace(p.Text, "\\s+", " ").Trim())).ToList();
        }
        finally
        {
            ((IDisposable)val)?.Dispose();
        }
    }

    public static string Read(string path, string? question, int maxChars = 18000)
    {
        List<Page> list = Pages(path);
        if (list.Count == 0 || list.All((Page p) => p.Text.Length < 20))
        {
            return "This PDF has no text layer (scanned). It needs OCR; try a vendor PDF instead.";
        }
        StringBuilder stringBuilder = new StringBuilder($"Datasheet: {Path.GetFileName(path)} ({list.Count} pages)\n");
        (string, string[])[] sections = Sections;
        for (int num = 0; num < sections.Length; num++)
        {
            (string, string[]) tuple = sections[num];
            string item = tuple.Item1;
            string[] headings = tuple.Item2;
            Page? hit = list.FirstOrDefault((Page p) => headings.Any((string h) => p.Text.Contains(h, StringComparison.OrdinalIgnoreCase)));
            if ((object)hit != null)
            {
                int startIndex = (from h in headings
                    select hit.Text.IndexOf(h, StringComparison.OrdinalIgnoreCase) into i
                    where i >= 0
                    select i).Min();
                StringBuilder stringBuilder2 = stringBuilder;
                StringBuilder stringBuilder3 = stringBuilder2;
                StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(13, 3, stringBuilder2);
                handler.AppendLiteral("\n## ");
                handler.AppendFormatted(item);
                handler.AppendLiteral(" (page ");
                handler.AppendFormatted(hit.Number);
                handler.AppendLiteral(")\n");
                handler.AppendFormatted(Clip(hit.Text.Substring(startIndex), 1800));
                stringBuilder3.AppendLine(ref handler);
            }
        }
        if (question != null && question.Length > 0)
        {
            List<string> words = (from w in Regex.Split(question.ToLowerInvariant(), "[^a-z0-9.]+")
                where w.Length > 2
                select w).Distinct().ToList();
            List<(Page, int)> list2 = (from p in list
                select (p: p, score: words.Sum((string w) => Regex.Matches(p.Text.ToLowerInvariant(), Regex.Escape(w)).Count)) into x
                where x.score > 0
                orderby x.score descending
                select x).Take(3).ToList();
            if (list2.Count > 0)
            {
                StringBuilder stringBuilder2 = stringBuilder;
                StringBuilder stringBuilder4 = stringBuilder2;
                StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(28, 1, stringBuilder2);
                handler.AppendLiteral("\n## Pages most relevant to: ");
                handler.AppendFormatted(question);
                stringBuilder4.AppendLine(ref handler);
                foreach (var item3 in list2)
                {
                    Page item2 = item3.Item1;
                    stringBuilder2 = stringBuilder;
                    StringBuilder stringBuilder5 = stringBuilder2;
                    handler = new StringBuilder.AppendInterpolatedStringHandler(11, 2, stringBuilder2);
                    handler.AppendLiteral("\n### Page ");
                    handler.AppendFormatted(item2.Number);
                    handler.AppendLiteral("\n");
                    handler.AppendFormatted(Clip(item2.Text, 2500));
                    stringBuilder5.AppendLine(ref handler);
                }
            }
        }
        stringBuilder.AppendLine("\nCite page numbers in the answer. Values from datasheets beat the built-in knowledge base.");
        return Clip(stringBuilder.ToString(), maxChars);
    }

    private static string Clip(string s, int n)
    {
        return (s.Length <= n) ? s : (s.Substring(0, n) + " …");
    }
}
