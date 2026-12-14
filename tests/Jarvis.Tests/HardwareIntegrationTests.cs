using System.ComponentModel;
using System.Text.Json.Nodes;
using Jarvis.Core.Entities;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Automation;
using Jarvis.Infrastructure.Electronics;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Jarvis.Tests;

/// <summary>PlatformIO / ngspice stand-in: records calls and returns canned output.</summary>
internal sealed class FakeToolchain : ISystemCommands
{
    public List<string> Runs { get; } = [];
    public bool NgspiceMissing { get; set; } = true;
    public string PioOutput { get; set; } = "Compiling .pio/build/esp32/src/main.cpp.o\nRAM:   [=         ]   6.7% (used 21980 bytes from 327680 bytes)\nFlash: [==        ]  20.1% (used 263425 bytes from 1310720 bytes)\n========== [SUCCESS] Took 9.1 seconds ==========";
    public int PioCode { get; set; }

    public Task<(int, string)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        Runs.Add($"{file} {string.Join(' ', args)}");
        if (file == "ngspice")
        {
            if (NgspiceMissing) throw new Win32Exception(2, "not found");
            return Task.FromResult((0, "Circuit: test\n\tNode                                  Voltage\n\t----                                  -------\n\tvbat_sense                           2.36\n\tvbat                                 7.4\n"));
        }
        return Task.FromResult((PioCode, PioOutput));
    }
}

internal sealed class FakeSerial : ISerialPorts
{
    public string Output { get; set; } = "";
    public List<(string Port, ResetStyle Reset)> Reads { get; } = [];
    public IReadOnlyList<string> List() => ["COM7"];
    public Task<string> ReadAsync(string port, int baud, TimeSpan duration, string? until, ResetStyle reset, CancellationToken ct)
    {
        Reads.Add((port, reset));
        return Task.FromResult(Output);
    }
}

public class HardwareIntegrationTests
{
    private static readonly ToolContext Ctx = new() { UserId = TaskHarness.User };

    private static async Task<(TaskHarness H, FakeToolchain Chain, FakeSerial Serial)> CreateAsync()
    {
        var chain = new FakeToolchain();
        var serial = new FakeSerial();
        var h = await TaskHarness.CreateAsync(configure: s => { s.AddSingleton<ISystemCommands>(chain); s.AddSingleton<ISerialPorts>(serial); });
        return (h, chain, serial);
    }

    private static ITool Tool(TaskHarness h, string name) => h.Services.GetServices<ITool>().Single(t => t.Name == name);
    private static HardwareService Hw(TaskHarness h) => h.Services.GetRequiredService<HardwareService>();

    [Fact]
    public async Task Projects_version_every_edit_diff_restore_and_keep_a_test_log()
    {
        var (h, _, _) = await CreateAsync();
        await using var _h = h;
        var hw = Hw(h);
        var p = await hw.CreateAsync(TaskHarness.User, "Racer", "line-follower", null);
        Assert.Equal("hardware/racer", p.Folder);
        Assert.True(File.Exists(h.WorkspaceFile("hardware/racer/design.json")));
        await Assert.ThrowsAsync<ToolException>(() => hw.CreateAsync(TaskHarness.User, "racer", null, null));

        var edit = await hw.EditAsync(TaskHarness.User, "Racer", JsonNode.Parse("""[{"op":"add_part","part":"led","ref":"D9"},{"op":"assign_pin","pin":"GPIO23","function":"Debug LED","mode":"output","net":"DBG"},{"op":"connect","net":"DBG","nodes":["D9.A"]}]""")!.AsArray(), "debug LED", default);
        Assert.Equal(2, edit.Version);
        Assert.Contains(edit.NewErrors, e => e.Contains("D9 has no series resistor"));
        var diff = await hw.DiffAsync(TaskHarness.User, p.Id, 1, 2);
        Assert.Contains("+ part D9 LED", diff);
        Assert.Equal(3, await hw.RestoreAsync(TaskHarness.User, p.Id, 1));
        Assert.DoesNotContain("D9", (await hw.DesignAsync(TaskHarness.User, "Racer")).Parts.Select(x => x.Ref));
        Assert.Equal(["restored version 1", "debug LED", "from template line-follower"], (await hw.RevisionsAsync(TaskHarness.User, p.Id)).Select(r => r.Note));

        await hw.AddTestLogAsync(TaskHarness.User, "Racer", new HardwareTestLog { Name = "TP1 VBAT", Expected = "7.4 V", Measured = "7.9 V", Pass = true });
        var log = await hw.TestLogAsync(TaskHarness.User, p.Id);
        Assert.Equal(3, Assert.Single(log).DesignVersion);
        await Assert.ThrowsAsync<ToolException>(() => hw.GetAsync("someone-else", p.Id.ToString()));
    }

    [Fact]
    public async Task Exports_write_every_file_and_the_report()
    {
        var (h, _, _) = await CreateAsync();
        await using var _h = h;
        var hw = Hw(h);
        await hw.CreateAsync(TaskHarness.User, "Arm", "robotic-arm", null);
        var r = await Tool(h, "elec_calc").ExecuteAsync(new JsonObject { ["calculator"] = "servo_torque", ["inputs"] = new JsonObject { ["load"] = "0.1kg", ["length"] = "15cm", ["rating"] = "9.4kg·cm" }, ["saveTo"] = "Arm" }, Ctx, default);
        Assert.Contains("Saved to project Arm (version 2)", r.Output);
        Assert.Equal(RiskLevel.Medium, Tool(h, "elec_calc").AssessRisk(new JsonObject { ["saveTo"] = "Arm" }));

        var files = await hw.ExportAsync(TaskHarness.User, "Arm", []);
        foreach (var f in new[] { "exports/schematic.svg", "exports/pinout.svg", "exports/bom.csv", "exports/bom.xlsx", "exports/netlist.net", "exports/circuit.cir", "exports/test-plan.md", "exports/report.md", "exports/report.docx", "firmware/diagram.json" })
        {
            Assert.Contains($"hardware/arm/{f}", files);
            Assert.True(new FileInfo(h.WorkspaceFile($"hardware/arm/{f}")).Length > 0, f);
        }
        var report = File.ReadAllText(h.WorkspaceFile("hardware/arm/exports/report.md"));
        Assert.Contains("## Bill of materials", report);
        Assert.Contains("servo_torque", report.ToLowerInvariant().Replace("servo torque at arm length", "servo_torque"));
        Assert.Contains("## Revision history", report);
    }

    [Fact]
    public async Task Tools_show_edit_with_preview_and_troubleshoot_with_the_design()
    {
        var (h, _, _) = await CreateAsync();
        await using var _h = h;
        await Tool(h, "hw_project_create").ExecuteAsync(new JsonObject { ["name"] = "Car", ["template"] = "bluetooth-car" }, Ctx, default);
        var edit = Tool(h, "hw_edit");
        var input = new JsonObject { ["project"] = "Car", ["ops"] = JsonNode.Parse("""[{"op":"add_part","part":"electrolytic-capacitor","value":"100uF 16V","connect":{"+":"5V","-":"GND"}}]""") };
        var preview = await edit.PreviewAsync(input, Ctx, default);
        Assert.Contains("+ part C2", preview);
        Assert.Contains("Saved version 2", (await edit.ExecuteAsync(input, Ctx, default)).Output);
        var bad = await edit.PreviewAsync(new JsonObject { ["project"] = "Car", ["ops"] = JsonNode.Parse("""[{"op":"remove_part","ref":"Z1"}]""") }, Ctx, default);
        Assert.Contains("this would fail: No part Z1", bad);

        foreach (var view in new[] { "summary", "pins", "bom", "wiring", "review", "testplan", "buildguide", "revisions", "diff", "report", "design" })
            Assert.False(string.IsNullOrWhiteSpace((await Tool(h, "hw_project_show").ExecuteAsync(new JsonObject { ["project"] = "Car", ["view"] = view }, Ctx, default)).Output), view);
        Assert.Contains("- Car (Arduino Uno", (await Tool(h, "hw_project_show").ExecuteAsync([], Ctx, default)).Output);

        var t = await Tool(h, "troubleshoot").ExecuteAsync(new JsonObject { ["symptom"] = "The Arduino resets every time the motors start", ["project"] = "Car" }, Ctx, default);
        Assert.Contains("### 1. Brown-out", t.Output);
        Assert.Contains("**Next measurement:**", t.Output);
        Assert.Contains("Car (Arduino", (await Tool(h, "hw_project_show").ExecuteAsync([], Ctx, default)).Output);

        var info = await Tool(h, "component_info").ExecuteAsync(new JsonObject { ["compare"] = new JsonArray("l298n", "tb6612") }, Ctx, default);
        Assert.Contains("| Logic level |", info.Output);
        var explain = await Tool(h, "serial_explain").ExecuteAsync(new JsonObject { ["log"] = "ets Jun  8 2016\nBrownout detector was triggered\nrst:0xc (SW_CPU_RESET),boot:0x13" }, Ctx, default);
        Assert.Contains("supply dropped", explain.Output);
        Assert.Contains("software restarted", explain.Output);
    }

    [Fact]
    public async Task Firmware_generates_builds_uploads_and_runs_hil_into_the_test_log()
    {
        var (h, chain, serial) = await CreateAsync();
        await using var _h = h;
        await Hw(h).CreateAsync(TaskHarness.User, "Bot", "line-follower", null);
        var gen = await Tool(h, "fw_generate").ExecuteAsync(new JsonObject { ["project"] = "Bot" }, Ctx, default);
        Assert.Contains("hardware/bot/firmware/include/pins.h", gen.Output);
        var main = h.WorkspaceFile("hardware/bot/firmware/src/main.cpp");
        File.WriteAllText(main, "// my code");
        await Tool(h, "fw_generate").ExecuteAsync(new JsonObject { ["project"] = "Bot" }, Ctx, default);
        Assert.Equal("// my code", File.ReadAllText(main)); // never overwritten
        Assert.Equal(RiskLevel.High, Tool(h, "fw_generate").AssessRisk(new JsonObject { ["overwriteMain"] = true }));

        var build = await Tool(h, "fw_build").ExecuteAsync(new JsonObject { ["project"] = "Bot" }, Ctx, default);
        Assert.Contains("Build OK (esp32). RAM 6.7% (21.5 KB of 320 KB) · Flash 20.1%", build.Output);
        Assert.EndsWith($"run -d {Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(main))!)} -e esp32", chain.Runs[^1]);
        Assert.Equal(RiskLevel.High, Tool(h, "fw_upload").Risk);

        chain.PioOutput = "src/main.cpp:12:5: error: 'foo' was not declared in this scope\n*** [.pio/build/esp32/src/main.cpp.o] Error 1";
        chain.PioCode = 1;
        var failed = await Tool(h, "fw_build").ExecuteAsync(new JsonObject { ["project"] = "Bot" }, Ctx, default);
        Assert.False(failed.Success);
        Assert.Contains("'foo' was not declared", failed.Output);

        chain.PioCode = 0;
        chain.PioOutput = "Uploading .pio/build/esp32_selftest/firmware.bin\nHash of data verified.";
        serial.Output = "SELFTEST START\nTEST i2c_u4 FAIL no answer\nTEST motor1 MANUAL U2 motor A should have turned\nTEST battery PASS 7.91 V (expected 6.6-8.5 V)\nSELFTEST DONE passed=1 failed=1 manual=1\n";
        var hil = await Tool(h, "hil_test").ExecuteAsync(new JsonObject { ["project"] = "Bot", ["port"] = "COM7" }, Ctx, default);
        Assert.False(hil.Success);
        Assert.Contains("| battery | PASS | 7.91 V", hil.Output);
        Assert.Contains("-e esp32_selftest -t upload --upload-port COM7", chain.Runs[^1]);
        Assert.Equal(ResetStyle.EspRts, serial.Reads.Single().Reset);
        var log = await Hw(h).TestLogAsync(TaskHarness.User, (await Hw(h).GetAsync(TaskHarness.User, "Bot")).Id);
        Assert.Equal(3, log.Count);
        Assert.Contains(log, l => l.Name == "battery" && l.Pass == true);
        Assert.Contains(log, l => l.Name == "i2c_u4" && l.Pass == false);
        Assert.Contains(log, l => l.Name == "motor1" && l.Pass == null);

        var ports = await Tool(h, "serial_read").ExecuteAsync([], Ctx, default);
        Assert.Contains("COM7", ports.Output);
        serial.Output = "Brownout detector was triggered\n";
        var read = await Tool(h, "serial_read").ExecuteAsync(new JsonObject { ["port"] = "COM7", ["seconds"] = 2 }, Ctx, default);
        Assert.True(read.Untrusted);
        Assert.Contains("supply dropped", read.Output);
    }

    [Fact]
    public async Task Spice_uses_ngspice_or_falls_back_and_compares_with_calculations()
    {
        var (h, chain, _) = await CreateAsync();
        await using var _h = h;
        await Hw(h).CreateAsync(TaskHarness.User, "Bot", "line-follower", null);
        var fallback = await Tool(h, "spice_sim").ExecuteAsync(new JsonObject { ["project"] = "Bot" }, Ctx, default);
        Assert.Contains("built-in DC solver", fallback.Output);
        Assert.Contains("| vbat_sense | 2.37 V |", fallback.Output); // 7.4 V × 4.7k / 14.7k
        chain.NgspiceMissing = false;
        var sim = await Tool(h, "spice_sim").ExecuteAsync(new JsonObject { ["project"] = "Bot" }, Ctx, default);
        Assert.Contains("(ngspice)", sim.Output);
        Assert.Contains("| VBAT_SENSE | 2.37 V | 2.36 V | -0.3% |", sim.Output);
        Assert.Contains("-b", chain.Runs[^1]);
    }

    [Fact]
    public async Task Datasheet_reader_finds_sections_with_page_numbers()
    {
        var (h, _, _) = await CreateAsync();
        await using var _h = h;
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var p1 = builder.AddPage(PageSize.A4);
        p1.AddText("XYZ123 Motor Driver. Pin Configuration: 1 VM, 2 AIN1, 3 AIN2", 10, new PdfPoint(25, 700), font);
        var p2 = builder.AddPage(PageSize.A4);
        p2.AddText("Absolute Maximum Ratings: supply voltage VM 15 V, output current 3.2 A peak", 10, new PdfPoint(25, 700), font);
        File.WriteAllBytes(h.WorkspaceFile("xyz123.pdf"), builder.Build());
        var r = await Tool(h, "datasheet_read").ExecuteAsync(new JsonObject { ["path"] = "xyz123.pdf", ["question"] = "maximum supply voltage" }, Ctx, default);
        Assert.True(r.Untrusted);
        Assert.Contains("## Pinout (page 1)", r.Output);
        Assert.Contains("## Absolute maximum ratings (page 2)", r.Output);
        Assert.Contains("### Page 2", r.Output);
    }

    [Fact]
    public async Task Assistant_proposes_ops_and_repairs_rule_errors()
    {
        var (h, _, _) = await CreateAsync();
        await using var _h = h;
        var design = HwTemplates.Get("line-follower")!.Build();
        // First reply wires an LED without a resistor; after the review feedback the model fixes it.
        h.Router.PlanReplies.Enqueue("""{"ops":[{"op":"add_part","part":"led","ref":"D5"},{"op":"assign_pin","pin":"GPIO23","function":"Status LED","mode":"output","net":"LED"},{"op":"connect","net":"LED","nodes":["D5.A"]},{"op":"connect","net":"GND","nodes":["D5.K"]}]}""");
        h.Router.PlanReplies.Enqueue("""{"ops":[{"op":"add_part","part":"led","ref":"D5"},{"op":"add_part","part":"resistor","ref":"R9","value":"100"},{"op":"assign_pin","pin":"GPIO23","function":"Status LED","mode":"output","net":"LED"},{"op":"connect","net":"LED","nodes":["R9.1"]},{"op":"connect","net":"LED_A","nodes":["R9.2","D5.A"]},{"op":"connect","net":"GND","nodes":["D5.K"]}],"notes":"100 Ω gives about 13 mA at 3.3 V"}""");
        var proposal = await h.Services.GetRequiredService<HardwareAssistant>().ProposeAsync(design, "add a status LED", Ctx, default);
        Assert.Equal(0, proposal.Review.Errors);
        Assert.Contains("+ part R9", proposal.Diff);
        Assert.Equal("100 Ω gives about 13 mA at 3.3 V", proposal.Notes);
        var second = h.Router.Requests.Where(r => r.TaskType == Jarvis.Core.Llm.LlmTaskType.Plan).Last();
        Assert.Contains("D5 has no series resistor", second.Messages[^1].Content);
        Assert.DoesNotContain(design.Parts, p => p.Ref == "D5"); // proposals never touch the original
    }

    /// <summary>Opt-in (JARVIS_PIO_TESTS=1 and PlatformIO on PATH): the generated firmware really compiles.</summary>
    [Theory]
    [InlineData("obstacle-avoider")]
    [InlineData("bluetooth-car")]
    [InlineData("robotic-arm")]
    [InlineData("line-follower")]
    [InlineData("self-balancing")]
    [InlineData("smart-home")]
    public async Task Generated_firmware_compiles_with_platformio(string template)
    {
        if (Environment.GetEnvironmentVariable("JARVIS_PIO_TESTS") != "1") return;
        if (template is "line-follower" or "self-balancing" or "smart-home" && Environment.GetEnvironmentVariable("JARVIS_PIO_ESP32") != "1") return;
        await using var h = await TaskHarness.CreateAsync();
        var hw = h.Services.GetRequiredService<HardwareService>();
        await hw.CreateAsync(TaskHarness.User, template, template, null);
        var fw = h.Services.GetRequiredService<FirmwareService>();
        await fw.GenerateAsync(TaskHarness.User, template);
        foreach (var selftest in new[] { false, true })
        {
            var r = await fw.BuildAsync(TaskHarness.User, template, selftest);
            Assert.True(r.Ok, $"{template} {(selftest ? "selftest" : "main")}:\n{string.Join("\n", r.Errors)}\n{r.OutputTail}");
            Assert.NotNull(r.Usage);
        }
    }
}
