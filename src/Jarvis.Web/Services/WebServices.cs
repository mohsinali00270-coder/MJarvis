using System.Security.Claims;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Components.Authorization;

namespace Jarvis.Web.Services;

/// <summary>
/// Renders model output as Markdown. Raw HTML is escaped and only http(s)/mailto/relative links are kept,
/// because model output is untrusted (it may echo injected web or email content).
/// </summary>
public sealed class MarkdownRenderer
{
    private readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    public string ToHtml(string markdown)
    {
        var doc = Markdown.Parse(markdown ?? "", _pipeline);
        foreach (var link in doc.Descendants<LinkInline>())
        {
            if (!IsSafeUrl(link.Url)) link.Url = "#";
        }
        foreach (var auto in doc.Descendants<AutolinkInline>())
        {
            if (!auto.IsEmail && !IsSafeUrl(auto.Url)) auto.Url = "#";
        }
        return doc.ToHtml(_pipeline);
    }

    internal static bool IsSafeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        var u = url.Trim();
        if (u.StartsWith('#') || (u.StartsWith('/') && !u.StartsWith("//"))) return true;
        return Uri.TryCreate(u, UriKind.Absolute, out var abs)
               && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps || abs.Scheme == Uri.UriSchemeMailto);
    }
}

/// <summary>Resolves the signed-in user's id inside interactive components.</summary>
public sealed class CurrentUser(AuthenticationStateProvider auth)
{
    public async Task<string> GetIdAsync()
    {
        var state = await auth.GetAuthenticationStateAsync();
        return state.User.FindFirstValue(ClaimTypes.NameIdentifier)
               ?? throw new UnauthorizedAccessException("Not signed in.");
    }

    public async Task<string> GetNameAsync()
    {
        var state = await auth.GetAuthenticationStateAsync();
        return state.User.Identity?.Name ?? "";
    }
}
