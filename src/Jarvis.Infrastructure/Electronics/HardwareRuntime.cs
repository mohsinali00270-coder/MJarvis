using System.Globalization;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Electronics;

public sealed class ElectronicsOptions
{
    /// <summary>PlatformIO CLI (pip install platformio).</summary>
    public string PioPath { get; set; } = "pio";
    /// <summary>ngspice batch binary (ngspice_con on Windows builds).</summary>
    public string NgspicePath { get; set; } = "ngspice";
    public int SerialReadSeconds { get; set; } = 10;
    public int HilTimeoutSeconds { get; set; } = 90;
}

/// <summary>USB serial ports; replaced in tests.</summary>
public interface ISerialPorts
{
    IReadOnlyList<string> List();
    /// <summary>Reads text for up to <paramref name="duration"/> or until <paramref name="until"/> appears. Optionally resets the board first.</summary>
    Task<string> ReadAsync(string port, int baud, TimeSpan duration, string? until, ResetStyle reset, CancellationToken ct);
}

public enum ResetStyle { None, Dtr, EspRts }

public sealed class SystemSerialPorts : ISerialPorts
{
    public IReadOnlyList<string> List() => SerialPort.GetPortNames().Distinct().OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

    public async Task<string> ReadAsync(string port, int baud, TimeSpan duration, string? until, ResetStyle reset, CancellationToken ct)
    {
        using var sp = new SerialPort(port, baud) { ReadTimeout = 200, Encoding = Encoding.UTF8, DtrEnable = false, RtsEnable = false };
        try { sp.Open(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            throw new ToolException($"Cannot open {port}: {ex.Message} (is the serial monitor or upload still running?)");
        }
        switch (reset)
        {
            case ResetStyle.EspRts: // EN low via RTS, IO0 left high (DTR off): normal boot
                sp.RtsEnable = true; await Task.Delay(120, ct); sp.RtsEnable = false; break;
            case ResetStyle.Dtr: // AVR auto-reset capacitor on DTR
                sp.DtrEnable = true; await Task.Delay(120, ct); sp.DtrEnable = false; break;
        }
        var sb = new StringBuilder();
        var end = DateTime.UtcNow + duration;
        var buffer = new byte[4096];
        while (DateTime.UtcNow < end && !ct.IsCancellationRequested)
        {
            try
            {
                var n = sp.BaseStream.ReadAsync(buffer, 0, buffer.Length, ct);
                var done = await Task.WhenAny(n, Task.Delay(250, ct));
                if (done == n && n.Result > 0) sb.Append(Encoding.UTF8.GetString(buffer, 0, n.Result));
            }
            catch (TimeoutException) { }
            catch (IOException ex) { sb.AppendLine($"[serial error: {ex.Message}]"); break; }
            if (until is not null && sb.ToString().Contains(until, StringComparison.Ordinal)) break;
            if (sb.Length > 200_000) break;
        }
        return sb.ToString();
    }
}

public sealed record BuildResult(bool Ok, string Env, string? Usage, IReadOnlyList<string> Errors, string OutputTail);
public sealed record HilResult(bool Ok, IReadOnlyList<Firmware.TestLine> Lines, bool Completed, string Serial, BuildResult Upload);

/// <summary>FR-EF7/ET9: writes the PlatformIO project, builds and uploads with the PlatformIO CLI, and runs hardware-in-the-loop self-tests.</summary>
public sealed class FirmwareService(HardwareService hardware, ISystemCommands commands, ISerialPorts serial, IOptionsMonitor<ElectronicsOptions> options)
{
    public static string FirmwareDir(HardwareService hw, HardwareProject p) => Path.Combine(hw.FolderPath(p), "firmware");

    /// <summary>pins.h, selftest.cpp and platformio.ini are regenerated; main.cpp is written only once so your code is never overwritten.</summary>
    public async Task<List<string>> GenerateAsync(string userId, string project, bool overwriteMain = false, CancellationToken ct = default)
    {
        var p = await hardware.GetAsync(userId, project, ct);
        var d = HwDesign.Parse(p.DesignJson);
        var b = d.BoardInfo ?? throw new ToolException("Add a controller to the design first.");
        var dir = FirmwareDir(hardware, p);
        var written = new List<string>();
        void Write(string rel, string text)
        {
            var full = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
            written.Add($"{p.Folder}/firmware/{rel.Replace('\\', '/')}");
        }
        if (b.Language == "python")
        {
            Write("pins.py", Firmware.PinsPython(d));
            return written;
        }
        Write("platformio.ini", Firmware.PlatformIoIni(d));
        Write(Path.Combine("include", "pins.h"), Firmware.PinsHeader(d));
        Write(Path.Combine("src", "selftest.cpp"), Firmware.SelfTest(d));
        var main = Path.Combine(dir, "src", "main.cpp");
        if (overwriteMain || !File.Exists(main)) Write(Path.Combine("src", "main.cpp"), Firmware.StarterApp(d));
        if (b.Wokwi is not null)
        {
            Write("diagram.json", HwExports.WokwiDiagram(d).Json);
            Write("wokwi.toml", HwExports.WokwiToml(d));
        }
        return written;
    }

    private async Task<(int Code, string Output)> PioAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        try { return await commands.RunAsync(options.CurrentValue.PioPath, args, ct); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ToolException("PlatformIO is not installed (or not on PATH). Install it with `pip install platformio`, or set Jarvis:Electronics:PioPath.");
        }
    }

    public async Task<BuildResult> BuildAsync(string userId, string project, bool selftest, CancellationToken ct = default)
    {
        var p = await hardware.GetAsync(userId, project, ct);
        var env = Env(p, selftest);
        var dir = FirmwareDir(hardware, p);
        if (!File.Exists(Path.Combine(dir, "platformio.ini"))) await GenerateAsync(userId, project, ct: ct);
        var (code, output) = await PioAsync(["run", "-d", dir, "-e", env], ct);
        return new BuildResult(code == 0, env, Firmware.UsageSummary(output), Firmware.CompileErrors(output).ToList(), Tail(output));
    }

    public async Task<BuildResult> UploadAsync(string userId, string project, bool selftest, string? port, CancellationToken ct = default)
    {
        var p = await hardware.GetAsync(userId, project, ct);
        var env = Env(p, selftest);
        var dir = FirmwareDir(hardware, p);
        if (!File.Exists(Path.Combine(dir, "platformio.ini"))) await GenerateAsync(userId, project, ct: ct);
        var args = new List<string> { "run", "-d", dir, "-e", env, "-t", "upload" };
        if (port is { Length: > 0 }) { args.Add("--upload-port"); args.Add(port); }
        var (code, output) = await PioAsync(args, ct);
        return new BuildResult(code == 0, env, Firmware.UsageSummary(output), Firmware.CompileErrors(output).ToList(), Tail(output));
    }

    public async Task<string> ReadSerialAsync(string port, int baud, int seconds, string? until, bool reset, string? boardKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(port))
            throw new ToolException($"Give the serial port. Available: {(serial.List() is { Count: > 0 } l ? string.Join(", ", l) : "none found — is the board plugged in and its USB driver (CH340/CP210x) installed?")}");
        return await serial.ReadAsync(port, baud, TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 120)), until, reset ? Reset(boardKey) : ResetStyle.None, ct);
    }

    public IReadOnlyList<string> Ports() => serial.List();

    /// <summary>FR-ET9: upload the self-test, read its results and record each one in the project's test log.</summary>
    public async Task<HilResult> HilAsync(string userId, string project, string port, CancellationToken ct = default)
    {
        await GenerateAsync(userId, project, ct: ct);
        var upload = await UploadAsync(userId, project, selftest: true, port, ct);
        if (!upload.Ok) return new HilResult(false, [], false, "", upload);
        var p = await hardware.GetAsync(userId, project, ct);
        var board = HwDesign.Parse(p.DesignJson).Board;
        var text = await serial.ReadAsync(port, 115200, TimeSpan.FromSeconds(options.CurrentValue.HilTimeoutSeconds), Firmware.DoneLine, Reset(board), ct);
        var (lines, done) = Firmware.ParseResults(text);
        foreach (var l in lines)
            await hardware.AddTestLogAsync(userId, project, new HardwareTestLog
            {
                Kind = "test", Name = l.Name, Measured = Clip(l.Detail, 200), Pass = l.Status switch { "PASS" => true, "FAIL" => false, _ => null },
                Notes = l.Status == "MANUAL" ? "check by eye: " + Clip(l.Detail, 400) : "hardware-in-the-loop self-test",
            }, ct);
        return new HilResult(done && lines.All(l => l.Status != "FAIL"), lines, done, Clip(text, 20_000), upload);
    }

    private static ResetStyle Reset(string? boardKey) => boardKey is "esp32" or "esp8266" ? ResetStyle.EspRts : boardKey is "uno" or "nano" or "mega" ? ResetStyle.Dtr : ResetStyle.None;

    private static string Env(HardwareProject p, bool selftest)
    {
        var b = HwDesign.Parse(p.DesignJson).BoardInfo ?? throw new ToolException("The design has no controller.");
        if (b.Language == "python") throw new ToolException($"{b.Name} runs Python: copy firmware/pins.py and your script to the Pi instead of building.");
        return selftest ? b.Key + "_selftest" : b.Key;
    }

    private static string Tail(string s) { var lines = s.Split('\n'); return string.Join('\n', lines.TakeLast(25)); }
    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n];
}

/// <summary>FR-SIM1/SIM5: runs ngspice in batch mode; without ngspice, DC networks are solved with the built-in Kirchhoff solver.</summary>
public sealed partial class SpiceRunner(ISystemCommands commands, IOptionsMonitor<ElectronicsOptions> options, JarvisPaths paths)
{
    public sealed record SimResult(string Engine, IReadOnlyDictionary<string, double> Values, string Log, IReadOnlyList<string> Notes);

    [GeneratedRegex(@"^\s*(?:v\()?([A-Za-z0-9_#\.:]+)\)?\s+([-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)\s*$", RegexOptions.Multiline)]
    private static partial Regex OpLine();

    public async Task<SimResult> RunAsync(string netlist, CancellationToken ct)
    {
        var dir = Path.Combine(paths.DataDirectory, "spice");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{Guid.NewGuid():N}.cir");
        await File.WriteAllTextAsync(file, netlist.Contains(".end", StringComparison.OrdinalIgnoreCase) ? netlist : netlist + "\n.op\n.end\n", ct);
        try
        {
            var (code, output) = await commands.RunAsync(options.CurrentValue.NgspicePath, ["-b", file], ct);
            if (code != 0 && !output.Contains("Node", StringComparison.OrdinalIgnoreCase)) throw new ToolException("ngspice failed:\n" + string.Join('\n', output.Split('\n').TakeLast(15)));
            var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in OpLine().Matches(output))
                if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !m.Groups[1].Value.All(char.IsDigit))
                    values[m.Groups[1].Value] = v;
            return new SimResult("ngspice", values, string.Join('\n', output.Split('\n').TakeLast(60)), []);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Fallback(netlist);
        }
        finally { try { File.Delete(file); } catch (IOException) { } }
    }

    /// <summary>DC operating point with the built-in solver: capacitors open, inductors shorted, diodes and other parts left out.</summary>
    public static SimResult Fallback(string netlist)
    {
        var notes = new List<string> { "ngspice is not installed (or not on PATH): solved the DC operating point with JARVIS's Kirchhoff solver. Install ngspice for transient/AC analysis." };
        var lines = new List<string>();
        foreach (var raw in netlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('*') || line.StartsWith('.')) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (char.ToUpperInvariant(line[0]))
            {
                case 'R' or 'V' or 'I':
                    lines.Add(string.Join(' ', parts[0], parts[1], parts[2], parts.Length > 4 && parts[3].Equals("DC", StringComparison.OrdinalIgnoreCase) ? parts[4] : parts[3]));
                    break;
                case 'L': lines.Add($"R{parts[0]} {parts[1]} {parts[2]} 1u"); break;
                case 'C': break;
                default: notes.Add($"{parts[0]} left out (non-linear or unsupported in the DC solver)."); break;
            }
        }
        var s = CircuitSolver.Solve(CircuitSolver.Parse(string.Join('\n', lines)));
        return new SimResult("built-in DC solver", s.NodeVoltages.ToDictionary(k => k.Key, k => k.Value), CircuitSolver.Describe(s), notes);
    }
}
