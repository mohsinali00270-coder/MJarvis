using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jarvis.Core.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Voice;

public sealed class VoiceOptions
{
    /// <summary>Use the local voice sidecar (jarvis-voice: faster-whisper, Piper, openWakeWord).</summary>
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "http://127.0.0.1:8765";
    /// <summary>Shared secret sent as X-Voice-Token; set the same VOICE_TOKEN for the sidecar.</summary>
    public string? Token { get; set; }
    public int MaxUploadMb { get; set; } = 10;
    /// <summary>When the sidecar cannot help, the browser's speech APIs may be used (never in private mode: they can send audio to the cloud).</summary>
    public bool AllowBrowserSpeech { get; set; } = true;
    public int MaxSpokenChars { get; set; } = 1500;
}

public sealed record VoiceStatus(
    [property: JsonPropertyName("stt")] bool Stt,
    [property: JsonPropertyName("tts")] bool Tts,
    [property: JsonPropertyName("wake")] bool Wake,
    [property: JsonPropertyName("detail")] string? Detail = null);

/// <summary>
/// Section 12 (voice): talks to the local sidecar. Audio never leaves the machine through this path,
/// so it is also used in private mode.
/// </summary>
public sealed partial class VoiceService(IHttpClientFactory http, IOptionsMonitor<VoiceOptions> options, TimeProvider time, ILogger<VoiceService> log)
{
    public const string ClientName = "voice";
    private VoiceStatus? _status;
    private DateTimeOffset _statusAt;

    public VoiceOptions Options => options.CurrentValue;

    private HttpClient Client()
    {
        var c = http.CreateClient(ClientName);
        c.BaseAddress = new Uri(Options.BaseUrl.TrimEnd('/') + "/");
        if (Options.Token is { Length: > 0 } t) c.DefaultRequestHeaders.Add("X-Voice-Token", t);
        return c;
    }

    /// <summary>What the sidecar can do; cached for 15 seconds.</summary>
    public async Task<VoiceStatus> StatusAsync(CancellationToken ct = default)
    {
        if (!Options.Enabled) return new VoiceStatus(false, false, false, "voice sidecar disabled (Jarvis:Voice:Enabled)");
        if (_status is { } cached && time.GetUtcNow() - _statusAt < TimeSpan.FromSeconds(15)) return cached;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            _status = await Client().GetFromJsonAsync<VoiceStatus>("health", timeout.Token) ?? new VoiceStatus(false, false, false, "empty answer");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            _status = new VoiceStatus(false, false, false, $"sidecar not reachable at {Options.BaseUrl}");
        }
        _statusAt = time.GetUtcNow();
        return _status;
    }

    /// <summary>Speech to text. <paramref name="contentType"/> is the browser's recording type, e.g. audio/webm.</summary>
    public async Task<string> TranscribeAsync(Stream audio, string contentType, string? language, CancellationToken ct)
    {
        if (!(await StatusAsync(ct)).Stt) throw new ToolException("Speech recognition is not available.");
        using var content = new MultipartFormDataContent();
        var body = new StreamContent(audio);
        body.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        content.Add(body, "audio", "speech" + Extension(contentType));
        if (language is { Length: > 0 }) content.Add(new StringContent(language), "language");
        using var res = await Client().PostAsync("stt", content, ct);
        if (!res.IsSuccessStatusCode) throw new ToolException($"Speech recognition failed ({(int)res.StatusCode}).");
        var json = await res.Content.ReadFromJsonAsync<SttResult>(ct);
        return json?.Text?.Trim() ?? "";
    }

    /// <summary>Text to speech: WAV bytes for the reply, cleaned of Markdown and shortened.</summary>
    public async Task<byte[]> SpeakAsync(string text, CancellationToken ct)
    {
        if (!(await StatusAsync(ct)).Tts) throw new ToolException("Speech output is not available.");
        var spoken = ForSpeech(text, Options.MaxSpokenChars);
        if (spoken.Length == 0) throw new ToolException("Nothing to say.");
        using var res = await Client().PostAsJsonAsync("tts", new { text = spoken }, ct);
        if (!res.IsSuccessStatusCode)
        {
            log.LogWarning("TTS failed with {Status}", (int)res.StatusCode);
            throw new ToolException($"Speech output failed ({(int)res.StatusCode}).");
        }
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>The WebSocket address of the sidecar's wake-word detector.</summary>
    public Uri WakeUri() => new(Regex.Replace(Options.BaseUrl.TrimEnd('/'), "^http", "ws") + "/wake");

    /// <summary>Plain sentences for speaking: code blocks, tables, links and Markdown marks are removed.</summary>
    public static string ForSpeech(string markdown, int max)
    {
        var s = CodeBlock().Replace(markdown, " (code shown on screen) ");
        s = TableRow().Replace(s, "");
        s = Link().Replace(s, "$1");
        s = Url().Replace(s, "a link");
        s = Marks().Replace(s, "");
        s = Spaces().Replace(s, " ").Trim();
        if (s.Length <= max) return s;
        var cut = s.LastIndexOfAny(['.', '!', '?'], max);
        return (cut > max / 2 ? s[..(cut + 1)] : s[..max]) + " The rest is on screen.";
    }

    private static string Extension(string contentType) => contentType switch
    {
        var c when c.Contains("webm") => ".webm",
        var c when c.Contains("ogg") => ".ogg",
        var c when c.Contains("wav") => ".wav",
        var c when c.Contains("mp4") || c.Contains("m4a") => ".m4a",
        _ => ".bin",
    };

    private sealed record SttResult([property: JsonPropertyName("text")] string? Text);

    [GeneratedRegex(@"```[\s\S]*?(```|$)")] private static partial Regex CodeBlock();
    [GeneratedRegex(@"^\s*\|.*\|\s*$", RegexOptions.Multiline)] private static partial Regex TableRow();
    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")] private static partial Regex Link();
    [GeneratedRegex(@"https?://\S+")] private static partial Regex Url();
    [GeneratedRegex(@"[*_`#>~]+|^\s*[-+]\s+|^\s*\d+\.\s+", RegexOptions.Multiline)] private static partial Regex Marks();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
