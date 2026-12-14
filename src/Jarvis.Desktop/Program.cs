using System.Text.Json;
using System.Text.Json.Nodes;
using Jarvis.Core.Desktop;
using Jarvis.Desktop;

// JSON-lines protocol: {"id":1,"op":"observe",...} -> {"id":1,"ok":true,"result":...} | {"id":1,"ok":false,"error":"..."}
// Exits when stdin closes (the JARVIS server stopped or released the helper).
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
using var desktop = new WindowsDesktop();
var stdout = Console.Out;
Console.SetOut(TextWriter.Null); // only protocol lines go to stdout

while (Console.In.ReadLine() is { } line)
{
    JsonObject reply;
    long id = 0;
    try
    {
        var req = JsonNode.Parse(line)!.AsObject();
        id = req["id"]?.GetValue<long>() ?? 0;
        string? S(string k) => req[k]?.GetValue<string>();
        object? result = S("op") switch
        {
            "ping" => desktop.Platform,
            "observe" => await desktop.ObserveAsync(S("window"), req["screenshot"]?.GetValue<bool>() ?? false, default),
            "focus" => await desktop.FocusAsync(S("window") ?? "", default),
            "launch" => await desktop.LaunchAsync(S("app") ?? "", default),
            "click" => await desktop.ClickAsync(req["elementId"]!.GetValue<int>(), default),
            "type" => await desktop.TypeAsync(req["elementId"]?.GetValue<int>(), S("text") ?? "", default),
            "keys" => await desktop.KeysAsync(S("keys") ?? "", default),
            "tookOver" => desktop.UserTookOver(),
            "getClipboard" => await desktop.GetClipboardAsync(default),
            "setClipboard" => await SetClip(S("text") ?? ""),
            var op => throw new InvalidOperationException($"Unknown op \"{op}\"."),
        };
        reply = new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = JsonSerializer.SerializeToNode(result, json) };
    }
    catch (Exception ex)
    {
        reply = new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = ex.Message };
    }
    stdout.WriteLine(reply.ToJsonString());
    stdout.Flush();
}

async Task<bool> SetClip(string text) { await desktop.SetClipboardAsync(text, default); return true; }
