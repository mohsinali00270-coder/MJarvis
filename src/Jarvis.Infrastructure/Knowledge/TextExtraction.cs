using Jarvis.Core.Llm;
using Jarvis.Core.Tools;
using Jarvis.Infrastructure.Code;
using Jarvis.Infrastructure.Llm;
using Jarvis.Infrastructure.Options;
using Jarvis.Infrastructure.Tools;
using Microsoft.Extensions.Options;

namespace Jarvis.Infrastructure.Knowledge;

/// <summary>FR-M1 / FR-C7: text from PDF, DOCX, XLSX, PPTX, Markdown, code, web pages and images.</summary>
public sealed class TextExtraction(IModelRouter router, IHttpClientFactory httpFactory, IOptionsMonitor<ToolsOptions> toolOptions)
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".gif" };
    public static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".docx", ".xlsx", ".pptx" };

    public static bool IsSupported(string path)
    {
        var ext = Path.GetExtension(path);
        return DocumentExtensions.Contains(ext) || ImageExtensions.Contains(ext) || ProjectFiles.LanguageOf(path) is not null
               || ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) || ext.Equals(".log", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> FromFileAsync(string path, bool privateMode, CancellationToken ct)
    {
        if (!File.Exists(path)) throw new ToolException($"File not found: {Path.GetFileName(path)}");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ImageExtensions.Contains(ext)) return await DescribeImageAsync(path, privateMode, ct);
        return ext switch
        {
            ".pdf" => DocReadTool.ReadPdf(path, int.MaxValue),
            ".docx" => DocReadTool.ReadDocx(path),
            ".xlsx" => DocReadTool.ReadXlsx(path, 5_000_000),
            ".pptx" => DocReadTool.ReadPptx(path),
            _ => ProjectFiles.ReadText(path) ?? throw new ToolException($"{Path.GetFileName(path)} is a binary file that cannot be indexed."),
        };
    }

    /// <summary>Downloads a page (public internet only, SSRF-guarded) and returns its title and text. PDFs are saved and extracted.</summary>
    public async Task<(string Title, string Text)> FromUrlAsync(string url, string saveDir, CancellationToken ct)
    {
        var uri = SafeWeb.ParseUrl(url);
        var http = httpFactory.CreateClient(SafeWeb.HttpClientName);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd(SafeWeb.UserAgent);
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) { throw new ToolException($"Could not fetch {uri.Host}: {ex.Message}"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ToolException($"Timed out fetching {uri}"); }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode) throw new ToolException($"{uri} returned HTTP {(int)resp.StatusCode}.");
            var type = resp.Content.Headers.ContentType?.MediaType ?? "";
            var max = toolOptions.CurrentValue.FetchMaxBytes * 4L;
            if (type == "application/pdf" || uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(saveDir);
                var pdf = Path.Combine(saveDir, "page.pdf");
                await using (var file = File.Create(pdf))
                await using (var stream = await resp.Content.ReadAsStreamAsync(ct))
                    await CopyLimitedAsync(stream, file, max, ct);
                return (Path.GetFileName(uri.AbsolutePath), DocReadTool.ReadPdf(pdf, int.MaxValue));
            }
            using var ms = new MemoryStream();
            await using (var stream = await resp.Content.ReadAsStreamAsync(ct)) await CopyLimitedAsync(stream, ms, max, ct);
            var body = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            if (type.Contains("html") || body.TrimStart().StartsWith('<'))
            {
                var (title, text) = WebFetchTool.HtmlToText(body);
                return (title.Length > 0 ? title : uri.Host, text);
            }
            return (uri.Host + uri.AbsolutePath, body);
        }
    }

    private static async Task CopyLimitedAsync(Stream from, Stream to, long max, CancellationToken ct)
    {
        var buf = new byte[81920];
        long total = 0;
        int n;
        while ((n = await from.ReadAsync(buf, ct)) > 0)
        {
            total += n;
            if (total > max) throw new ToolException($"The download is larger than {max / 1_000_000} MB.");
            await to.WriteAsync(buf.AsMemory(0, n), ct);
        }
    }

    /// <summary>Images become searchable text through the Vision route (Gemini Flash or a local vision model).</summary>
    private async Task<string> DescribeImageAsync(string path, bool privateMode, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (bytes.Length > 8_000_000) throw new ToolException("Images larger than 8 MB are not indexed.");
        var mime = Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/jpeg" };
        try
        {
            var r = await router.CompleteAsync(new LlmRequest
            {
                TaskType = LlmTaskType.Vision,
                PrivateMode = privateMode,
                Temperature = 0,
                Messages =
                [
                    new LlmMessage("user",
                        "Describe this image for a search index. First transcribe ALL visible text exactly (labels, numbers, code, handwriting). " +
                        "Then describe what it shows: objects, diagram structure, chart values, people's actions. Plain text, no preamble.")
                    {
                        Images = [$"data:{mime};base64,{Convert.ToBase64String(bytes)}"],
                    },
                ],
            }, ct);
            return $"Image: {Path.GetFileName(path)}\n\n{r.Text.Trim()}";
        }
        catch (AllProvidersFailedException ex)
        {
            throw new ToolException("No vision model is available to read the image: " + string.Join(" | ", ex.Attempts));
        }
    }
}
