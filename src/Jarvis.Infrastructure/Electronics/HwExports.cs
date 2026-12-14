using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Electronics;

public sealed record BomLine(string Refs, string Part, string? Value, string? Package, int Qty, double? UnitPrice, string Supplier)
{
    public double? Total => UnitPrice * Qty;
}

public sealed record WireRow(string From, string To, string Net, string Colour);

/// <summary>Section 9.4: BOM, wiring table, pinout, block diagram, schematic (SVG), KiCad and SPICE netlists, Wokwi diagram.</summary>
public static partial class HwExports
{
    // ======================= BOM (FR-ED9, FR-EP3) =======================

    public static List<BomLine> Bom(HwDesign d) =>
        d.Parts.GroupBy(p => (p.DisplayName, p.Value, p.Package))
            .Select(g =>
            {
                var first = g.First();
                var price = first.Price ?? first.Info?.Price;
                var query = WebUtility.UrlEncode($"{first.DisplayName} {first.Value}".Trim());
                return new BomLine(string.Join(", ", g.Select(p => p.Ref).OrderBy(r => r, StringComparer.Ordinal)), g.Key.DisplayName, g.Key.Value, g.Key.Package,
                    g.Sum(p => p.Qty), price, first.Supplier ?? $"https://octopart.com/search?q={query}");
            })
            .OrderBy(l => RefOrder(l.Refs)).ToList();

    private static string RefOrder(string refs) => (HwNode.Prefix().Match(refs).Value switch { "U" => "0", "M" => "1", "Q" => "2", "D" => "3", "R" => "4", "C" => "5", _ => "6" }) + refs;

    public static List<List<string>> BomRows(HwDesign d)
    {
        var rows = new List<List<string>> { new() { "Refs", "Part", "Value", "Package", "Qty", "Unit price (USD, est.)", "Total", "Supplier / search" } };
        foreach (var l in Bom(d))
            rows.Add([l.Refs, l.Part, l.Value ?? "", l.Package ?? "", l.Qty.ToString(), l.UnitPrice?.ToString("0.00", CultureInfo.InvariantCulture) ?? "", l.Total?.ToString("0.00", CultureInfo.InvariantCulture) ?? "", l.Supplier]);
        var total = Bom(d).Sum(l => l.Total ?? 0);
        rows.Add(["", "Estimated total", "", "", "", "", total.ToString("0.00", CultureInfo.InvariantCulture), "prices are rough estimates; check suppliers"]);
        return rows;
    }

    public static string BomCsv(HwDesign d) => Tools.DocCreateTool.ToCsv(BomRows(d));

    public static string BomMarkdown(HwDesign d)
    {
        var lines = Bom(d);
        var sb = new StringBuilder("| Refs | Part | Value | Package | Qty | Unit | Total |\n|---|---|---|---|---|---|---|\n");
        foreach (var l in lines) sb.AppendLine($"| {l.Refs} | {l.Part} | {l.Value} | {l.Package} | {l.Qty} | {(l.UnitPrice is { } u ? $"${u:0.00}" : "?")} | {(l.Total is { } t ? $"${t:0.00}" : "?")} |");
        sb.AppendLine($"\n**Estimated total: ${lines.Sum(l => l.Total ?? 0):0.00}** ({lines.Count(l => l.UnitPrice is null)} line(s) without a price). Prices are rough estimates.");
        return sb.ToString();
    }

    // ======================= Wiring table (FR-ES5) =======================

    private static readonly string[] SignalColours = ["yellow", "green", "blue", "white", "purple", "grey", "brown", "pink"];

    public static string WireColour(HwDesign d, HwNet net, int index)
    {
        if (net.Color is { Length: > 0 } c) return c;
        if (HwDesign.IsGround(net.Name)) return "black";
        if (d.Power.Any(p => p.Name.Equals(net.Name, StringComparison.OrdinalIgnoreCase)) || Regex.IsMatch(net.Name, @"^(\d+v\d*|vcc|vin|vbat|batt|vmot|vm|3v3)$", RegexOptions.IgnoreCase))
            return Regex.IsMatch(net.Name, "3v3|3\\.3", RegexOptions.IgnoreCase) ? "orange" : "red";
        return SignalColours[index % SignalColours.Length];
    }

    /// <summary>Pin-to-pin connections: each net is wired from its controller pin (or first node) to every other node.</summary>
    public static List<WireRow> Wiring(HwDesign d)
    {
        var rows = new List<WireRow>();
        var ctrl = d.Controller?.Ref;
        var i = 0;
        foreach (var net in d.Nets.Where(n => n.Nodes.Count > 1).OrderBy(n => HwDesign.IsGround(n.Name) ? 2 : d.Power.Any(p => p.Name == n.Name) ? 1 : 0).ThenBy(n => n.Name))
        {
            var colour = WireColour(d, net, i++);
            var hub = net.Nodes.FirstOrDefault(x => HwNode.RefOf(x) == ctrl) ?? net.Nodes[0];
            foreach (var node in net.Nodes.Where(x => x != hub)) rows.Add(new WireRow(hub, node, net.Name, colour));
        }
        return rows;
    }

    public static string WiringMarkdown(HwDesign d)
    {
        var sb = new StringBuilder("| From | To | Net | Wire |\n|---|---|---|---|\n");
        foreach (var w in Wiring(d)) sb.AppendLine($"| {Describe(d, w.From)} | {Describe(d, w.To)} | {w.Net} | {w.Colour} |");
        sb.AppendLine("\nColours: black = GND, red = power, orange = 3.3 V, other colours = signals. Turn the power off while wiring.");
        return sb.ToString();
    }

    private static string Describe(HwDesign d, string node) => d.Part(HwNode.RefOf(node)) is { } p ? $"{node} ({p.DisplayName})" : node;

    // ======================= Pin map / pinout (FR-ES6) =======================

    public static string PinMapMarkdown(HwDesign d)
    {
        var board = d.BoardInfo;
        if (board is null) return "No controller in the design.";
        var sb = new StringBuilder($"**{board.Name}** · logic {board.LogicV} V · {board.PinMaxmA:0} mA per pin\n\n| Pin | Function | Mode | Net | Code name | Notes |\n|---|---|---|---|---|---|\n");
        foreach (var p in d.Pins.OrderBy(p => board.Pin(p.Pin)?.Number ?? 999))
        {
            var bp = board.Pin(p.Pin);
            sb.AppendLine($"| {p.Pin} | {p.Function} | {p.Mode} | {p.Net} | `{p.Symbol}` = {(bp is null ? "?" : board.CodeName(bp))} | {bp?.Note} |");
        }
        var free = board.Pins.Where(bp => d.Pins.All(p => !p.Pin.Equals(bp.Name, StringComparison.OrdinalIgnoreCase)) && !bp.Has(PinCap.Reserved)).Select(bp => bp.Name);
        sb.AppendLine($"\nFree pins: {string.Join(", ", free)}");
        return sb.ToString();
    }

    public static string PinoutSvg(HwDesign d)
    {
        var board = d.BoardInfo;
        if (board is null) return Svg(400, 60, "<text x='10' y='35'>No controller in the design</text>");
        var pins = board.Pins;
        var half = (pins.Count + 1) / 2;
        const int rowH = 22, top = 60, boxW = 160, labelW = 230;
        var height = top + half * rowH + 30;
        var width = labelW * 2 + boxW + 40;
        var x0 = labelW + 20;
        var sb = new StringBuilder();
        sb.Append($"<text x='{width / 2}' y='26' text-anchor='middle' class='t'>{X(board.Name)} — pin map</text>");
        sb.Append($"<rect x='{x0}' y='{top - 14}' width='{boxW}' height='{half * rowH + 8}' rx='8' class='board'/>");
        for (var i = 0; i < pins.Count; i++)
        {
            var bp = pins[i];
            var left = i < half;
            var y = top + (left ? i : i - half) * rowH;
            var use = d.Pins.FirstOrDefault(p => p.Pin.Equals(bp.Name, StringComparison.OrdinalIgnoreCase));
            var cls = use is null ? (bp.Has(PinCap.Reserved) ? "res" : "free") : "m-" + Regex.Replace(use.Mode, "[^a-z_]", "");
            var px = left ? x0 : x0 + boxW;
            sb.Append($"<line x1='{px}' y1='{y}' x2='{(left ? px - 14 : px + 14)}' y2='{y}' class='stub'/>");
            sb.Append($"<text x='{(left ? x0 + 8 : x0 + boxW - 8)}' y='{y + 4}' text-anchor='{(left ? "start" : "end")}' class='pn'>{X(bp.Name)}</text>");
            var label = use is null ? (bp.Has(PinCap.Reserved) ? "reserved" : "") : $"{use.Function} ({use.Mode})";
            if (label.Length > 0)
                sb.Append($"<text x='{(left ? px - 20 : px + 20)}' y='{y + 4}' text-anchor='{(left ? "end" : "start")}' class='{cls}'>{X(label)}</text>");
        }
        return Svg(width, height, sb.ToString(),
            ".t{font:600 15px sans-serif;fill:#222}.board{fill:#1f5f99;stroke:#123}.pn{font:11px monospace;fill:#fff}.stub{stroke:#999;stroke-width:3}" +
            "text{font:12px sans-serif}.free{fill:#888}.res{fill:#b55}.m-output,.m-pwm,.m-servo{fill:#0a7d3b}.m-input,.m-input_pullup,.m-interrupt,.m-adc{fill:#1d4ed8}.m-i2c,.m-spi,.m-uart{fill:#8a3ffc}.m-dac{fill:#b45309}");
    }

    // ======================= Block diagram (FR-ES4) =======================

    public static string BlockDiagramMermaid(HwDesign d)
    {
        string Group(HwPart p) => p.Info?.Category switch
        {
            "controller" => "Controller",
            "battery" or "power" => "Power",
            "sensor" => "Sensors",
            "motor-driver" or "actuator" => "Actuators",
            "communication" => "Communication",
            "display" => "User interface",
            "switch" => "User interface",
            _ => "",
        };
        var sb = new StringBuilder("flowchart LR\n");
        foreach (var g in d.Parts.Where(p => Group(p).Length > 0).GroupBy(Group))
        {
            sb.AppendLine($"  subgraph {Id(g.Key)}[\"{g.Key}\"]");
            foreach (var p in g) sb.AppendLine($"    {Id(p.Ref)}[\"{p.Ref}: {Q(p.DisplayName)}\"]");
            sb.AppendLine("  end");
        }
        var shown = d.Parts.Where(p => Group(p).Length > 0).Select(p => p.Ref).ToHashSet();
        foreach (var r in d.Power)
        {
            sb.AppendLine($"  {Id("rail_" + r.Name)}((\"{r.Name} {r.Voltage:0.##} V\"))");
            if (r.Part is { } src && shown.Contains(src)) sb.AppendLine($"  {Id(src)} -.-> {Id("rail_" + r.Name)}");
            if (r.From is { } from) sb.AppendLine($"  {Id("rail_" + from)} -.-> {Id("rail_" + r.Name)}");
            foreach (var p in d.Parts.Where(p => shown.Contains(p.Ref) && (p.Rail == r.Name || d.Net(r.Name)?.Nodes.Any(x => HwNode.RefOf(x) == p.Ref) == true) && p.Ref != r.Part))
                sb.AppendLine($"  {Id("rail_" + r.Name)} -.-> {Id(p.Ref)}");
        }
        var ctrl = d.Controller;
        if (ctrl is not null)
        {
            var links = new Dictionary<string, List<string>>();
            foreach (var pin in d.Pins)
                foreach (var other in Reach(d, pin.Net).Where(r => r != ctrl.Ref && shown.Contains(r)))
                    (links.TryGetValue(other, out var l) ? l : links[other] = []).Add(pin.Function);
            foreach (var (other, functions) in links)
                sb.AppendLine($"  {Id(ctrl.Ref)} -- \"{Q(string.Join(", ", functions.Distinct().Take(3)))}{(functions.Count > 3 ? "…" : "")}\" --> {Id(other)}");
        }
        return sb.ToString();
    }

    /// <summary>Parts reachable from a net directly or through one resistor (dividers, series resistors).</summary>
    private static IEnumerable<string> Reach(HwDesign d, string? netName)
    {
        if (netName is null || d.Net(netName) is not { } net) yield break;
        foreach (var node in net.Nodes)
        {
            var r = HwNode.RefOf(node);
            if (d.Part(r)?.Info?.Key == "resistor")
                foreach (var far in d.NetsOf(r).Where(n => n != net && !HwDesign.IsGround(n.Name) && d.Power.All(p => p.Name != n.Name)).SelectMany(n => n.Nodes).Select(HwNode.RefOf))
                    yield return far;
            else yield return r;
        }
    }

    private static string Id(string s) => "n_" + Regex.Replace(s, "[^A-Za-z0-9_]", "_");
    private static string Q(string s) => s.Replace("\"", "'");

    // ======================= Schematic SVG (FR-ES1) =======================

    /// <summary>
    /// A net-label schematic: every part drawn with its symbol, reference and value, and every pin tagged with its net name
    /// (pins with the same label are connected). Readable for any size of design, without routing wires.
    /// </summary>
    public static string SchematicSvg(HwDesign d)
    {
        var order = d.Parts.OrderBy(p => p.Info?.Category switch { "battery" => 0, "power" => 1, "controller" => 2, "motor-driver" => 3, "actuator" => 4, "sensor" => 5, "communication" => 6, _ => 7 }).ThenBy(p => p.Ref, StringComparer.Ordinal).ToList();
        var sb = new StringBuilder();
        const int colW = 300, margin = 20;
        var cols = Math.Max(1, Math.Min(4, (int)Math.Ceiling(Math.Sqrt(order.Count))));
        var colY = new int[cols];
        for (var k = 0; k < cols; k++) colY[k] = 60;
        foreach (var p in order)
        {
            var nodes = d.Nets.SelectMany(n => n.Nodes.Where(x => HwNode.RefOf(x).Equals(p.Ref, StringComparison.OrdinalIgnoreCase)).Select(x => (Pin: HwNode.PinOf(x), Net: n.Name))).ToList();
            var col = Array.IndexOf(colY, colY.Min());
            var x = margin + col * colW;
            var y = colY[col];
            var key = p.Info?.Key ?? "";
            int h;
            if (nodes.Count <= 2 && key is "resistor" or "ceramic-capacitor" or "electrolytic-capacitor" or "inductor" or "led" or "1n4007" or "1n5819" or "zener" or "fuse")
                h = TwoPin(sb, p, nodes, x, y);
            else h = Box(sb, p, nodes, x, y);
            colY[col] = y + h + 30;
        }
        var height = colY.Max() + 20;
        var width = margin * 2 + cols * colW;
        sb.Insert(0, $"<text x='{margin}' y='30' class='t'>{X(d.Name)} — schematic (net labels: equal labels are connected)</text>");
        return Svg(width, height, sb.ToString(),
            ".t{font:600 15px sans-serif;fill:#222}.sym{fill:none;stroke:#222;stroke-width:2}.box{fill:#fffbe6;stroke:#222;stroke-width:2}.ref{font:600 12px sans-serif;fill:#a00}" +
            ".val{font:11px sans-serif;fill:#333}.pin{font:10px monospace;fill:#333}.net{font:600 11px monospace;fill:#0645ad}.gnd{fill:#000}.wire{stroke:#222;stroke-width:1.5}");
    }

    private static int TwoPin(StringBuilder sb, HwPart p, List<(string Pin, string Net)> nodes, int x, int y)
    {
        var a = nodes.ElementAtOrDefault(0);
        var b = nodes.ElementAtOrDefault(1);
        int cx = x + 120, top = y + 10, bottom = y + 70;
        sb.Append($"<line x1='{cx}' y1='{top}' x2='{cx}' y2='{y + 25}' class='wire'/><line x1='{cx}' y1='{y + 55}' x2='{cx}' y2='{bottom}' class='wire'/>");
        switch (p.Info?.Key)
        {
            case "resistor":
                sb.Append($"<polyline class='sym' points='{cx},{y + 25} {cx - 6},{y + 29} {cx + 6},{y + 35} {cx - 6},{y + 41} {cx + 6},{y + 47} {cx - 6},{y + 51} {cx},{y + 55}'/>");
                break;
            case "ceramic-capacitor" or "electrolytic-capacitor":
                sb.Append($"<line x1='{cx}' y1='{y + 25}' x2='{cx}' y2='{y + 36}' class='wire'/><line x1='{cx}' y1='{y + 44}' x2='{cx}' y2='{y + 55}' class='wire'/>");
                sb.Append($"<line x1='{cx - 12}' y1='{y + 36}' x2='{cx + 12}' y2='{y + 36}' class='sym'/>");
                sb.Append(p.Info!.Key == "electrolytic-capacitor"
                    ? $"<path d='M{cx - 12},{y + 48} Q{cx},{y + 40} {cx + 12},{y + 48}' class='sym'/><text x='{cx + 14}' y='{y + 34}' class='val'>+</text>"
                    : $"<line x1='{cx - 12}' y1='{y + 44}' x2='{cx + 12}' y2='{y + 44}' class='sym'/>");
                break;
            case "led" or "1n4007" or "1n5819" or "zener":
                sb.Append($"<polygon points='{cx - 10},{y + 30} {cx + 10},{y + 30} {cx},{y + 48}' class='sym'/><line x1='{cx - 10}' y1='{y + 48}' x2='{cx + 10}' y2='{y + 48}' class='sym'/>");
                sb.Append($"<line x1='{cx}' y1='{y + 25}' x2='{cx}' y2='{y + 30}' class='wire'/><line x1='{cx}' y1='{y + 48}' x2='{cx}' y2='{y + 55}' class='wire'/>");
                if (p.Info!.Key == "led") sb.Append($"<path d='M{cx + 12},{y + 36} l8,-6 M{cx + 12},{y + 42} l8,-6' class='sym'/>");
                break;
            case "inductor":
                sb.Append($"<path d='M{cx},{y + 25} a5,5 0 0 1 0,10 a5,5 0 0 1 0,10 a5,5 0 0 1 0,10' class='sym'/>");
                break;
            default:
                sb.Append($"<rect x='{cx - 8}' y='{y + 25}' width='16' height='30' class='sym'/>");
                break;
        }
        sb.Append($"<text x='{cx + 20}' y='{y + 40}' class='ref'>{X(p.Ref)}</text><text x='{cx + 20}' y='{y + 54}' class='val'>{X(p.Value ?? p.DisplayName)}</text>");
        Label(sb, cx, top, a.Net, a.Pin, true);
        Label(sb, cx, bottom, b.Net, b.Pin, false);
        return 90;
    }

    private static void Label(StringBuilder sb, int cx, int y, string? net, string? pin, bool up)
    {
        if (net is null) { sb.Append($"<text x='{cx + 6}' y='{y + (up ? -2 : 12)}' class='pin'>{X(pin ?? "")} (unconnected)</text>"); return; }
        if (HwDesign.IsGround(net)) { sb.Append($"<path d='M{cx - 9},{y} h18 M{cx - 6},{y + 4} h12 M{cx - 3},{y + 8} h6' class='sym'/>"); return; }
        sb.Append($"<text x='{cx}' y='{(up ? y - 4 : y + 14)}' text-anchor='middle' class='net'>{X(net)}</text>");
    }

    private static int Box(StringBuilder sb, HwPart p, List<(string Pin, string Net)> nodes, int x, int y)
    {
        var left = nodes.Where((_, i) => i % 2 == 0).ToList();
        var right = nodes.Where((_, i) => i % 2 == 1).ToList();
        var rows = Math.Max(2, Math.Max(left.Count, right.Count));
        int bx = x + 80, bw = 120, bh = rows * 18 + 36;
        sb.Append($"<rect x='{bx}' y='{y}' width='{bw}' height='{bh}' class='box'/>");
        sb.Append($"<text x='{bx + bw / 2}' y='{y + 14}' text-anchor='middle' class='ref'>{X(p.Ref)}</text>");
        sb.Append($"<text x='{bx + bw / 2}' y='{y + bh - 8}' text-anchor='middle' class='val'>{X(Short(p.Value is null ? p.DisplayName : $"{p.DisplayName} {p.Value}"))}</text>");
        for (var i = 0; i < left.Count; i++)
        {
            var py = y + 30 + i * 18;
            sb.Append($"<line x1='{bx - 16}' y1='{py}' x2='{bx}' y2='{py}' class='wire'/><text x='{bx + 4}' y='{py + 4}' class='pin'>{X(left[i].Pin)}</text>");
            sb.Append(HwDesign.IsGround(left[i].Net) ? $"<text x='{bx - 18}' y='{py + 4}' text-anchor='end' class='net'>⏚ {X(left[i].Net)}</text>" : $"<text x='{bx - 18}' y='{py + 4}' text-anchor='end' class='net'>{X(left[i].Net)}</text>");
        }
        for (var i = 0; i < right.Count; i++)
        {
            var py = y + 30 + i * 18;
            sb.Append($"<line x1='{bx + bw}' y1='{py}' x2='{bx + bw + 16}' y2='{py}' class='wire'/><text x='{bx + bw - 4}' y='{py + 4}' text-anchor='end' class='pin'>{X(right[i].Pin)}</text>");
            sb.Append($"<text x='{bx + bw + 18}' y='{py + 4}' class='net'>{(HwDesign.IsGround(right[i].Net) ? "⏚ " : "")}{X(right[i].Net)}</text>");
        }
        if (nodes.Count == 0) sb.Append($"<text x='{bx + 6}' y='{y + 32}' class='pin'>(not connected)</text>");
        return bh;
    }

    private static string Short(string s) => s.Length <= 22 ? s : s[..21] + "…";
    private static string X(string s) => WebUtility.HtmlEncode(s);

    private static string Svg(int w, int h, string body, string css = "text{font:12px sans-serif}") =>
        $"<svg xmlns='http://www.w3.org/2000/svg' width='{w}' height='{h}' viewBox='0 0 {w} {h}'><style>{css}</style><rect width='100%' height='100%' fill='#fff'/>{body}</svg>";

    // ======================= KiCad netlist (FR-ES2) =======================

    /// <summary>KiCad netlist (s-expression, version "E") for Pcbnew/CvPcb. Assign footprints in KiCad; module pins are named as in the design.</summary>
    public static string KicadNetlist(HwDesign d)
    {
        static string S(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var sb = new StringBuilder("(export (version \"E\")\n");
        sb.AppendLine($"  (design (source {S(d.Name + ".jarvis")}) (date {S(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}) (tool \"JARVIS\"))");
        sb.AppendLine("  (components");
        foreach (var p in d.Parts)
        {
            var pinCount = d.Nets.Sum(n => n.Nodes.Count(x => HwNode.RefOf(x) == p.Ref));
            var (lib, sym, fp) = KicadSymbol(p, pinCount);
            sb.AppendLine($"    (comp (ref {S(p.Ref)}) (value {S(p.Value ?? p.DisplayName)}) (footprint {S(p.Package is { } pk && pk.Contains(':') ? pk : fp)}) (libsource (lib {S(lib)}) (part {S(sym)}) (description {S(p.DisplayName)})))");
        }
        sb.AppendLine("  )\n  (nets");
        var code = 1;
        foreach (var net in d.Nets)
        {
            sb.AppendLine($"    (net (code {S((code++).ToString())}) (name {S(HwDesign.IsGround(net.Name) ? "GND" : net.Name)})");
            foreach (var node in net.Nodes) sb.AppendLine($"      (node (ref {S(HwNode.RefOf(node))}) (pin {S(KicadPin(d, node))}))");
            sb.AppendLine("    )");
        }
        sb.AppendLine("  )\n)");
        return sb.ToString();
    }

    private static (string Lib, string Sym, string Footprint) KicadSymbol(HwPart p, int pins) => p.Info?.Key switch
    {
        "resistor" => ("Device", "R", "Resistor_THT:R_Axial_DIN0207_L6.3mm_D2.5mm_P10.16mm_Horizontal"),
        "ceramic-capacitor" => ("Device", "C", "Capacitor_THT:C_Disc_D5.0mm_W2.5mm_P5.00mm"),
        "electrolytic-capacitor" => ("Device", "C_Polarized", "Capacitor_THT:CP_Radial_D6.3mm_P2.50mm"),
        "inductor" => ("Device", "L", "Inductor_THT:L_Radial_D8.7mm_P5.00mm"),
        "led" => ("Device", "LED", "LED_THT:LED_D5.0mm"),
        "1n4007" or "1n5819" => ("Device", "D", "Diode_THT:D_DO-41_SOD81_P10.16mm_Horizontal"),
        "zener" => ("Device", "D_Zener", "Diode_THT:D_DO-35_SOD27_P7.62mm_Horizontal"),
        "pushbutton" => ("Switch", "SW_Push", "Button_Switch_THT:SW_PUSH_6mm"),
        "fuse" => ("Device", "Fuse", "Fuse:Fuse_Blade_ATO_directSolder"),
        _ => ("Connector_Generic", $"Conn_01x{Math.Clamp(pins, 2, 40):00}", $"Connector_PinHeader_2.54mm:PinHeader_1x{Math.Clamp(pins, 2, 40):00}_P2.54mm_Vertical"),
    };

    /// <summary>Two-pin parts use KiCad pad numbers (1/2; polarised parts: 1 = cathode/−, 2 = anode/+, as in KiCad's Device library).</summary>
    private static string KicadPin(HwDesign d, string node)
    {
        var pin = HwNode.PinOf(node);
        var key = d.Part(HwNode.RefOf(node))?.Info?.Key;
        return key switch
        {
            "led" or "1n4007" or "1n5819" or "zener" => pin.ToUpperInvariant() switch { "A" or "+" or "ANODE" => "2", "K" or "C" or "-" or "−" or "CATHODE" => "1", _ => pin },
            "electrolytic-capacitor" => pin switch { "+" => "1", "-" or "−" => "2", _ => pin },
            _ => pin,
        };
    }

    // ======================= SPICE netlist (FR-ES2, FR-SIM1) =======================

    public static (string Netlist, List<string> Skipped) SpiceNetlist(HwDesign d, string analysis = ".op")
    {
        var sb = new StringBuilder($"* {d.Name} — generated by JARVIS (passive parts and supplies only)\n");
        var skipped = new List<string>();
        string NetOf(string reference, int index, params string[] names)
        {
            var nodes = d.Nets.SelectMany(n => n.Nodes.Where(x => HwNode.RefOf(x) == reference).Select(x => (HwNode.PinOf(x), n.Name))).ToList();
            var hit = nodes.FirstOrDefault(x => names.Contains(x.Item1, StringComparer.OrdinalIgnoreCase));
            var name = hit.Name ?? nodes.ElementAtOrDefault(index).Name;
            return name is null ? $"nc_{reference}_{index}" : HwDesign.IsGround(name) ? "0" : Regex.Replace(name, "[^A-Za-z0-9_]", "_");
        }
        foreach (var r in d.Power.Where(p => p.Kind is "battery" or "regulator" or "usb" or "bench"))
            sb.AppendLine($"V{Regex.Replace(r.Name, "[^A-Za-z0-9_]", "_")} {Regex.Replace(r.Name, "[^A-Za-z0-9_]", "_")} 0 DC {r.Voltage.ToString(CultureInfo.InvariantCulture)}");
        var diodeModel = false;
        foreach (var p in d.Parts)
        {
            var unit = p.Info?.Key switch { "resistor" => "Ω", "inductor" => "H", "ceramic-capacitor" or "electrolytic-capacitor" => "F", _ => null };
            var value = p.Value is { } v && unit is not null && Eng.TryParse(v.Split(' ')[0], unit, out var num, out _) ? Eng.N(num) : null;
            switch (p.Info?.Key)
            {
                case "resistor": sb.AppendLine($"R{p.Ref} {NetOf(p.Ref, 0, "1")} {NetOf(p.Ref, 1, "2")} {value ?? "1k"}"); break;
                case "ceramic-capacitor" or "electrolytic-capacitor": sb.AppendLine($"C{p.Ref} {NetOf(p.Ref, 0, "+", "1")} {NetOf(p.Ref, 1, "-", "−", "2")} {value ?? "100n"}"); break;
                case "inductor": sb.AppendLine($"L{p.Ref} {NetOf(p.Ref, 0, "1")} {NetOf(p.Ref, 1, "2")} {value ?? "10u"}"); break;
                case "led" or "1n4007" or "1n5819":
                    sb.AppendLine($"D{p.Ref} {NetOf(p.Ref, 0, "A", "+", "anode")} {NetOf(p.Ref, 1, "K", "C", "-", "cathode")} {(p.Info.Key == "led" ? "DLED" : "DGEN")}");
                    diodeModel = true;
                    break;
                default: skipped.Add($"{p.Ref} ({p.DisplayName})"); sb.AppendLine($"* {p.Ref} {p.DisplayName}: not simulated (no SPICE model)"); break;
            }
        }
        if (diodeModel) sb.AppendLine(".model DGEN D(Is=2.5n N=1.75 Rs=0.04)\n.model DLED D(Is=1e-20 N=1.6 Rs=5)");
        sb.AppendLine(analysis);
        sb.AppendLine(".end");
        return (sb.ToString(), skipped);
    }

    // ======================= Wokwi (FR-SIM2) =======================

    private static readonly Dictionary<string, string> WokwiTypes = new()
    {
        ["led"] = "wokwi-led", ["resistor"] = "wokwi-resistor", ["pushbutton"] = "wokwi-pushbutton", ["hc-sr04"] = "wokwi-hc-sr04",
        ["sg90"] = "wokwi-servo", ["mg996r"] = "wokwi-servo", ["mpu6050"] = "wokwi-mpu6050", ["dht22"] = "wokwi-dht22", ["ssd1306"] = "board-ssd1306",
        ["buzzer"] = "wokwi-buzzer", ["potentiometer"] = "wokwi-potentiometer", ["relay-module"] = "wokwi-relay-module", ["ds18b20"] = "board-ds18b20",
        ["74hc595"] = "wokwi-74hc595", ["nema17"] = "wokwi-stepper-motor", ["a4988"] = "wokwi-a4988",
    };

    /// <summary>Wokwi diagram.json for the parts Wokwi simulates; the rest are listed as skipped.</summary>
    public static (string Json, List<string> Skipped) WokwiDiagram(HwDesign d)
    {
        var skipped = new List<string>();
        var parts = new JsonArray();
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var board = d.BoardInfo;
        var col = 0;
        foreach (var p in d.Parts)
        {
            string? type = p.Info?.Board is not null ? board?.Wokwi : p.Info is { } info && WokwiTypes.TryGetValue(info.Key, out var t) ? t : null;
            if (type is null) { skipped.Add($"{p.Ref} ({p.DisplayName})"); continue; }
            var id = p.Info?.Board is not null ? (type.Replace("wokwi-", "")) : p.Ref.ToLowerInvariant();
            ids[p.Ref] = id;
            var attrs = new JsonObject();
            if (p.Info!.Key == "resistor" && p.Value is { } rv && Eng.TryParse(rv, "Ω", out var ohms, out _)) attrs["value"] = ohms.ToString(CultureInfo.InvariantCulture);
            if (p.Info.Key == "led") attrs["color"] = p.Props.TryGetValue("color", out var c) ? c : "red";
            parts.Add(new JsonObject { ["type"] = type, ["id"] = id, ["top"] = p.Info.Board is not null ? 0 : 200 + 80 * (col / 6), ["left"] = p.Info.Board is not null ? 0 : 300 + 110 * (col++ % 6), ["attrs"] = attrs });
        }
        var connections = new JsonArray();
        var i = 0;
        foreach (var net in d.Nets)
        {
            var mapped = net.Nodes.Where(x => ids.ContainsKey(HwNode.RefOf(x))).Select(x => $"{ids[HwNode.RefOf(x)]}:{WokwiPin(d, x)}").ToList();
            var colour = WireColour(d, net, i++) switch { "black" => "black", "red" => "red", "orange" => "orange", var other => other == "grey" ? "gray" : other };
            for (var k = 1; k < mapped.Count; k++) connections.Add(new JsonArray(mapped[0], mapped[k], colour, new JsonArray()));
        }
        var root = new JsonObject { ["version"] = 1, ["author"] = "JARVIS", ["editor"] = "wokwi", ["parts"] = parts, ["connections"] = connections, ["dependencies"] = new JsonObject() };
        return (root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), skipped);
    }

    private static string WokwiPin(HwDesign d, string node)
    {
        var p = d.Part(HwNode.RefOf(node))!;
        var pin = HwNode.PinOf(node);
        var key = p.Info?.Key;
        if (p.Info?.Board is { } b)
        {
            var upper = pin.ToUpperInvariant();
            if (upper is "GND") return "GND.1";
            if (b == "esp32") return upper.StartsWith("GPIO") ? "D" + upper[4..] : upper is "3V3" ? "3V3" : upper is "VIN" or "5V" ? "VIN" : upper;
            if (b == "pico") return upper.StartsWith("GP") ? upper : upper is "3V3" ? "3V3" : upper;
            return upper.StartsWith('D') && int.TryParse(upper[1..], out var n) ? n.ToString() : upper;
        }
        return key switch
        {
            "led" => pin.ToUpperInvariant() is "K" or "C" or "-" ? "C" : "A",
            "resistor" => pin is "2" ? "2" : "1",
            "pushbutton" => pin is "2" ? "2.l" : "1.l",
            "sg90" or "mg996r" => pin.ToUpperInvariant() switch { "SIG" or "SIGNAL" or "PWM" or "ORANGE" => "PWM", "VCC" or "V+" or "RED" or "+" => "V+", _ => "GND" },
            "buzzer" => pin is "+" or "1" ? "2" : "1",
            "dht22" => pin.ToUpperInvariant() is "DATA" or "SDA" ? "SDA" : pin.ToUpperInvariant(),
            _ => pin.ToUpperInvariant(),
        };
    }

    /// <summary>wokwi.toml for the VS Code Wokwi extension; the PlatformIO environment is named after the board key.</summary>
    public static string WokwiToml(HwDesign d)
    {
        var env = d.BoardInfo?.Key ?? "board";
        var ext = d.BoardInfo?.PioPlatform switch { "espressif32" or "espressif8266" => "bin", "raspberrypi" => "uf2", _ => "hex" };
        return $"[wokwi]\nversion = 1\nfirmware = '.pio/build/{env}/firmware.{ext}'\nelf = '.pio/build/{env}/firmware.elf'\n";
    }
}
