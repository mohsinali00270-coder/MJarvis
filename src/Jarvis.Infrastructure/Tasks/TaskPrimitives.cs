using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jarvis.Core.Entities;
using Jarvis.Infrastructure.Tools;

namespace Jarvis.Infrastructure.Tasks;

/// <summary>A step as planned or edited by the user, before it runs.</summary>
public sealed record PlanStepDraft(string Title, string Tool, string InputJson);

public sealed record PlanDraft(string Title, IReadOnlyList<PlanStepDraft> Steps)
{
    /// <summary>Tokens the planner used to produce this plan (FR-O5).</summary>
    public int Tokens { get; init; }
}

public sealed record TaskChanged(Guid TaskId, string UserId);

/// <summary>In-process notifications so the task panel and chat cards update live (FR-C5).</summary>
public sealed class TaskEvents
{
    public event Action<TaskChanged>? Changed;
    public void Publish(Guid taskId, string userId) => Changed?.Invoke(new TaskChanged(taskId, userId));
}

/// <summary>
/// {{step:N}} references between steps. Output from untrusted steps taints the consumer (SEC-6);
/// for model-backed tools it is also fenced in &lt;untrusted_content&gt; tags.
/// </summary>
public static partial class TaskTemplates
{
    public const int MaxInlinedChars = 24_000;

    [GeneratedRegex(@"\{\{\s*step\s*:?\s*(\d+)\s*\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex Ref();

    public static IEnumerable<int> References(string? text) =>
        text is null ? [] : Ref().Matches(text).Select(m => int.Parse(m.Groups[1].Value)).Distinct();

    public sealed record Resolved(JsonObject Input, bool Tainted, IReadOnlyList<int> Missing);

    public static Resolved Resolve(string inputJson, IReadOnlyDictionary<int, TaskStep> done, bool fenceUntrusted)
    {
        var input = ParseObject(inputJson) ?? new JsonObject();
        bool tainted = false;
        var missing = new List<int>();

        JsonNode? Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var key in o.Select(kv => kv.Key).ToList()) o[key] = Walk(o[key]?.DeepClone());
                    return o;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++) a[i] = Walk(a[i]?.DeepClone());
                    return a;
                case JsonValue v when v.TryGetValue<string>(out var s) && s.Contains("{{"):
                    return JsonValue.Create(Ref().Replace(s, m =>
                    {
                        var n = int.Parse(m.Groups[1].Value);
                        if (!done.TryGetValue(n, out var step) || step.Status != JarvisTaskStatus.Done)
                        {
                            missing.Add(n);
                            return m.Value;
                        }
                        var text = step.OutputJson ?? "";
                        if (text.Length > MaxInlinedChars) text = text[..MaxInlinedChars] + "\n… [truncated]";
                        if (!step.Untrusted) return text;
                        tainted = true;
                        return fenceUntrusted ? Fence(text, $"step {n} ({step.Tool})") : text;
                    }));
                default:
                    return node;
            }
        }

        var resolved = (JsonObject)Walk(input)!;
        return new Resolved(resolved, tainted, missing.Distinct().ToList());
    }

    /// <summary>Wraps outside content as data; any tag inside it is neutralised so it cannot close the fence.</summary>
    public static string Fence(string text, string source)
    {
        var safe = Regex.Replace(text, @"<\s*/?\s*untrusted_content", "&lt;untrusted_content", RegexOptions.IgnoreCase);
        return $"<untrusted_content source=\"{source}\">\n{safe}\n</untrusted_content>";
    }

    public static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }
}

public static class PlanValidator
{
    /// <summary>
    /// Checks tools exist, inputs are JSON objects that match the tool schema (ignoring fields that hold templates),
    /// and {{step:N}} references only point to earlier steps. <paramref name="firstStepNo"/> is the number of the first draft step.
    /// </summary>
    public static List<string> Validate(IReadOnlyList<PlanStepDraft> steps, IToolRegistry registry, int maxSteps, int firstStepNo = 1)
    {
        var errors = new List<string>();
        if (steps.Count == 0) errors.Add("The plan has no steps.");
        if (steps.Count > maxSteps) errors.Add($"The plan has {steps.Count} steps; the limit is {maxSteps}.");

        for (var i = 0; i < steps.Count; i++)
        {
            var no = firstStepNo + i;
            var s = steps[i];
            var tool = registry.Get(s.Tool);
            if (tool is null)
            {
                errors.Add($"Step {no}: unknown tool '{s.Tool}'. Available: {string.Join(", ", registry.All.Select(t => t.Name))}.");
                continue;
            }
            var input = TaskTemplates.ParseObject(s.InputJson);
            if (input is null)
            {
                errors.Add($"Step {no}: input is not a valid JSON object.");
                continue;
            }
            foreach (var r in TaskTemplates.References(s.InputJson))
                if (r >= no) errors.Add($"Step {no}: {{{{step:{r}}}}} refers to a step that has not run yet.");

            // Fields containing templates are checked after substitution, at run time.
            var probe = (JsonObject)input.DeepClone();
            foreach (var key in probe.Where(kv => kv.Value is JsonValue v && v.TryGetValue<string>(out var str) && str.Contains("{{")).Select(kv => kv.Key).ToList())
                probe[key] = JsonValue.Create("x");
            foreach (var e in SchemaValidator.Validate(tool.InputSchema, probe))
                errors.Add($"Step {no} ({tool.Name}): {e}");
        }
        return errors;
    }
}
