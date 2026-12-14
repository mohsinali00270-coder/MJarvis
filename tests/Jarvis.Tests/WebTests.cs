using System.Net;
using Jarvis.Web.Components.Pages.Account;
using Jarvis.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Jarvis.Tests;

public class MarkdownRendererTests
{
    private readonly MarkdownRenderer _md = new();

    [Fact]
    public void Escapes_raw_html_from_model_output()
    {
        var html = _md.ToHtml("hi <script>alert(1)</script> <img src=x onerror=alert(1)>");
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img", html);
    }

    [Theory]
    [InlineData("[click](javascript:alert(1))")]
    [InlineData("[click](data:text/html,<script>alert(1)</script>)")]
    [InlineData("[click](vbscript:msgbox)")]
    public void Neutralises_dangerous_links(string md)
    {
        var html = _md.ToHtml(md);
        Assert.DoesNotContain("javascript:", html);
        Assert.DoesNotContain("data:", html);
        Assert.DoesNotContain("vbscript:", html);
    }

    [Fact]
    public void Keeps_normal_links_and_code()
    {
        var html = _md.ToHtml("See [docs](https://learn.microsoft.com).\n\n```csharp\nvar x = 1 < 2;\n```");
        Assert.Contains("href=\"https://learn.microsoft.com\"", html);
        Assert.Contains("language-csharp", html);
        Assert.Contains("1 &lt; 2", html);
    }
}

public class LoginRedirectTests
{
    [Theory]
    [InlineData("/settings", "/settings")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData(null, "/")]
    public void Return_url_must_be_local(string? input, string expected) => Assert.Equal(expected, Login.SafeReturnUrl(input));
}

/// <summary>Boots the real app on a throw-away SQLite database.</summary>
public sealed class AppFactory : WebApplicationFactory<Program>
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "jarvis-test-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Jarvis:DataDirectory", DataDir);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(DataDir, recursive: true); } catch { /* sqlite file may still be locked on Windows */ }
    }
}

public class AppSmokeTests(AppFactory factory) : IClassFixture<AppFactory>
{
    private HttpClient Client() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task Health_is_public()
    {
        var r = await Client().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Theory]
    [InlineData("/api/conversations")]
    [InlineData("/api/providers")]
    [InlineData("/api/audit/export")]
    [InlineData("/api/voice/status")]
    [InlineData("/api/notifications")]
    [InlineData("/api/media/00000000000000000000000000000000/01.png")]
    public async Task Api_requires_sign_in(string url)
    {
        var r = await Client().GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Wake_word_socket_requires_sign_in()
    {
        var r = await Client().GetAsync("/ws/voice/wake");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Contains("/account/login", r.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Chat_page_redirects_to_login()
    {
        var r = await Client().GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Contains("/account/login", r.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Login_page_renders_and_offers_first_run_registration()
    {
        var html = await Client().GetStringAsync("/account/login");
        Assert.Contains("Sign in", html);
        Assert.Contains("/account/register", html);
    }
}
