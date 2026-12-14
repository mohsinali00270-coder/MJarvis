using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jarvis.Infrastructure.Tools;

/// <summary>
/// Validates tool input against the subset of JSON Schema the built-in tools use:
/// type, properties, required, enum, items, additionalProperties=false.
/// </summary>
public static class SchemaValidator
{
    public static List<string> Validate(JsonObject schema, JsonNode? value)
    {
        var errors = new List<string>();
        Check(schema, value, "input", errors);
        return errors;
    }

    private static void Check(JsonObject schema, JsonNode? value, string path, List<string> errors)
    {
        var type = schema["type"]?.GetValue<string>();
        if (value is null)
        {
            errors.Add($"{path} is missing");
            return;
        }

        if (type is not null && !TypeMatches(type, value))
        {
            errors.Add($"{path} should be {type}, got {Describe(value)}");
            return;
        }

        if (schema["enum"] is JsonArray allowed && !allowed.Any(a => JsonNode.DeepEquals(a, value)))
            errors.Add($"{path} must be one of {allowed.ToJsonString()}");

        if (value is JsonObject obj)
        {
            var props = schema["properties"] as JsonObject;
            if (schema["required"] is JsonArray required)
            {
                foreach (var r in required.Select(r => r!.GetValue<string>()))
                    if (obj[r] is null) errors.Add($"{path}.{r} is required");
            }
            foreach (var (key, child) in obj)
            {
                if (props?[key] is JsonObject childSchema)
                {
                    if (child is not null) Check(childSchema, child, $"{path}.{key}", errors);
                }
                else if (schema["additionalProperties"] is JsonValue ap && ap.TryGetValue<bool>(out var allowedExtra) && !allowedExtra)
                {
                    errors.Add($"{path}.{key} is not a known field");
                }
            }
        }

        if (value is JsonArray arr && schema["items"] is JsonObject itemSchema)
        {
            for (var i = 0; i < arr.Count; i++) Check(itemSchema, arr[i], $"{path}[{i}]", errors);
        }
    }

    private static bool TypeMatches(string type, JsonNode value) => type switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "integer" => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number && IsWhole(n),
        "number" => value is JsonValue m && m.GetValueKind() == JsonValueKind.Number,
        _ => true,
    };

    private static bool IsWhole(JsonValue v) => v.TryGetValue<long>(out _) || (v.TryGetValue<double>(out var d) && Math.Abs(d % 1) < double.Epsilon);

    private static string Describe(JsonNode v) => v switch
    {
        JsonObject => "object",
        JsonArray => "array",
        JsonValue jv => jv.GetValueKind().ToString().ToLowerInvariant(),
        _ => "unknown",
    };
}
