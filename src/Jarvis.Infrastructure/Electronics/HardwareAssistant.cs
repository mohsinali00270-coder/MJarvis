using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Llm;
using System.Text.Json.Nodes;
using System.Text;

namespace Jarvis.Infrastructure.Electronics;

// Model-backed design drafting and changes (FR-ES3), checked by the design rules before they are shown.

public sealed record HwProposal(JsonArray Ops, IReadOnlyList<string> Summary, string Diff, HwDesign Result, ReviewResult Review, string? Notes, int Tokens);

public sealed class HardwareAssistant(IModelRouter router)
{
    private const string Rules = "Design rules: common GND for every module; motors/servos never powered from the controller's 5V/3V3 pins (own battery/buck rail); drivers between controller and motors; 5 V outputs into 3.3 V boards through a divider (1k/2k) or level shifter; LEDs with series resistors; flyback diodes on transistor-switched coils; bulk electrolytic (100–470 µF) across motor supplies; pull-ups on I²C; fuse at the battery; every controller signal wire has an assign_pin with a clear function. Use set_power for every supply rail (battery with capacityAh/chemistry/cells/maxCurrentA; regulators with from and maxCurrentA; the board's own regulator as linear). Use net names equal to rail names for supplies (VBAT, 5V, 3V3) and GND for ground.";

    public static string Catalog()
    {
        StringBuilder stringBuilder = new StringBuilder("Parts (use the key as \"part\"):\n");
        foreach (IGrouping<string, ComponentInfo> item in from c in ComponentLibrary.All
            group c by c.Category)
        {
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder3 = stringBuilder2;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(4, 2, stringBuilder2);
            handler.AppendLiteral("- ");
            handler.AppendFormatted(item.Key);
            handler.AppendLiteral(": ");
            handler.AppendFormatted(string.Join(", ", item.Select((ComponentInfo c) => c.Key + " (" + c.Name + ")")));
            stringBuilder3.AppendLine(ref handler);
        }
        stringBuilder.AppendLine("\nController pins (use these names in assign_pin and nodes like U1.GPIO21 / U1.D5):");
        foreach (Board item2 in Board.All)
        {
            StringBuilder stringBuilder2 = stringBuilder;
            StringBuilder stringBuilder4 = stringBuilder2;
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(31, 4, stringBuilder2);
            handler.AppendLiteral("- ");
            handler.AppendFormatted(item2.Key);
            handler.AppendLiteral(": ");
            handler.AppendFormatted(item2.LogicV);
            handler.AppendLiteral(" V logic; power pins ");
            handler.AppendFormatted(string.Join("/", item2.PowerPins));
            handler.AppendLiteral("; I/O ");
            handler.AppendFormatted(string.Join(" ", item2.Pins.Select((BoardPin p) => p.Name + (p.Has(PinCap.InputOnly) ? "(in)" : "") + (p.Has(PinCap.Pwm) ? "" : "(no-pwm)"))));
            stringBuilder4.AppendLine(ref handler);
        }
        stringBuilder.AppendLine("\nModule pin names: motor drivers TB6612 (VM VCC GND PWMA AIN1 AIN2 PWMB BIN1 BIN2 STBY AO1 AO2 BO1 BO2), L298N (VS GND 5V ENA IN1 IN2 ENB IN3 IN4 OUT1-OUT4), DRV8833 (VM GND AIN1 AIN2 BIN1 BIN2 AO1 AO2 BO1 BO2 nSLEEP); HC-SR04 (VCC TRIG ECHO GND); servos (VCC GND SIG); motors (+ -); I²C modules (VCC GND SDA SCL); two-pin parts (1 2); LEDs (A K); electrolytic (+ -); buck modules (IN+ IN- OUT+ OUT-) with IN- as GND; batteries (+ -); fuse (1 2).");
        return stringBuilder.ToString();
    }

    public Task<HwProposal> DraftAsync(string requirements, ToolContext ctx, CancellationToken ct)
    {
        return ProposeAsync(new HwDesign
        {
            Name = "draft",
            Description = requirements
        }, "Design this from scratch: " + requirements, ctx, ct, draft: true);
    }

    public async Task<HwProposal> ProposeAsync(HwDesign design, string instruction, ToolContext ctx, CancellationToken ct, bool draft = false)
    {
        string system = "You are an electronics engineer editing a hardware design through operations. Reply with ONE JSON object: {\"ops\":[...],\"notes\":\"short explanation of choices and anything the user must decide\"}.\nOperations (JSON array): {\"op\":\"add_part\",\"part\":\"electrolytic-capacitor\",\"value\":\"100uF 16V\",\"ref\":\"C5\"?,\"rail\":\"VMOT\"?,\"connect\":{\"+\":\"VMOT\",\"-\":\"GND\"}?} · {\"op\":\"remove_part\",\"ref\":\"R3\"} · {\"op\":\"update_part\",\"ref\":\"R1\",\"set\":{\"value\":\"220\"}} · {\"op\":\"connect\",\"net\":\"SDA\",\"nodes\":[\"U1.GPIO21\",\"U3.SDA\"]} · {\"op\":\"disconnect\",\"node\":\"U3.SDA\"} · {\"op\":\"rename_net\",\"from\":\"N1\",\"to\":\"ECHO_5V\"} · {\"op\":\"assign_pin\",\"pin\":\"GPIO25\",\"function\":\"Left motor PWM\",\"mode\":\"pwm\",\"net\":\"PWMA\",\"part\":\"U2\",\"symbol\":\"PIN_PWMA\"} · {\"op\":\"unassign_pin\",\"pin\":\"GPIO25\"} · {\"op\":\"set_power\",\"name\":\"VMOT\",\"voltage\":7.4,\"kind\":\"battery\",\"capacityAh\":1.0,\"chemistry\":\"lipo\",\"cells\":2,\"maxCurrentA\":20} · {\"op\":\"remove_power\",\"name\":\"5V\"} · {\"op\":\"set\",\"field\":\"description|name|notes|board\",\"value\":\"…\"} · {\"op\":\"add_requirement\",\"text\":\"…\"}\nDesign rules: common GND for every module; motors/servos never powered from the controller's 5V/3V3 pins (own battery/buck rail); drivers between controller and motors; 5 V outputs into 3.3 V boards through a divider (1k/2k) or level shifter; LEDs with series resistors; flyback diodes on transistor-switched coils; bulk electrolytic (100–470 µF) across motor supplies; pull-ups on I²C; fuse at the battery; every controller signal wire has an assign_pin with a clear function. Use set_power for every supply rail (battery with capacityAh/chemistry/cells/maxCurrentA; regulators with from and maxCurrentA; the board's own regulator as linear). Use net names equal to rail names for supplies (VBAT, 5V, 3V3) and GND for ground.\nNever invent part keys or pin names that are not in the catalog. Do not calculate values in your head: pick standard parts; JARVIS runs the calculators.\n\n" + Catalog();
        string user = (draft ? "" : ("Current design:\n```json\n" + design.ToJson() + "\n```\n\n")) + "Instruction: " + instruction;
        List<LlmMessage> messages = new List<LlmMessage>
        {
            LlmMessage.System(system),
            LlmMessage.User(user)
        };
        int tokens = 0;
        string? lastError = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            LlmCompletion r = await router.CompleteAsync(new LlmRequest
            {
                TaskType = LlmTaskType.Plan,
                PrivateMode = ctx.PrivateMode,
                RouteOverride = ctx.ModelRoute,
                Temperature = 0.1,
                MaxTokens = 6000,
                Messages = messages
            }, ct);
            tokens += r.Tokens;
            JsonObject? json = LlmExtensions.ExtractJsonObject(r.Text);
            JsonNode? jsonNode = json?["ops"];
            if (!(jsonNode is JsonArray ops))
            {
                lastError = "Reply with a JSON object that has an \"ops\" array.";
            }
            else
            {
                try
                {
                    (HwDesign, List<string>) tuple = HwEdits.Apply(design, ops);
                    HwDesign result = tuple.Item1;
                    List<string> summary = tuple.Item2;
                    ReviewResult review = DesignReview.Run(result);
                    List<Finding> errors = review.Findings.Where((Finding f) => f.Severity == Severity.Error && f.Rule != "mains").ToList();
                    if (errors.Count == 0 || attempt == 2)
                    {
                        return new HwProposal((JsonArray)ops.DeepClone(), summary, HwEdits.Diff(design, result), result, review, json["notes"]?.ToString(), tokens);
                    }
                    lastError = "The design check found errors. Send the complete corrected ops list (all operations, not a patch):\n- " + string.Join("\n- ", errors.Select((Finding e) => e.Message + " → " + e.Fix));
                }
                catch (ToolException ex)
                {
                    ToolException ex2 = ex;
                    lastError = "An operation failed: " + ex2.Message + " Send the complete corrected ops list.";
                }
            }
            messages.Add(LlmMessage.Assistant(r.Text));
            messages.Add(LlmMessage.User(lastError));
        }
        throw new ToolException("Could not produce a valid design change: " + lastError);
    }
}
