using System.Globalization;
using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Electronics;

/// <summary>
/// FR-EC2: engineering values with SI prefixes and units ("4k7", "4.7 kΩ", "100µF", "2200mAh", "20 mA", "12 kg·cm", "300 rpm").
/// Values are converted to the calculator's base unit; incompatible units are rejected instead of guessed.
/// </summary>
public static partial class Eng
{
    private static readonly Dictionary<char, double> Prefix = new()
    {
        ['p'] = 1e-12, ['n'] = 1e-9, ['u'] = 1e-6, ['µ'] = 1e-6, ['μ'] = 1e-6, ['m'] = 1e-3,
        ['k'] = 1e3, ['K'] = 1e3, ['M'] = 1e6, ['G'] = 1e9,
    };

    /// <summary>Unit aliases → canonical unit.</summary>
    private static readonly Dictionary<string, string> Alias = new(StringComparer.Ordinal)
    {
        ["Ω"] = "Ω", ["ohm"] = "Ω", ["ohms"] = "Ω", ["Ohm"] = "Ω", ["R"] = "Ω", ["r"] = "Ω",
        ["V"] = "V", ["v"] = "V", ["A"] = "A", ["W"] = "W", ["F"] = "F", ["H"] = "H", ["Hz"] = "Hz", ["hz"] = "Hz",
        ["s"] = "s", ["sec"] = "s", ["Ah"] = "Ah", ["Wh"] = "Wh", ["C"] = "C", ["J"] = "J",
        ["m"] = "m", ["g"] = "g", ["N"] = "N", ["Nm"] = "N·m", ["N·m"] = "N·m", ["N.m"] = "N·m", ["N*m"] = "N·m",
        ["kgcm"] = "kg·cm", ["kg·cm"] = "kg·cm", ["kg.cm"] = "kg·cm", ["kgfcm"] = "kg·cm", ["kgf·cm"] = "kg·cm",
        ["rpm"] = "rpm", ["RPM"] = "rpm", ["rad/s"] = "rad/s", ["°C"] = "°C", ["C°"] = "°C", ["degC"] = "°C",
        ["°"] = "°", ["deg"] = "°", ["%"] = "%", ["in"] = "in", ["inch"] = "in", ["mm"] = "mm", ["cm"] = "cm",
        ["m/s"] = "m/s", ["m/s²"] = "m/s²", ["m/s2"] = "m/s²", ["°C/W"] = "°C/W", ["C/W"] = "°C/W", ["K/W"] = "°C/W",
        ["oz"] = "oz", ["bit"] = "bit", ["bits"] = "bit", ["baud"] = "baud", ["bps"] = "baud", ["kg"] = "kg",
    };

    /// <summary>Conversions between different canonical units (value in the first unit × factor = value in the second).</summary>
    private static readonly Dictionary<(string From, string To), double> Convert = new()
    {
        [("rpm", "rad/s")] = 2 * Math.PI / 60, [("rad/s", "rpm")] = 60 / (2 * Math.PI),
        [("kg·cm", "N·m")] = 0.0980665, [("N·m", "kg·cm")] = 1 / 0.0980665,
        [("mm", "m")] = 1e-3, [("cm", "m")] = 1e-2, [("in", "m")] = 0.0254, [("m", "mm")] = 1e3, [("cm", "mm")] = 10, [("in", "mm")] = 25.4,
        [("g", "kg")] = 1e-3, [("kg", "g")] = 1e3, [("Ah", "Wh")] = double.NaN, // needs a voltage: never converted silently
        [("°", "rad")] = Math.PI / 180,
    };

    [GeneratedRegex(@"^\s*([-+]?(?:\d+(?:[.,]\d*)?|[.,]\d+)(?:[eE][-+]?\d+)?)\s*([pnuµμmkKMG](?=\d))?(\d+)?\s*(.*?)\s*$")]
    private static partial Regex Number();

    /// <summary>
    /// Parses "4.7k", "4k7", "100nF", "3.3 V", "2200mAh". Returns the value in the unit asked for
    /// (or in the written unit when <paramref name="expected"/> is null) and the canonical unit found.
    /// </summary>
    public static bool TryParse(string? text, string? expected, out double value, out string? error)
    {
        value = 0;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) { error = "empty value"; return false; }
        var m = Number().Match(text.Replace("−", "-"));
        if (!m.Success) { error = $"'{text}' is not a number"; return false; }
        var number = double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        if (m.Groups[2].Success) // 4k7 style: the prefix is the decimal point
        {
            var frac = m.Groups[3].Success ? m.Groups[3].Value : "0";
            number = double.Parse($"{m.Groups[1].Value}.{frac}", CultureInfo.InvariantCulture) * Prefix[m.Groups[2].Value[0]];
        }
        var rest = m.Groups[4].Value.Replace(" ", "");
        if (!TryUnit(rest, expected, out var factor, out var unit, out error)) return false;
        value = number * factor;
        return true;
    }

    public static double Parse(string text, string? expected) =>
        TryParse(text, expected, out var v, out var error) ? v : throw new FormatException(error);

    private static bool TryUnit(string rest, string? expected, out double factor, out string? unit, out string? error)
    {
        factor = 1;
        unit = expected;
        error = null;
        if (rest.Length == 0) return true; // bare number: already in the expected unit
        foreach (var (candidate, scale) in Candidates(rest))
        {
            if (!Alias.TryGetValue(candidate, out var canon)) continue;
            if (expected is null || canon == expected) { factor = scale; unit = canon; return true; }
            if (Convert.TryGetValue((canon, expected), out var c) && !double.IsNaN(c)) { factor = scale * c; return true; }
        }
        // A bare prefix after the number ("4.7k", "100m") scales the expected unit.
        if (rest.Length == 1 && Prefix.TryGetValue(rest[0], out var only)) { factor = only; return true; }
        error = expected is null ? $"unknown unit '{rest}'" : $"'{rest}' cannot be used where {expected} is expected";
        return false;
    }

    /// <summary>Whole text as a unit first ("mm", "Hz"), then prefix + unit ("mA" = m + A, "kΩ").</summary>
    private static IEnumerable<(string Unit, double Scale)> Candidates(string rest)
    {
        yield return (rest, 1);
        if (rest.Length > 1 && Prefix.TryGetValue(rest[0], out var p)) yield return (rest[1..], p);
        if (rest.StartsWith("meg", StringComparison.OrdinalIgnoreCase)) yield return (rest[3..], 1e6); // SPICE style
    }

    /// <summary>"4.7 kΩ", "100 nF", "12.5 mA" with 3 significant figures.</summary>
    public static string Format(double value, string unit, int digits = 3)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return $"{value} {unit}";
        if (unit is "%" or "°" or "°C" or "rpm" or "°C/W" or "bit" or "baud" or "kg·cm" or "m/s" or "m/s²" or "Wh" or "N·m" or "mm" or "" or "×" or "h" or "min" or "C" or "mm²" or "AWG" or "mil")
            return $"{Round(value, digits).ToString("0.###", CultureInfo.InvariantCulture)}{(unit.Length == 0 ? "" : (unit is "%" or "°" ? "" : " ") + unit)}";
        if (value == 0) return $"0 {unit}";
        var exp = (int)Math.Floor(Math.Log10(Math.Abs(value)) / 3) * 3;
        exp = Math.Clamp(exp, -12, 9);
        if (unit is "Ah" && exp > 0) exp = 0;
        var scaled = value / Math.Pow(10, exp);
        var prefix = exp switch { -12 => "p", -9 => "n", -6 => "µ", -3 => "m", 3 => "k", 6 => "M", 9 => "G", _ => "" };
        return $"{Round(scaled, digits).ToString("0.###", CultureInfo.InvariantCulture)} {prefix}{unit}";
    }

    public static double Round(double v, int sig)
    {
        if (v == 0 || double.IsNaN(v) || double.IsInfinity(v)) return v;
        var scale = Math.Pow(10, sig - 1 - (int)Math.Floor(Math.Log10(Math.Abs(v))));
        return Math.Round(v * scale) / scale;
    }

    /// <summary>Invariant short number for formulas: 4700, 0.02, 1.5e-6.</summary>
    public static string N(double v)
    {
        var r = Round(v, 4);
        return Math.Abs(r) is >= 1e-3 and < 1e6 or 0 ? r.ToString("0.####", CultureInfo.InvariantCulture) : r.ToString("0.###e0", CultureInfo.InvariantCulture);
    }
}

/// <summary>Preferred-number series (IEC 60063) for resistors and capacitors.</summary>
public static class ESeries
{
    public static readonly double[] E6 = [1.0, 1.5, 2.2, 3.3, 4.7, 6.8];
    public static readonly double[] E12 = [1.0, 1.2, 1.5, 1.8, 2.2, 2.7, 3.3, 3.9, 4.7, 5.6, 6.8, 8.2];
    public static readonly double[] E24 = [1.0, 1.1, 1.2, 1.3, 1.5, 1.6, 1.8, 2.0, 2.2, 2.4, 2.7, 3.0, 3.3, 3.6, 3.9, 4.3, 4.7, 5.1, 5.6, 6.2, 6.8, 7.5, 8.2, 9.1];
    /// <summary>E96 follows the formula exactly (unlike E24 and below).</summary>
    public static readonly double[] E96 = Enumerable.Range(0, 96).Select(i => Math.Round(Math.Pow(10, i / 96.0), 2)).ToArray();

    public static double[] Get(string name) => name.ToUpperInvariant() switch
    {
        "E6" => E6, "E12" => E12, "E96" => E96, _ => E24,
    };

    public enum Pick { Nearest, Up, Down }

    /// <summary>The standard value nearest to <paramref name="value"/> (in log terms), or the next one up/down.</summary>
    public static double Standard(double value, string series = "E24", Pick pick = Pick.Nearest)
    {
        if (value <= 0 || double.IsNaN(value) || double.IsInfinity(value)) return value;
        var s = Get(series);
        var decade = Math.Floor(Math.Log10(value));
        var candidates = new List<double>();
        foreach (var d in new[] { decade - 1, decade, decade + 1 })
            foreach (var b in s) candidates.Add(Math.Round(b * Math.Pow(10, d), 12));
        const double eps = 1e-9;
        return pick switch
        {
            Pick.Up => candidates.Where(c => c >= value * (1 - eps)).Min(),
            Pick.Down => candidates.Where(c => c <= value * (1 + eps)).Max(),
            _ => candidates.OrderBy(c => Math.Abs(Math.Log(c / value))).First(),
        };
    }

    public static bool IsStandard(double value, string series = "E24") =>
        value > 0 && Math.Abs(Standard(value, series) / value - 1) < 1e-6;
}
