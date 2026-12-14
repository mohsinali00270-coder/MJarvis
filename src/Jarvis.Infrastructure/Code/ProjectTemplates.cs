using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Infrastructure.Code;

/// <summary>
/// FR-G2 scaffolding. .NET templates run the real "dotnet new" in the sandbox (always matching the SDK version);
/// Django, React and Python templates are built in, so they work offline.
/// </summary>
public sealed record ProjectTemplate(
    string Id, string Name, string Description, string Kind,
    Func<string, List<List<string>>>? Commands = null,
    Func<string, Dictionary<string, string>>? Files = null,
    string? BuildNote = null);

public static partial class ProjectTemplates
{
    public static readonly IReadOnlyList<ProjectTemplate> All =
    [
        new("webapi", "ASP.NET Core Web API + xUnit tests", "Solution with a Web API project and an xUnit test project.", "dotnet",
            Commands: n =>
            [
                ["dotnet", "new", "sln", "-n", n],
                ["dotnet", "new", "webapi", "-n", $"{n}.Api", "-o", $"src/{n}.Api", "--no-restore"],
                ["dotnet", "new", "xunit", "-n", $"{n}.Tests", "-o", $"tests/{n}.Tests", "--no-restore"],
                ["dotnet", "sln", "add", $"src/{n}.Api/{n}.Api.csproj", $"tests/{n}.Tests/{n}.Tests.csproj"],
                ["dotnet", "add", $"tests/{n}.Tests/{n}.Tests.csproj", "reference", $"src/{n}.Api/{n}.Api.csproj"],
            ]),
        new("mvc", "ASP.NET Core MVC", "Model-View-Controller web app.", "dotnet",
            Commands: n => [["dotnet", "new", "mvc", "-n", n, "-o", ".", "--no-restore"]]),
        new("blazor", "Blazor Web App", "Blazor app with interactive server components.", "dotnet",
            Commands: n => [["dotnet", "new", "blazor", "-n", n, "-o", ".", "--no-restore"]]),
        new("console", "C# console app + xUnit tests", "Console app and test project in one solution.", "dotnet",
            Commands: n =>
            [
                ["dotnet", "new", "sln", "-n", n],
                ["dotnet", "new", "console", "-n", n, "-o", $"src/{n}", "--no-restore"],
                ["dotnet", "new", "xunit", "-n", $"{n}.Tests", "-o", $"tests/{n}.Tests", "--no-restore"],
                ["dotnet", "sln", "add", $"src/{n}/{n}.csproj", $"tests/{n}.Tests/{n}.Tests.csproj"],
                ["dotnet", "add", $"tests/{n}.Tests/{n}.Tests.csproj", "reference", $"src/{n}/{n}.csproj"],
            ]),
        new("maui", ".NET MAUI app", "Cross-platform app (Android, iOS, Windows, macOS).", "dotnet",
            Commands: n => [["dotnet", "new", "maui", "-n", n, "-o", ".", "--no-restore"]],
            BuildNote: "Needs the MAUI workload. The default sandbox image does not have it, so set Jarvis:Code:Sandbox:Images:dotnet to an image with the maui workload, or build it in Visual Studio."),
        new("django", "Django web app", "Django project with one app, a view, URL routes and tests.", "django", Files: Django),
        new("react", "React + TypeScript (Vite)", "Vite React app with TypeScript and Vitest.", "node", Files: React),
        new("python", "Python package + pytest", "A small package with a tests folder.", "python", Files: Python),
    ];

    public static ProjectTemplate? Get(string? id) => All.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NonWord();

    /// <summary>"my shop api" → "MyShopApi" (.NET) or "my_shop_api" (Python), always starting with a letter.</summary>
    public static string ProjectName(string raw, string kind)
    {
        var parts = NonWord().Split(raw).Where(p => p.Length > 0).ToList();
        if (parts.Count == 0) parts = ["App"];
        var name = kind is "python" or "django"
            ? string.Join('_', parts).ToLowerInvariant()
            : kind == "node" ? string.Join('-', parts).ToLowerInvariant()
            : string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        if (!char.IsLetter(name[0])) name = (kind == "dotnet" ? "App" : "app_") + name;
        return name.Length > 60 ? name[..60] : name;
    }

    private static Dictionary<string, string> Django(string n) => new()
    {
        ["requirements.txt"] = "Django>=5.1,<6.0\n",
        [".gitignore"] = "__pycache__/\n*.pyc\ndb.sqlite3\n.jarvis-deps/\n",
        ["manage.py"] = $$"""
            #!/usr/bin/env python
            import os
            import sys


            def main():
                os.environ.setdefault("DJANGO_SETTINGS_MODULE", "{{n}}.settings")
                from django.core.management import execute_from_command_line
                execute_from_command_line(sys.argv)


            if __name__ == "__main__":
                main()

            """,
        [$"{n}/__init__.py"] = "",
        [$"{n}/settings.py"] = $$"""
            import os
            from pathlib import Path

            BASE_DIR = Path(__file__).resolve().parent.parent

            # Set DJANGO_SECRET_KEY in production. The fallback is for local development only.
            SECRET_KEY = os.environ.get("DJANGO_SECRET_KEY", "dev-only-insecure-key-change-me")
            DEBUG = os.environ.get("DJANGO_DEBUG", "1") == "1"
            ALLOWED_HOSTS = os.environ.get("DJANGO_ALLOWED_HOSTS", "localhost,127.0.0.1,testserver").split(",")

            INSTALLED_APPS = [
                "django.contrib.admin",
                "django.contrib.auth",
                "django.contrib.contenttypes",
                "django.contrib.sessions",
                "django.contrib.messages",
                "django.contrib.staticfiles",
                "core",
            ]

            MIDDLEWARE = [
                "django.middleware.security.SecurityMiddleware",
                "django.contrib.sessions.middleware.SessionMiddleware",
                "django.middleware.common.CommonMiddleware",
                "django.middleware.csrf.CsrfViewMiddleware",
                "django.contrib.auth.middleware.AuthenticationMiddleware",
                "django.contrib.messages.middleware.MessageMiddleware",
                "django.middleware.clickjacking.XFrameOptionsMiddleware",
            ]

            ROOT_URLCONF = "{{n}}.urls"

            TEMPLATES = [
                {
                    "BACKEND": "django.template.backends.django.DjangoTemplates",
                    "DIRS": [],
                    "APP_DIRS": True,
                    "OPTIONS": {
                        "context_processors": [
                            "django.template.context_processors.request",
                            "django.contrib.auth.context_processors.auth",
                            "django.contrib.messages.context_processors.messages",
                        ],
                    },
                },
            ]

            WSGI_APPLICATION = "{{n}}.wsgi.application"

            DATABASES = {
                "default": {
                    "ENGINE": "django.db.backends.sqlite3",
                    "NAME": BASE_DIR / "db.sqlite3",
                }
            }

            LANGUAGE_CODE = "en-us"
            TIME_ZONE = "UTC"
            USE_I18N = True
            USE_TZ = True
            STATIC_URL = "static/"
            DEFAULT_AUTO_FIELD = "django.db.models.BigAutoField"

            """,
        [$"{n}/urls.py"] = """
            from django.contrib import admin
            from django.urls import include, path

            urlpatterns = [
                path("admin/", admin.site.urls),
                path("", include("core.urls")),
            ]

            """,
        [$"{n}/wsgi.py"] = $$"""
            import os

            from django.core.wsgi import get_wsgi_application

            os.environ.setdefault("DJANGO_SETTINGS_MODULE", "{{n}}.settings")
            application = get_wsgi_application()

            """,
        [$"{n}/asgi.py"] = $$"""
            import os

            from django.core.asgi import get_asgi_application

            os.environ.setdefault("DJANGO_SETTINGS_MODULE", "{{n}}.settings")
            application = get_asgi_application()

            """,
        ["core/__init__.py"] = "",
        ["core/apps.py"] = """
            from django.apps import AppConfig


            class CoreConfig(AppConfig):
                default_auto_field = "django.db.models.BigAutoField"
                name = "core"

            """,
        ["core/views.py"] = """
            from django.http import JsonResponse


            def health(request):
                return JsonResponse({"status": "ok"})

            """,
        ["core/urls.py"] = """
            from django.urls import path

            from . import views

            urlpatterns = [
                path("", views.health, name="health"),
            ]

            """,
        ["core/tests.py"] = """
            from django.test import SimpleTestCase


            class HealthTests(SimpleTestCase):
                def test_health_returns_ok(self):
                    response = self.client.get("/")
                    self.assertEqual(response.status_code, 200)
                    self.assertEqual(response.json(), {"status": "ok"})

            """,
        ["README.md"] = $"# {n}\n\nDjango project created by JARVIS.\n\n```bash\npip install -r requirements.txt\npython manage.py runserver\npython manage.py test\n```\n",
    };

    private static Dictionary<string, string> React(string n) => new()
    {
        ["package.json"] = $$"""
            {
              "name": "{{n}}",
              "private": true,
              "version": "0.1.0",
              "type": "module",
              "scripts": {
                "dev": "vite",
                "build": "tsc --noEmit && vite build",
                "preview": "vite preview",
                "test": "vitest run"
              },
              "dependencies": {
                "react": "^18.3.1",
                "react-dom": "^18.3.1"
              },
              "devDependencies": {
                "@types/react": "^18.3.12",
                "@types/react-dom": "^18.3.1",
                "@vitejs/plugin-react": "^4.3.4",
                "typescript": "^5.6.3",
                "vite": "^5.4.11",
                "vitest": "^2.1.8"
              }
            }

            """,
        ["tsconfig.json"] = """
            {
              "compilerOptions": {
                "target": "ES2020",
                "lib": ["ES2020", "DOM", "DOM.Iterable"],
                "module": "ESNext",
                "moduleResolution": "bundler",
                "jsx": "react-jsx",
                "strict": true,
                "skipLibCheck": true,
                "noEmit": true,
                "isolatedModules": true,
                "types": ["vite/client"]
              },
              "include": ["src"]
            }

            """,
        ["vite.config.ts"] = """
            import { defineConfig } from "vite";
            import react from "@vitejs/plugin-react";

            export default defineConfig({
              plugins: [react()],
            });

            """,
        ["index.html"] = $$"""
            <!doctype html>
            <html lang="en">
              <head>
                <meta charset="UTF-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <title>{{n}}</title>
              </head>
              <body>
                <div id="root"></div>
                <script type="module" src="/src/main.tsx"></script>
              </body>
            </html>

            """,
        ["src/main.tsx"] = """
            import { StrictMode } from "react";
            import { createRoot } from "react-dom/client";
            import App from "./App";

            createRoot(document.getElementById("root")!).render(
              <StrictMode>
                <App />
              </StrictMode>,
            );

            """,
        ["src/App.tsx"] = """
            import { useState } from "react";
            import { greeting } from "./greeting";

            export default function App() {
              const [name, setName] = useState("world");
              return (
                <main style={{ fontFamily: "system-ui", padding: 24 }}>
                  <h1>{greeting(name)}</h1>
                  <input value={name} onChange={(e) => setName(e.target.value)} aria-label="Name" />
                </main>
              );
            }

            """,
        ["src/greeting.ts"] = """
            export function greeting(name: string): string {
              const trimmed = name.trim();
              return `Hello, ${trimmed.length > 0 ? trimmed : "world"}!`;
            }

            """,
        ["src/greeting.test.ts"] = """
            import { describe, expect, it } from "vitest";
            import { greeting } from "./greeting";

            describe("greeting", () => {
              it("greets by name", () => {
                expect(greeting("Ada")).toBe("Hello, Ada!");
              });

              it("falls back to world", () => {
                expect(greeting("  ")).toBe("Hello, world!");
              });
            });

            """,
        [".gitignore"] = "node_modules/\ndist/\n",
        ["README.md"] = $"# {n}\n\nReact + TypeScript app created by JARVIS.\n\n```bash\nnpm install\nnpm run dev\nnpm test\n```\n",
    };

    private static Dictionary<string, string> Python(string n) => new()
    {
        ["requirements.txt"] = "# Runtime dependencies, one per line.\n",
        [$"{n}/__init__.py"] = "\"\"\"" + n + " package.\"\"\"\n",
        [$"{n}/core.py"] = """
            def add(a: float, b: float) -> float:
                \"\"\"Return the sum of a and b.\"\"\"
                return a + b

            """.Replace("\\\"", "\""),
        ["tests/__init__.py"] = "",
        ["tests/test_core.py"] = $$"""
            from {{n}}.core import add


            def test_add():
                assert add(2, 3) == 5

            """,
        [".gitignore"] = "__pycache__/\n.pytest_cache/\n.jarvis-deps/\n",
        ["README.md"] = $"# {n}\n\nPython package created by JARVIS.\n\n```bash\npython -m pytest\n```\n",
    };

    /// <summary>Writes a built-in template; raw string literals keep their indentation stripped already.</summary>
    public static void WriteFiles(string root, Dictionary<string, string> files)
    {
        foreach (var (rel, content) in files)
        {
            var full = ProjectFiles.SafeJoin(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
        }
    }
}
