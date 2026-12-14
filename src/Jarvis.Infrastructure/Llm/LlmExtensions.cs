using System.Text;
using System.Text.Json.Nodes;
using Jarvis.Core.Llm;

namespace Jarvis.Infrastructure.Llm;

public sealed record LlmCompletion(string Text, string Provider, string Model, int Tokens);

public static class LlmExtensions
{
    /// <summary>Collects a routed stream into one string (planner, classifier, compose steps).</summary>
    public static async Task<LlmCompletion> CompleteAsync(this IModelRouter router, LlmRequest request, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        string provider = "", model = "";
        int tokens = 0;
        await foreach (var c in router.StreamAsync(request, ct))
        {
            provider = c.Provider;
            model = c.Model;
            if (c.Chunk.IsFinal) tokens = (c.Chunk.PromptTokens ?? 0) + (c.Chunk.CompletionTokens ?? 0);
            else sb.Append(c.Chunk.Text);
        }
        return new LlmCompletion(sb.ToString(), provider, model, tokens);
    }

    /// <summary>
    /// Pulls the first JSON object out of a model reply, tolerating ```json fences,
    /// reasoning text before or after it, and &lt;think&gt; blocks.
    /// </summary>
    public static JsonObject? ExtractJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = System.Text.RegularExpressions.Regex.Replace(text, "<think>.*?</think>", "", System.Text.RegularExpressions.RegexOptions.Singleline);

        for (var start = t.IndexOf('{'); start >= 0; start = t.IndexOf('{', start + 1))
        {
            var end = MatchingBrace(t, start);
            if (end < 0) continue;
            try
            {
                if (JsonNode.Parse(t[start..(end + 1)]) is JsonObject obj) return obj;
            }
            catch (System.Text.Json.JsonException) { }
        }
        return null;
    }

    private static int MatchingBrace(string s, int start)
    {
        int depth = 0;
        bool inString = false, escape = false;
        for (var i = start; i < s.Length; i++)
        {
            var ch = s[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (ch == '\\') escape = true;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') inString = true;
            else if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return i;
        }
        return -1;
    }
}
