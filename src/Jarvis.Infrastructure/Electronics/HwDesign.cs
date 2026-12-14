using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jarvis.Core.Tools;

namespace Jarvis.Infrastructure.Electronics;

/// <summary>
/// A hardware design ("jarvis.hw/v1"): the single source of truth for the schematic, wiring table, pin map, BOM,
/// power budget and generated firmware (FR-EF2), so they never disagree.
/// </summary>
public sealed class HwDesign
{
    public string Schema { get; set; } = "jarvis.hw/v1";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Board key of the controller (see <see cref="Electronics.Board"/>); set from the controller part.</summary>
    public string? Board { get; set; }
    public List<HwPower> Power { get; set; } = [];
    public List<HwPart> Parts { get; set; } = [];
    public List<HwNet> Nets { get; set; } = [];
    /// <summary>Controller pin map: what each pin does.</summary>
    public List<HwPin> Pins { get; set; } = [];
    /// <summary>FR-EC4: saved calculations whose results the design and code reuse.</summary>
    public List<HwCalc> Calculations { get; set; } = [];
    public List<string> Requirements { get; set; } = [];
    public string? Notes { get; set; }
    /// <summary>Phase 10: the robot's mechanics (sections 9.12–9.15), versioned with the electronics.</summary>
    public Robotics.RobotSpec? Robot { get; set; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static HwDesign Parse(string json)
    {
        try { return JsonSerializer.Deserialize<HwDesign>(json, Json) ?? new HwDesign(); }
        catch (JsonException ex) { throw new ToolException("The design is not valid JSON: " + ex.Message); }
    }

    public HwDesign Clone() => Parse(ToJson());

    public HwPart? Part(string reference) => Parts.FirstOrDefault(p => p.Ref.Equals(reference, StringComparison.OrdinalIgnoreCase));
    public HwNet? Net(string name) => Nets.FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The controller part (its knowledge-base entry has a board).</summary>
    public HwPart? Controller => Parts.FirstOrDefault(p => ComponentLibrary.Get(p.Part)?.Board is not null);
    public Board? BoardInfo => Electronics.Board.Get(Board ?? (Controller is { } c ? ComponentLibrary.Get(c.Part)?.Board : null));

    public IEnumerable<HwNet> NetsOf(string reference) => Nets.Where(n => n.Nodes.Any(x => HwNode.RefOf(x).Equals(reference, StringComparison.OrdinalIgnoreCase)));
    public HwNet? NetOfNode(string node) => Nets.FirstOrDefault(n => n.Nodes.Any(x => x.Equals(node, StringComparison.OrdinalIgnoreCase)));

    public static bool IsGround(string net) => Regex.IsMatch(net, @"^(gnd|0|ground|vss|gnd_\w+|\w+_gnd)$", RegexOptions.IgnoreCase);
}

public sealed class HwPower
{
    /// <summary>Rail/net name, e.g. BATT, VMOT, 5V, 3V3.</summary>
    public string Name { get; set; } = "";
    public double Voltage { get; set; }
    /// <summary>battery, regulator, usb, bench or mains.</summary>
    public string Kind { get; set; } = "regulator";
    /// <summary>For a regulator: the rail it is fed from.</summary>
    public string? From { get; set; }
    /// <summary>Part reference of the regulator or battery.</summary>
    public string? Part { get; set; }
    public double? MaxCurrentA { get; set; }
    public double? CapacityAh { get; set; }
    /// <summary>lipo, li-ion, nimh, alkaline, lead-acid.</summary>
    public string? Chemistry { get; set; }
    public int? Cells { get; set; }
    /// <summary>Linear regulator (heat = (Vin − Vout) × I).</summary>
    public bool Linear { get; set; }
}

public sealed class HwPart
{
    public string Ref { get; set; } = "";
    /// <summary>Knowledge-base key or alias (e.g. "esp32", "tb6612fng", "resistor"), or a free description.</summary>
    public string Part { get; set; } = "";
    public string? Value { get; set; }
    public string? Package { get; set; }
    public int Qty { get; set; } = 1;
    public double? Price { get; set; }
    public string? Supplier { get; set; }
    /// <summary>Supply rail this part draws from (for the power budget).</summary>
    public string? Rail { get; set; }
    public double? CurrentmA { get; set; }
    public double? PeakmA { get; set; }
    public string? Notes { get; set; }
    public Dictionary<string, string> Props { get; set; } = [];

    [JsonIgnore] public ComponentInfo? Info => ComponentLibrary.Get(Part);
    [JsonIgnore] public string DisplayName => Info?.Name ?? Part;
}

public sealed class HwNet
{
    public string Name { get; set; } = "";
    /// <summary>"REF.PIN" nodes, e.g. "U1.GPIO21", "R1.1", "M1.+".</summary>
    public List<string> Nodes { get; set; } = [];
    /// <summary>Wire gauge (AWG) for power wiring checks.</summary>
    public int? Awg { get; set; }
    public string? Color { get; set; }
}

public sealed class HwPin
{
    public string Pin { get; set; } = "";
    public string Function { get; set; } = "";
    public string? Net { get; set; }
    /// <summary>output, input, input_pullup, pwm, adc, dac, i2c, spi, uart, interrupt, servo.</summary>
    public string Mode { get; set; } = "output";
    /// <summary>The part it connects to.</summary>
    public string? Part { get; set; }
    /// <summary>Name used in generated code, e.g. PIN_MOTOR_L_PWM.</summary>
    public string? Symbol { get; set; }
}

public sealed class HwCalc
{
    public string Calculator { get; set; } = "";
    public Dictionary<string, string?> Inputs { get; set; } = [];
    public Dictionary<string, double> Results { get; set; } = [];
    public string? Note { get; set; }
    public DateTime SavedAt { get; set; } = DateTime.UtcNow;
}

public static partial class HwNode
{
    public static string RefOf(string node) => node.Split('.', 2)[0];
    public static string PinOf(string node) => node.Contains('.') ? node.Split('.', 2)[1] : "";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*\.[^\s.][^\s]*$")]
    public static partial Regex Valid();

    [GeneratedRegex(@"^[A-Za-z]+")]
    public static partial Regex Prefix();

    /// <summary>Reference-designator prefix by category (IEEE 315 / IPC practice).</summary>
    public static string RefPrefix(string part)
    {
        var info = ComponentLibrary.Get(part);
        var category = info?.Category ?? "";
        var key = info?.Key ?? part.ToLowerInvariant();
        if (key == "resistor" || key == "potentiometer") return key == "potentiometer" ? "RV" : "R";
        if (key.Contains("capacitor")) return "C";
        if (key == "inductor") return "L";
        if (key == "crystal") return "Y";
        if (key == "fuse") return "F";
        if (key == "led") return "D";
        if (key == "pushbutton") return "SW";
        if (key == "buzzer") return "BZ";
        if (key == "relay-module") return "K";
        return category switch
        {
            "diode" => "D",
            "transistor" => "Q",
            "battery" => "BT",
            "actuator" => "M",
            "isolation" => "U",
            _ => "U",
        };
    }
}

/// <summary>FR-ES3: edit operations the model (or the UI) applies to a design — "add a 100 µF capacitor across the motor supply".</summary>
public static class HwEdits
{
    public const string Help =
        "Operations (JSON array): " +
        "{\"op\":\"add_part\",\"part\":\"electrolytic-capacitor\",\"value\":\"100uF 16V\",\"ref\":\"C5\"?,\"rail\":\"VMOT\"?,\"connect\":{\"+\":\"VMOT\",\"-\":\"GND\"}?} · " +
        "{\"op\":\"remove_part\",\"ref\":\"R3\"} · {\"op\":\"update_part\",\"ref\":\"R1\",\"set\":{\"value\":\"220\"}} · " +
        "{\"op\":\"connect\",\"net\":\"SDA\",\"nodes\":[\"U1.GPIO21\",\"U3.SDA\"]} · {\"op\":\"disconnect\",\"node\":\"U3.SDA\"} · {\"op\":\"rename_net\",\"from\":\"N1\",\"to\":\"ECHO_5V\"} · " +
        "{\"op\":\"assign_pin\",\"pin\":\"GPIO25\",\"function\":\"Left motor PWM\",\"mode\":\"pwm\",\"net\":\"PWMA\",\"part\":\"U2\",\"symbol\":\"PIN_PWMA\"} · {\"op\":\"unassign_pin\",\"pin\":\"GPIO25\"} · " +
        "{\"op\":\"set_power\",\"name\":\"VMOT\",\"voltage\":7.4,\"kind\":\"battery\",\"capacityAh\":1.0,\"chemistry\":\"lipo\",\"cells\":2,\"maxCurrentA\":20} · {\"op\":\"remove_power\",\"name\":\"5V\"} · " +
        "{\"op\":\"set\",\"field\":\"description|name|notes|board\",\"value\":\"…\"} · {\"op\":\"add_requirement\",\"text\":\"…\"}";

    /// <summary>Applies operations to a copy; returns it and a human summary. Invalid operations throw with the reason.</summary>
    public static (HwDesign Design, List<string> Summary) Apply(HwDesign original, JsonArray ops)
    {
        var d = original.Clone();
        var summary = new List<string>();
        var n = 0;
        foreach (var node in ops)
        {
            n++;
            if (node is not JsonObject o) throw new ToolException($"Operation {n} is not an object.");
            string S(string k) => o[k]?.ToString() ?? throw new ToolException($"Operation {n} ({o["op"]}): '{k}' is required.");
            string? Os(string k) => o[k]?.ToString();
            switch (o["op"]?.ToString())
            {
                case "add_part":
                {
                    var part = S("part");
                    var reference = Os("ref") is { Length: > 0 } r ? r : NextRef(d, HwNode.RefPrefix(part));
                    if (d.Part(reference) is not null) throw new ToolException($"{reference} already exists.");
                    var p = new HwPart { Ref = reference, Part = part, Value = Os("value"), Package = Os("package"), Rail = Os("rail"), Notes = Os("notes"),
                        Qty = o["qty"] is JsonValue q && q.TryGetValue<int>(out var qi) ? Math.Max(1, qi) : 1,
                        Price = o["price"] is JsonValue pv && pv.TryGetValue<double>(out var pd) ? pd : null, Supplier = Os("supplier") };
                    if (o["currentmA"] is JsonValue cv && cv.TryGetValue<double>(out var cm)) p.CurrentmA = cm;
                    d.Parts.Add(p);
                    var wired = new List<string>();
                    if (o["connect"] is JsonObject conn)
                        foreach (var (pin, net) in conn) { Connect(d, net!.ToString(), $"{reference}.{pin}"); wired.Add($"{pin}→{net}"); }
                    if (ComponentLibrary.Get(part)?.Board is { } board) d.Board = board;
                    summary.Add($"Added {reference} ({p.DisplayName}{(p.Value is null ? "" : " " + p.Value)}){(wired.Count > 0 ? ": " + string.Join(", ", wired) : "")}");
                    break;
                }
                case "remove_part":
                {
                    var r = S("ref");
                    var p = d.Part(r) ?? throw new ToolException($"No part {r}.");
                    d.Parts.Remove(p);
                    foreach (var net in d.Nets) net.Nodes.RemoveAll(x => HwNode.RefOf(x).Equals(r, StringComparison.OrdinalIgnoreCase));
                    d.Nets.RemoveAll(x => x.Nodes.Count == 0);
                    d.Pins.RemoveAll(x => x.Part?.Equals(r, StringComparison.OrdinalIgnoreCase) == true && x.Net is not null && d.Net(x.Net) is null);
                    if (d.Controller is null) d.Board = null;
                    summary.Add($"Removed {r} ({p.DisplayName})");
                    break;
                }
                case "update_part":
                {
                    var r = S("ref");
                    var p = d.Part(r) ?? throw new ToolException($"No part {r}.");
                    if (o["set"] is not JsonObject set) throw new ToolException("update_part needs 'set'.");
                    foreach (var (k, v) in set)
                    {
                        var text = v?.ToString();
                        switch (k.ToLowerInvariant())
                        {
                            case "part": p.Part = text ?? p.Part; break;
                            case "value": p.Value = text; break;
                            case "package": p.Package = text; break;
                            case "rail": p.Rail = text; break;
                            case "notes": p.Notes = text; break;
                            case "supplier": p.Supplier = text; break;
                            case "qty": p.Qty = int.TryParse(text, out var q) ? Math.Max(1, q) : p.Qty; break;
                            case "price": p.Price = double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var pr) ? pr : null; break;
                            case "currentma": p.CurrentmA = double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var c) ? c : null; break;
                            case "peakma": p.PeakmA = double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var pk) ? pk : null; break;
                            default: p.Props[k] = text ?? ""; break;
                        }
                    }
                    summary.Add($"Updated {r}: {string.Join(", ", set.Select(kv => $"{kv.Key} = {kv.Value}"))}");
                    break;
                }
                case "connect":
                {
                    var net = S("net");
                    var nodes = o["nodes"] as JsonArray ?? throw new ToolException("connect needs 'nodes'.");
                    foreach (var x in nodes) Connect(d, net, x!.ToString());
                    summary.Add($"Connected {string.Join(", ", nodes)} to {net}");
                    break;
                }
                case "disconnect":
                {
                    var nodeName = S("node");
                    var removed = 0;
                    foreach (var net in d.Nets.Where(x => Os("net") is not { } only || x.Name.Equals(only, StringComparison.OrdinalIgnoreCase)))
                        removed += net.Nodes.RemoveAll(x => x.Equals(nodeName, StringComparison.OrdinalIgnoreCase));
                    if (removed == 0) throw new ToolException($"{nodeName} is not connected{(Os("net") is { } nn ? " to " + nn : "")}.");
                    d.Nets.RemoveAll(x => x.Nodes.Count == 0);
                    summary.Add($"Disconnected {nodeName}");
                    break;
                }
                case "rename_net":
                {
                    var from = d.Net(S("from")) ?? throw new ToolException($"No net {S("from")}.");
                    var to = S("to");
                    if (d.Net(to) is { } existing && existing != from)
                    {
                        existing.Nodes.AddRange(from.Nodes.Where(x => !existing.Nodes.Contains(x, StringComparer.OrdinalIgnoreCase)));
                        d.Nets.Remove(from);
                    }
                    else from.Name = to;
                    foreach (var pin in d.Pins.Where(p => p.Net?.Equals(S("from"), StringComparison.OrdinalIgnoreCase) == true)) pin.Net = to;
                    summary.Add($"Renamed net {S("from")} to {to}");
                    break;
                }
                case "assign_pin":
                {
                    var board = d.BoardInfo ?? throw new ToolException("Add a controller part (e.g. esp32, uno) before assigning pins.");
                    var pinName = S("pin");
                    var bp = board.Pin(pinName) ?? throw new ToolException($"{board.Name} has no pin '{pinName}'. Pins: {string.Join(", ", board.Pins.Select(p => p.Name))}.");
                    if (d.Pins.FirstOrDefault(p => p.Pin.Equals(bp.Name, StringComparison.OrdinalIgnoreCase)) is { } used && Os("replace") != "true")
                        throw new ToolException($"{bp.Name} is already used for '{used.Function}'. Unassign it first or pick another pin.");
                    d.Pins.RemoveAll(p => p.Pin.Equals(bp.Name, StringComparison.OrdinalIgnoreCase));
                    var pin = new HwPin { Pin = bp.Name, Function = S("function"), Mode = Os("mode") ?? "output", Net = Os("net"), Part = Os("part"), Symbol = Os("symbol") };
                    pin.Symbol ??= "PIN_" + Regex.Replace(pin.Function.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
                    d.Pins.Add(pin);
                    if (pin.Net is { Length: > 0 } net) Connect(d, net, $"{d.Controller!.Ref}.{bp.Name}");
                    summary.Add($"Pin {bp.Name}: {pin.Function} ({pin.Mode}){(pin.Net is null ? "" : " on net " + pin.Net)}");
                    break;
                }
                case "unassign_pin":
                {
                    var board = d.BoardInfo;
                    var name = board?.Pin(S("pin"))?.Name ?? S("pin");
                    if (d.Pins.RemoveAll(p => p.Pin.Equals(name, StringComparison.OrdinalIgnoreCase)) == 0) throw new ToolException($"{name} is not assigned.");
                    if (d.Controller is { } ctrl) foreach (var net in d.Nets) net.Nodes.RemoveAll(x => x.Equals($"{ctrl.Ref}.{name}", StringComparison.OrdinalIgnoreCase));
                    d.Nets.RemoveAll(x => x.Nodes.Count == 0);
                    summary.Add($"Freed pin {name}");
                    break;
                }
                case "set_power":
                {
                    var name = S("name");
                    var p = d.Power.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (p is null) d.Power.Add(p = new HwPower { Name = name });
                    double? Num(string k) => o[k] is JsonValue v && (v.TryGetValue<double>(out var x) || double.TryParse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture, out x)) ? x : null;
                    p.Voltage = Num("voltage") ?? p.Voltage;
                    p.Kind = Os("kind") ?? p.Kind;
                    p.From = Os("from") ?? p.From;
                    p.Part = Os("part") ?? p.Part;
                    p.MaxCurrentA = Num("maxCurrentA") ?? p.MaxCurrentA;
                    p.CapacityAh = Num("capacityAh") ?? p.CapacityAh;
                    p.Chemistry = Os("chemistry") ?? p.Chemistry;
                    p.Cells = Num("cells") is { } cells ? (int)cells : p.Cells;
                    if (o["linear"] is JsonValue lin && lin.TryGetValue<bool>(out var lb)) p.Linear = lb;
                    if (p.Voltage <= 0) throw new ToolException($"Rail {name} needs a voltage.");
                    summary.Add($"Power rail {name}: {p.Voltage} V {p.Kind}{(p.From is null ? "" : " from " + p.From)}");
                    break;
                }
                case "remove_power":
                    if (d.Power.RemoveAll(x => x.Name.Equals(S("name"), StringComparison.OrdinalIgnoreCase)) == 0) throw new ToolException($"No rail {S("name")}.");
                    summary.Add($"Removed rail {S("name")}");
                    break;
                case "set":
                    var value = Os("value");
                    switch (S("field").ToLowerInvariant())
                    {
                        case "name": d.Name = value ?? d.Name; break;
                        case "description": d.Description = value; break;
                        case "notes": d.Notes = value; break;
                        case "board": d.Board = value; break;
                        default: throw new ToolException("set: field must be name, description, notes or board.");
                    }
                    summary.Add($"Set {S("field")}");
                    break;
                case "add_requirement":
                    d.Requirements.Add(S("text"));
                    summary.Add("Added requirement");
                    break;
                case var other:
                    throw new ToolException($"Operation {n}: unknown op '{other}'. {Help}");
            }
        }
        return (d, summary);
    }

    public static void Connect(HwDesign d, string net, string node)
    {
        if (!HwNode.Valid().IsMatch(node)) throw new ToolException($"'{node}' must look like REF.PIN (e.g. U1.GPIO21, R3.1, M1.+).");
        var reference = HwNode.RefOf(node);
        if (d.Part(reference) is null) throw new ToolException($"No part {reference} (for node {node}). Add it first.");
        if (d.NetOfNode(node) is { } current && !current.Name.Equals(net, StringComparison.OrdinalIgnoreCase))
            throw new ToolException($"{node} is already on net {current.Name}. Disconnect it first, or rename/merge the nets.");
        var target = d.Net(net);
        if (target is null) d.Nets.Add(target = new HwNet { Name = net });
        if (!target.Nodes.Contains(node, StringComparer.OrdinalIgnoreCase)) target.Nodes.Add(node);
    }

    public static string NextRef(HwDesign d, string prefix)
    {
        var used = d.Parts.Select(p => p.Ref).Where(r => HwNode.Prefix().Match(r).Value.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(r => int.TryParse(r[prefix.Length..], out var i) ? i : 0).DefaultIfEmpty(0).Max();
        return prefix + (used + 1);
    }

    /// <summary>FR-ED10: what changed between two revisions.</summary>
    public static string Diff(HwDesign before, HwDesign after)
    {
        var sb = new StringBuilder();
        foreach (var p in after.Parts.Where(p => before.Part(p.Ref) is null)) sb.AppendLine($"+ part {p.Ref} {p.DisplayName} {p.Value}".TrimEnd());
        foreach (var p in before.Parts.Where(p => after.Part(p.Ref) is null)) sb.AppendLine($"− part {p.Ref} {p.DisplayName} {p.Value}".TrimEnd());
        foreach (var p in after.Parts)
        {
            if (before.Part(p.Ref) is not { } old) continue;
            var changes = new List<string>();
            if (old.Part != p.Part) changes.Add($"part {old.Part} → {p.Part}");
            if (old.Value != p.Value) changes.Add($"value {old.Value ?? "—"} → {p.Value ?? "—"}");
            if (old.Package != p.Package) changes.Add($"package {old.Package ?? "—"} → {p.Package ?? "—"}");
            if (old.Rail != p.Rail) changes.Add($"rail {old.Rail ?? "—"} → {p.Rail ?? "—"}");
            if (old.Qty != p.Qty) changes.Add($"qty {old.Qty} → {p.Qty}");
            if (changes.Count > 0) sb.AppendLine($"~ part {p.Ref}: {string.Join(", ", changes)}");
        }
        foreach (var net in after.Nets)
        {
            var old = before.Net(net.Name);
            if (old is null) { sb.AppendLine($"+ net {net.Name}: {string.Join(", ", net.Nodes)}"); continue; }
            var added = net.Nodes.Except(old.Nodes, StringComparer.OrdinalIgnoreCase).ToList();
            var removed = old.Nodes.Except(net.Nodes, StringComparer.OrdinalIgnoreCase).ToList();
            if (added.Count + removed.Count > 0)
                sb.AppendLine($"~ net {net.Name}:{(added.Count > 0 ? " +" + string.Join(", +", added) : "")}{(removed.Count > 0 ? " −" + string.Join(", −", removed) : "")}");
        }
        foreach (var net in before.Nets.Where(n => after.Net(n.Name) is null)) sb.AppendLine($"− net {net.Name}");
        foreach (var pin in after.Pins)
        {
            var old = before.Pins.FirstOrDefault(p => p.Pin == pin.Pin);
            if (old is null) sb.AppendLine($"+ pin {pin.Pin}: {pin.Function} ({pin.Mode})");
            else if (old.Function != pin.Function || old.Mode != pin.Mode || old.Net != pin.Net) sb.AppendLine($"~ pin {pin.Pin}: {old.Function} ({old.Mode}) → {pin.Function} ({pin.Mode})");
        }
        foreach (var pin in before.Pins.Where(p => after.Pins.All(x => x.Pin != p.Pin))) sb.AppendLine($"− pin {pin.Pin} ({pin.Function})");
        foreach (var r in after.Power)
        {
            var old = before.Power.FirstOrDefault(x => x.Name == r.Name);
            if (old is null) sb.AppendLine($"+ rail {r.Name} {r.Voltage} V {r.Kind}");
            else if (old.Voltage != r.Voltage || old.Kind != r.Kind || old.MaxCurrentA != r.MaxCurrentA || old.CapacityAh != r.CapacityAh) sb.AppendLine($"~ rail {r.Name}: {old.Voltage} V → {r.Voltage} V");
        }
        foreach (var r in before.Power.Where(p => after.Power.All(x => x.Name != p.Name))) sb.AppendLine($"− rail {r.Name}");
        if (before.Description != after.Description) sb.AppendLine("~ description changed");
        // Phase 10: the robot's mechanics.
        if (before.Robot is null && after.Robot is not null) sb.AppendLine($"+ robot mechanics ({after.Robot.Kind})");
        else if (before.Robot is not null && after.Robot is null) sb.AppendLine("− robot mechanics");
        else if (before.Robot is { } rb && after.Robot is { } ra && rb.ToJson() != ra.ToJson())
        {
            var changes = Robotics.RobotImprove.Changes(rb, ra);
            if (rb.Kind != ra.Kind) changes.Insert(0, $"kind {rb.Kind} → {ra.Kind}");
            if (Math.Abs(rb.PayloadKg - ra.PayloadKg) > 1e-9) changes.Add($"payload {rb.PayloadKg:0.###} → {ra.PayloadKg:0.###} kg");
            if (Math.Abs(rb.LengthM - ra.LengthM) > 1e-9 || Math.Abs(rb.WidthM - ra.WidthM) > 1e-9 || Math.Abs(rb.HeightM - ra.HeightM) > 1e-9) changes.Add("body size changed");
            sb.AppendLine("~ robot: " + (changes.Count > 0 ? string.Join("; ", changes.Distinct()) : "targets, terrain or other settings changed"));
        }
        return sb.Length == 0 ? "No changes." : sb.ToString().TrimEnd();
    }
}
