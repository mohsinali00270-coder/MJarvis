using System.Text;
using static Jarvis.Infrastructure.Electronics.Fmt;

namespace Jarvis.Infrastructure.Electronics;

/// <summary>
/// Kirchhoff's laws for DC resistor networks by modified nodal analysis: node voltages, branch currents and powers.
/// Elements use SPICE syntax: <c>R1 a b 1k</c>, <c>V1 plus minus 9</c>, <c>I1 from to 2m</c> (current flows from → to through the source).
/// </summary>
public static class CircuitSolver
{
    public sealed record Element(string Name, char Kind, string A, string B, double Value);

    public sealed record Solution(IReadOnlyDictionary<string, double> NodeVoltages, IReadOnlyDictionary<string, double> Currents)
    {
        public double V(string node) => node is "0" or "gnd" ? 0 : NodeVoltages[node.ToLowerInvariant()];
    }

    public static List<Element> Parse(string netlist)
    {
        var list = new List<Element>();
        foreach (var raw in netlist.Split('\n'))
        {
            var line = raw.Split(['*', ';'])[0].Trim();
            if (line.Length == 0 || line.StartsWith('.')) continue;
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) throw new ArgumentException($"'{line}': expected 'NAME node node value'.");
            var kind = char.ToUpperInvariant(parts[0][0]);
            if (kind is not ('R' or 'V' or 'I')) throw new ArgumentException($"'{parts[0]}': only R, V and I elements are supported in the DC solver.");
            var unit = kind switch { 'R' => "Ω", 'V' => "V", _ => "A" };
            var valueText = parts[^1].StartsWith("DC", StringComparison.OrdinalIgnoreCase) && parts.Length > 4 ? parts[^1] : parts[3];
            if (!Eng.TryParse(valueText, unit, out var value, out var err)) throw new ArgumentException($"'{line}': {err}.");
            if (kind == 'R' && value <= 0) throw new ArgumentException($"{parts[0]}: resistance must be positive.");
            list.Add(new Element(parts[0], kind, Node(parts[1]), Node(parts[2]), value));
        }
        if (list.Count == 0) throw new ArgumentException("The netlist is empty.");
        if (list.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup) throw new ArgumentException($"Duplicate element name {dup.Key}.");
        return list;
    }

    private static string Node(string n) => n.ToLowerInvariant() is "gnd" or "0" or "ground" ? "0" : n.ToLowerInvariant();

    public static Solution Solve(IReadOnlyList<Element> elements)
    {
        var nodes = elements.SelectMany(e => new[] { e.A, e.B }).Where(n => n != "0").Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (!elements.Any(e => e.A == "0" || e.B == "0")) throw new ArgumentException("No ground: connect one node to 0 (or gnd).");
        var vsrc = elements.Where(e => e.Kind == 'V').ToList();
        int n = nodes.Count, m = vsrc.Count, size = n + m;
        var a = new double[size, size];
        var z = new double[size];
        int Idx(string node) => node == "0" ? -1 : nodes.IndexOf(node);

        foreach (var e in elements)
        {
            int i = Idx(e.A), j = Idx(e.B);
            switch (e.Kind)
            {
                case 'R':
                    var g = 1 / e.Value;
                    if (i >= 0) a[i, i] += g;
                    if (j >= 0) a[j, j] += g;
                    if (i >= 0 && j >= 0) { a[i, j] -= g; a[j, i] -= g; }
                    break;
                case 'I': // current leaves node A, enters node B (through the source A → B)
                    if (i >= 0) z[i] -= e.Value;
                    if (j >= 0) z[j] += e.Value;
                    break;
            }
        }
        for (var k = 0; k < m; k++)
        {
            var e = vsrc[k];
            int i = Idx(e.A), j = Idx(e.B), row = n + k;
            if (i >= 0) { a[i, row] += 1; a[row, i] += 1; }
            if (j >= 0) { a[j, row] -= 1; a[row, j] -= 1; }
            z[row] = e.Value;
        }
        var x = Gauss(a, z) ?? throw new ArgumentException("The circuit cannot be solved: a node is floating (not connected through any resistor) or voltage sources form a loop.");

        var volts = nodes.Select((name, idx) => (name, x[idx])).ToDictionary(p => p.name, p => p.Item2);
        double V(string node) => node == "0" ? 0 : volts[node];
        var currents = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in elements)
            currents[e.Name] = e.Kind switch
            {
                'R' => (V(e.A) - V(e.B)) / e.Value,
                'I' => e.Value,
                _ => -x[n + vsrc.IndexOf(e)], // current leaving the + terminal into the circuit
            };
        return new Solution(volts, currents);
    }

    private static double[]? Gauss(double[,] a, double[] b)
    {
        var n = b.Length;
        var m = (double[,])a.Clone();
        var x = (double[])b.Clone();
        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < n; r++) if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-12) return null;
            if (pivot != col)
            {
                for (var k = 0; k < n; k++) (m[col, k], m[pivot, k]) = (m[pivot, k], m[col, k]);
                (x[col], x[pivot]) = (x[pivot], x[col]);
            }
            for (var r = 0; r < n; r++)
            {
                if (r == col) continue;
                var f = m[r, col] / m[col, col];
                if (f == 0) continue;
                for (var k = col; k < n; k++) m[r, k] -= f * m[col, k];
                x[r] -= f * x[col];
            }
        }
        for (var i = 0; i < n; i++) x[i] /= m[i, i];
        return x;
    }

    /// <summary>The calculator entry point (circuit_solve).</summary>
    internal static void Run(CalcContext c)
    {
        var elements = Parse(c.Text("netlist"));
        var s = Solve(elements);
        c.Steps.Add(new CalcStep("Method", "Kirchhoff's current law at every node + one equation per voltage source (modified nodal analysis)", "",
            $"{s.NodeVoltages.Count} node(s), {elements.Count(e => e.Kind == 'V')} voltage source(s)"));
        foreach (var (node, v) in s.NodeVoltages.OrderBy(k => k.Key)) c.Out("v_" + node, $"V({node})", v, "V");
        foreach (var e in elements)
        {
            var i = s.Currents[e.Name];
            switch (e.Kind)
            {
                case 'R':
                    var p = i * i * e.Value;
                    c.Steps.Add(new CalcStep($"Current in {e.Name}", $"(V({e.A}) − V({e.B})) / {e.Name}", $"({N(s.V(e.A))} − {N(s.V(e.B))}) / {N(e.Value)}", F(i, "A")));
                    c.Out("i_" + e.Name.ToLowerInvariant(), $"I({e.Name}) {e.A}→{e.B}", i, "A");
                    c.Out("p_" + e.Name.ToLowerInvariant(), $"P({e.Name})", p, "W", Calculators.ResistorRating(p));
                    break;
                case 'V':
                    c.Out("i_" + e.Name.ToLowerInvariant(), $"I({e.Name}) out of +", i, "A");
                    c.Out("p_" + e.Name.ToLowerInvariant(), $"Power delivered by {e.Name}", i * e.Value, "W");
                    break;
            }
        }
        var balance = elements.Where(e => e.Kind == 'V').Sum(e => s.Currents[e.Name] * e.Value)
                      + elements.Where(e => e.Kind == 'I').Sum(e => e.Value * (s.V(e.B) - s.V(e.A)));
        var used = elements.Where(e => e.Kind == 'R').Sum(e => Math.Pow(s.Currents[e.Name], 2) * e.Value);
        c.Steps.Add(new CalcStep("Energy check", "power delivered by sources = power used by resistors", $"{N(balance)} W vs {N(used)} W",
            Math.Abs(balance - used) <= 1e-9 + 1e-6 * Math.Abs(used) ? "balanced" : "NOT balanced"));
    }

    public static string Describe(Solution s) =>
        new StringBuilder().AppendJoin(", ", s.NodeVoltages.OrderBy(k => k.Key).Select(k => $"V({k.Key}) = {F(k.Value, "V")}")).ToString();
}
