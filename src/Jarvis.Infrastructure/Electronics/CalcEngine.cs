using System.Globalization;
using System.Text;

namespace Jarvis.Infrastructure.Electronics;

public enum InputKind { Number, Choice, List, Text }

/// <summary>One calculator input. Required unless it has a default (stated as an assumption) or is optional.</summary>
public sealed record CalcInput(string Name, string Label, string Unit = "", InputKind Kind = InputKind.Number)
{
    public double? Default { get; init; }
    public string? DefaultText { get; init; }
    /// <summary>Why the default is reasonable; shown as an assumption when it is used (FR-EC6).</summary>
    public string? Why { get; init; }
    public bool Optional { get; init; }
    public string[]? Choices { get; init; }
    public string? Help { get; init; }
    public bool Required => !Optional && Default is null && DefaultText is null;
}

public sealed record CalcStep(string Label, string Formula, string Substituted, string Result);
public sealed record CalcValue(string Name, string Label, double Value, string Unit, string Display, string? Standard);

public sealed record CalcResult(
    string Id, string Title, IReadOnlyDictionary<string, string> Given, IReadOnlyList<CalcStep> Steps,
    IReadOnlyList<CalcValue> Outputs, IReadOnlyList<string> Warnings, IReadOnlyList<string> Assumptions,
    IReadOnlyList<string> Missing, IReadOnlyList<string> Errors, IReadOnlyList<string> Notes)
{
    public bool Ok => Missing.Count == 0 && Errors.Count == 0;
    public const string DatasheetNote = "Verify every value against the component datasheets before building (FR-ESF3).";

    public double? this[string name] => Outputs.FirstOrDefault(o => o.Name == name)?.Value;

    public string ToMarkdown()
    {
        var sb = new StringBuilder($"## {Title}\n");
        if (Errors.Count > 0) { foreach (var e in Errors) sb.AppendLine($"- ✖ {e}"); return sb.ToString(); }
        if (Missing.Count > 0)
        {
            sb.AppendLine("I need these values before I can calculate (I will not guess them):");
            foreach (var m in Missing) sb.AppendLine($"- {m}");
            return sb.ToString();
        }
        if (Given.Count > 0) sb.AppendLine("\n**Inputs:** " + string.Join(", ", Given.Select(g => $"{g.Key} = {g.Value}")));
        if (Assumptions.Count > 0) { sb.AppendLine("\n**Assumptions** (change them if they do not match your parts):"); foreach (var a in Assumptions) sb.AppendLine($"- {a}"); }
        if (Steps.Count > 0)
        {
            sb.AppendLine("\n**Working:**");
            var i = 1;
            foreach (var s in Steps) sb.AppendLine($"{i++}. {s.Label}: {s.Formula}{(s.Substituted.Length > 0 ? $" = {s.Substituted}" : "")} = **{s.Result}**");
        }
        sb.AppendLine("\n| Result | Value | Nearest standard part |\n|---|---|---|");
        foreach (var o in Outputs) sb.AppendLine($"| {o.Label} | {o.Display} | {o.Standard ?? ""} |");
        foreach (var w in Warnings) sb.AppendLine($"\n⚠ {w}");
        foreach (var n in Notes) sb.AppendLine($"\n{n}");
        sb.AppendLine($"\n_{DatasheetNote}_");
        return sb.ToString();
    }
}

/// <summary>Thrown by a calculator when the inputs given do not determine the answer.</summary>
public sealed class CalcNeedsInput(string message) : Exception(message);

public sealed class CalcContext
{
    private readonly Dictionary<string, double> _numbers = [];
    private readonly Dictionary<string, string> _texts = [];
    private readonly Dictionary<string, List<double>> _lists = [];
    private readonly Calculator _calc;
    public List<CalcStep> Steps { get; } = [];
    public List<CalcValue> Outputs { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Assumptions { get; } = [];
    public List<string> Notes { get; } = [];
    public Dictionary<string, string> Given { get; } = [];

    internal CalcContext(Calculator calc) => _calc = calc;

    internal void SetNumber(string n, double v) => _numbers[n] = v;
    internal void SetText(string n, string v) => _texts[n] = v;
    internal void SetList(string n, List<double> v) => _lists[n] = v;

    public bool Has(string name) => _numbers.ContainsKey(name) || _texts.ContainsKey(name) || _lists.ContainsKey(name);

    /// <summary>The value given, or the default (recorded as an assumption).</summary>
    public double Num(string name)
    {
        if (_numbers.TryGetValue(name, out var v)) return v;
        var input = _calc.Inputs.First(i => i.Name == name);
        if (input.Default is { } d)
        {
            _numbers[name] = d;
            Assumptions.Add($"{input.Label} = {Eng.Format(d, input.Unit)}{(input.Why is { } why ? $" ({why})" : "")}");
            return d;
        }
        throw new CalcNeedsInput($"{input.Label}{(input.Unit.Length > 0 ? $" ({input.Unit})" : "")}");
    }

    public double? Opt(string name) => _numbers.TryGetValue(name, out var v) ? v : null;

    public string Text(string name)
    {
        if (_texts.TryGetValue(name, out var t)) return t;
        var input = _calc.Inputs.First(i => i.Name == name);
        if (input.DefaultText is { } d) { _texts[name] = d; if (input.Why is { } why) Assumptions.Add($"{input.Label} = {d} ({why})"); return d; }
        throw new CalcNeedsInput(input.Label);
    }

    public string? OptText(string name) => _texts.GetValueOrDefault(name);
    public List<double> List(string name) => _lists.TryGetValue(name, out var l) ? l : throw new CalcNeedsInput(_calc.Inputs.First(i => i.Name == name).Label);

    /// <summary>Records one line of working and returns the value.</summary>
    public double Step(string label, string formula, string substituted, double value, string unit)
    {
        Steps.Add(new CalcStep(label, formula, substituted, Eng.Format(value, unit)));
        return value;
    }

    public void Out(string name, string label, double value, string unit, string? standard = null) =>
        Outputs.Add(new CalcValue(name, label, value, unit, Eng.Format(value, unit), standard));

    public void Warn(string w) => Warnings.Add(w);
    public void Note(string n) => Notes.Add(n);
    public void Assume(string a) => Assumptions.Add(a);
}

public sealed record Calculator(string Id, string Category, string Title, string Description, IReadOnlyList<CalcInput> Inputs, Action<CalcContext> Run)
{
    /// <summary>Parses raw inputs (strings with units), runs, and never throws for bad input.</summary>
    public CalcResult Evaluate(IReadOnlyDictionary<string, string?> raw)
    {
        var ctx = new CalcContext(this);
        var errors = new List<string>();
        var missing = new List<string>();
        foreach (var input in Inputs)
        {
            var text = raw.TryGetValue(input.Name, out var t) ? t?.Trim() : null;
            if (string.IsNullOrEmpty(text))
            {
                if (input.Required) missing.Add(input.Label + (input.Unit.Length > 0 ? $" ({input.Unit})" : ""));
                continue;
            }
            switch (input.Kind)
            {
                case InputKind.Number:
                    if (Eng.TryParse(text, input.Unit.Length > 0 ? input.Unit : null, out var v, out var err)) { ctx.SetNumber(input.Name, v); ctx.Given[input.Label] = text; }
                    else errors.Add($"{input.Label}: {err}");
                    break;
                case InputKind.List:
                    var values = new List<double>();
                    foreach (var part in text.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (Eng.TryParse(part, input.Unit.Length > 0 ? input.Unit : null, out var lv, out var lerr)) values.Add(lv);
                        else errors.Add($"{input.Label}: {lerr}");
                    }
                    ctx.SetList(input.Name, values);
                    ctx.Given[input.Label] = text;
                    break;
                case InputKind.Choice:
                    var choice = input.Choices?.FirstOrDefault(c => c.Equals(text, StringComparison.OrdinalIgnoreCase));
                    if (choice is null) errors.Add($"{input.Label} must be one of: {string.Join(", ", input.Choices ?? [])}");
                    else { ctx.SetText(input.Name, choice); ctx.Given[input.Label] = choice; }
                    break;
                default:
                    ctx.SetText(input.Name, text);
                    ctx.Given[input.Label] = text;
                    break;
            }
        }
        foreach (var k in raw.Keys.Where(k => Inputs.All(i => !i.Name.Equals(k, StringComparison.OrdinalIgnoreCase))))
            errors.Add($"Unknown input '{k}'. Inputs: {string.Join(", ", Inputs.Select(i => i.Name))}.");
        if (errors.Count == 0 && missing.Count == 0)
        {
            try { Run(ctx); }
            catch (CalcNeedsInput need) { missing.Add(need.Message); }
            catch (ArgumentException ex) { errors.Add(ex.Message); }
        }
        if (missing.Count > 0) { ctx.Steps.Clear(); ctx.Outputs.Clear(); ctx.Warnings.Clear(); }
        return new CalcResult(Id, Title, ctx.Given, ctx.Steps, ctx.Outputs, ctx.Warnings, ctx.Assumptions.Distinct().ToList(), missing.Distinct().ToList(), errors, ctx.Notes);
    }

    public string Signature() => $"{Id}({string.Join(", ", Inputs.Select(i => i.Name + (i.Unit.Length > 0 ? $" [{i.Unit}]" : "") + (i.Required ? "" : "?")))})";
}

internal static class Fmt
{
    public static string F(double v, string unit) => Eng.Format(v, unit);
    public static string N(double v) => Eng.N(v);
    public static string Std(double v, string unit, string series = "E24", ESeries.Pick pick = ESeries.Pick.Nearest) =>
        $"{Eng.Format(ESeries.Standard(v, series, pick), unit)} ({series}{(pick == ESeries.Pick.Up ? ", next up" : pick == ESeries.Pick.Down ? ", next down" : "")})";
    public static string I(double v) => v.ToString(CultureInfo.InvariantCulture);
}
