using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jarvis.Infrastructure.Electronics;

public sealed record PinInfo([property: JsonPropertyName("pin")] string Pin, [property: JsonPropertyName("fn")] string Fn);

/// <summary>FR-EL5: one entry of the built-in component knowledge base. Values are typical; datasheets win.</summary>
public sealed class ComponentInfo
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public string? Board { get; set; }
    public double? Price { get; set; }
    public string Summary { get; set; } = "";
    public string How { get; set; } = "";
    public Dictionary<string, string> Ratings { get; set; } = [];
    public List<PinInfo> Pins { get; set; } = [];
    public List<string> Uses { get; set; } = [];
    public List<string> Mistakes { get; set; } = [];
    public List<string> Alternatives { get; set; } = [];
    /// <summary>Logic level of its signal pins (V).</summary>
    public double? LogicV { get; set; }
    /// <summary>Inputs accept 5 V even though the logic is 3.3 V.</summary>
    public bool FiveVTolerant { get; set; }
    /// <summary>Voltage its outputs drive (e.g. HC-SR04 echo = 5 V); 0 = follows the supply / open collector.</summary>
    public double? OutputV { get; set; }
    public double CurrentmA { get; set; }
    public double PeakmA { get; set; }
    public List<string> I2c { get; set; } = [];
    public bool OnboardPullups { get; set; }
    public bool NeedsDecoupling { get; set; }
    public bool Inductive { get; set; }
    /// <summary>Has built-in flyback/clamp diodes (driver modules).</summary>
    public bool Flyback { get; set; }
    public string? Safety { get; set; }
    /// <summary>Gate voltage at which Rds(on) is specified (MOSFETs).</summary>
    public double? VgsRated { get; set; }
    /// <summary>Highest supply voltage the part accepts (e.g. 3.6 V radios).</summary>
    public double? MaxSupplyV { get; set; }

    public string ToMarkdown()
    {
        var sb = new StringBuilder($"## {Name}\n*{Category}*{(Price is { } p ? $" · about ${p:0.##}" : "")}\n\n{Summary}\n\n**How it works:** {How}\n");
        if (Ratings.Count > 0) { sb.AppendLine("\n| Rating | Value |\n|---|---|"); foreach (var (k, v) in Ratings) sb.AppendLine($"| {k} | {v} |"); }
        if (Pins.Count > 0) { sb.AppendLine("\n| Pin | Function |\n|---|---|"); foreach (var pin in Pins) sb.AppendLine($"| {pin.Pin} | {pin.Fn} |"); }
        if (I2c.Count > 0) sb.AppendLine($"\nI²C address: {string.Join(", ", I2c)}{(OnboardPullups ? " (module has pull-ups)" : "")}");
        if (Uses.Count > 0) sb.AppendLine($"\n**Typical uses:** {string.Join("; ", Uses)}");
        if (Mistakes.Count > 0) { sb.AppendLine("\n**Common mistakes:**"); foreach (var m in Mistakes) sb.AppendLine($"- {m}"); }
        if (Alternatives.Count > 0) sb.AppendLine($"\n**Alternatives:** {string.Join(", ", Alternatives.Select(a => ComponentLibrary.Get(a)?.Name ?? a))}");
        if (Safety is "lipo" or "lithium") sb.AppendLine($"\n⚠ {ElectronicsSafety.Lithium}");
        sb.AppendLine($"\n_{CalcResult.DatasheetNote}_");
        return sb.ToString();
    }
}

public static class ElectronicsSafety
{
    public const string Lithium = "Lithium batteries: charge with a proper (balance) charger, never unattended; do not puncture, crush or short them; stop at 3.0–3.3 V per cell; store at about 3.8 V per cell in a fire-safe bag; fuse the positive lead. A puffed pack must not be used.";
    public const string Mains = "MAINS VOLTAGE (AC wall power) can kill. JARVIS explains concepts only and will not give wiring instructions for mains. Use certified modules in a closed, earthed enclosure, and have a qualified electrician do any mains wiring.";
    public const string FirstPower = "First power-on: use a bench supply with a current limit (or a fuse), start with the limit low, and keep a hand near the switch.";
}

/// <summary>Loads and searches the component knowledge base.</summary>
public static class ComponentLibrary
{
    private static readonly Lazy<List<ComponentInfo>> _all = new(Load);
    public static IReadOnlyList<ComponentInfo> All => _all.Value;

    private static List<ComponentInfo> Load()
    {
        using var s = typeof(ComponentLibrary).Assembly.GetManifestResourceStream("Jarvis.Electronics.components.json")
                      ?? throw new InvalidOperationException("components.json resource missing");
        return JsonSerializer.Deserialize<List<ComponentInfo>>(s, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
    }

    public static ComponentInfo? Get(string? keyOrAlias)
    {
        if (string.IsNullOrWhiteSpace(keyOrAlias)) return null;
        var q = Norm(keyOrAlias);
        return All.FirstOrDefault(c => Norm(c.Key) == q) ?? All.FirstOrDefault(c => c.Aliases.Any(a => Norm(a) == q)) ?? All.FirstOrDefault(c => Norm(c.Name) == q);
    }

    /// <summary>Best matches for a free-text query ("ultrasonic", "esp32 devkit", "motor driver 2A").</summary>
    public static IReadOnlyList<ComponentInfo> Search(string query, int max = 5)
    {
        if (Get(query) is { } exact) return [exact];
        var words = query.ToLowerInvariant().Split([' ', ',', '-', '/'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).ToList();
        if (words.Count == 0) return [];
        return All.Select(c => (c, score: words.Sum(w =>
                    (Norm(c.Key).Contains(Norm(w)) ? 5 : 0) + (c.Aliases.Any(a => a.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 4 : 0) +
                    (c.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ? 3 : 0) + (c.Category.Contains(w, StringComparison.OrdinalIgnoreCase) ? 2 : 0) +
                    (c.Summary.Contains(w, StringComparison.OrdinalIgnoreCase) ? 1 : 0))))
            .Where(x => x.score > 0).OrderByDescending(x => x.score).Take(max).Select(x => x.c).ToList();
    }

    /// <summary>FR-EL10: side-by-side table of the ratings the parts share, plus price and logic level.</summary>
    public static string Compare(IReadOnlyList<ComponentInfo> parts)
    {
        var sb = new StringBuilder("| | " + string.Join(" | ", parts.Select(p => p.Name)) + " |\n|---|" + string.Concat(parts.Select(_ => "---|")) + "\n");
        sb.AppendLine("| Category | " + string.Join(" | ", parts.Select(p => p.Category)) + " |");
        sb.AppendLine("| Logic level | " + string.Join(" | ", parts.Select(p => p.LogicV is { } v ? $"{v} V{(p.FiveVTolerant && v < 5 ? " (5 V tolerant)" : "")}" : "—")) + " |");
        foreach (var key in parts.SelectMany(p => p.Ratings.Keys).Distinct())
            sb.AppendLine($"| {key} | " + string.Join(" | ", parts.Select(p => p.Ratings.TryGetValue(key, out var v) ? v : "—")) + " |");
        sb.AppendLine("| Price (approx.) | " + string.Join(" | ", parts.Select(p => p.Price is { } pr ? $"${pr:0.##}" : "—")) + " |");
        sb.AppendLine("| Watch out for | " + string.Join(" | ", parts.Select(p => p.Mistakes.FirstOrDefault() ?? "—")) + " |");
        return sb.ToString();
    }

    private static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
}
