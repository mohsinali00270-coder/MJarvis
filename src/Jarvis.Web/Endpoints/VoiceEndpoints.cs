using System.Net.WebSockets;
using System.Security.Claims;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Settings;
using Jarvis.Infrastructure.Voice;

namespace Jarvis.Web.Endpoints;

/// <summary>Section 12 (voice): speech to text, text to speech and the wake-word stream, all through the local sidecar.</summary>
public static class VoiceEndpoints
{
    public sealed record TtsRequest(string Text);

    public static void MapJarvisVoice(this WebApplication app)
    {
        var voice = app.MapGroup("/api/voice").RequireAuthorization();

        voice.MapGet("/status", async (ClaimsPrincipal u, VoiceService v, UserSettingsService settings, CancellationToken ct) =>
        {
            var s = await v.StatusAsync(ct);
            var privateMode = (await settings.GetAsync(Id(u), ct)).PrivateMode;
            // Browser speech APIs may send audio to a cloud service, so they are never offered in private mode.
            return Results.Ok(new { s.Stt, s.Tts, s.Wake, s.Detail, privateMode, browserFallback = v.Options.AllowBrowserSpeech && !privateMode });
        });

        // Raw audio body (audio/webm, audio/ogg, audio/wav). Non-simple content types cannot be posted cross-site without CORS, so no CSRF token is needed.
        voice.MapPost("/stt", async (HttpRequest req, VoiceService v, string? language, CancellationToken ct) =>
        {
            if (req.ContentType is not { } type || !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return Results.StatusCode(415);
            var max = v.Options.MaxUploadMb * 1024L * 1024;
            if (req.ContentLength > max) return Results.StatusCode(413);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = await req.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + n > max) return Results.StatusCode(413);
                ms.Write(buffer, 0, n);
            }
            if (ms.Length == 0) return Results.BadRequest(new { error = "No audio." });
            ms.Position = 0;
            try { return Results.Ok(new { text = await v.TranscribeAsync(ms, type, language, ct) }); }
            catch (ToolException ex) { return Results.Json(new { error = ex.Message }, statusCode: 503); }
            catch (HttpRequestException) { return Results.Json(new { error = "The voice sidecar is not reachable." }, statusCode: 503); }
        }).DisableAntiforgery();

        voice.MapPost("/tts", async (VoiceService v, TtsRequest body, CancellationToken ct) =>
        {
            try { return Results.File(await v.SpeakAsync(body.Text ?? "", ct), "audio/wav"); }
            catch (ToolException ex) { return Results.Json(new { error = ex.Message }, statusCode: 503); }
            catch (HttpRequestException) { return Results.Json(new { error = "The voice sidecar is not reachable." }, statusCode: 503); }
        });

        // Hands-free mode: the browser streams 16 kHz PCM; the sidecar answers {"wake": "...", "score": 0.9} when it hears the wake word.
        app.Map("/ws/voice/wake", async (HttpContext http, VoiceService v) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = 400; return; }
            // Cross-site WebSocket hijacking: only our own pages may connect.
            var origin = http.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || !string.Equals(o.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            {
                http.Response.StatusCode = 403;
                return;
            }
            if (!(await v.StatusAsync(http.RequestAborted)).Wake) { http.Response.StatusCode = 503; return; }

            using var upstream = new ClientWebSocket();
            if (v.Options.Token is { Length: > 0 } token) upstream.Options.SetRequestHeader("X-Voice-Token", token);
            try { await upstream.ConnectAsync(v.WakeUri(), http.RequestAborted); }
            catch (WebSocketException) { http.Response.StatusCode = 502; return; }
            using var client = await http.WebSockets.AcceptWebSocketAsync();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            var up = Pump(client, upstream, 64 * 1024, stop.Token);
            var down = Pump(upstream, client, 4 * 1024, stop.Token);
            await Task.WhenAny(up, down);
            stop.Cancel();
            await Close(client);
            await Close(upstream);
        }).RequireAuthorization();
    }

    private static async Task Pump(WebSocket from, WebSocket to, int maxMessage, CancellationToken ct)
    {
        var buffer = new byte[maxMessage];
        try
        {
            while (!ct.IsCancellationRequested && from.State == WebSocketState.Open && to.State == WebSocketState.Open)
            {
                var r = await from.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                await to.SendAsync(buffer.AsMemory(0, r.Count), r.MessageType, r.EndOfMessage, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
    }

    private static async Task Close(WebSocket ws)
    {
        if (ws.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, t.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
    }

    private static string Id(ClaimsPrincipal u) => u.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
}
