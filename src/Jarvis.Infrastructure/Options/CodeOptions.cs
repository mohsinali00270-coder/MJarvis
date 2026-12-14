namespace Jarvis.Infrastructure.Options;

public enum SandboxMode
{
    /// <summary>SEC-4 default: every build, run and test happens in a locked-down Docker container.</summary>
    Docker,
    /// <summary>UNSAFE: runs allow-listed build commands directly on this machine. Only for machines without Docker.</summary>
    Local,
    /// <summary>Never run code; jobs stop after generation and show the diff unbuilt.</summary>
    Disabled,
}

/// <summary>Bound from "Jarvis:Code".</summary>
public sealed class CodeOptions
{
    /// <summary>Where new and uploaded projects go. Default: &lt;workspace&gt;/projects.</summary>
    public string? ProjectsFolder { get; set; }
    /// <summary>FR-G5: build/test/fix attempts per pass.</summary>
    public int MaxFixIterations { get; set; } = 5;
    public int MaxConcurrentJobs { get; set; } = 2;
    /// <summary>Characters of project context sent with plan/generate/fix prompts.</summary>
    public int ContextChars { get; set; } = 60_000;
    /// <summary>Files larger than this are listed but never sent to the model or edited.</summary>
    public int MaxFileChars { get; set; } = 120_000;
    /// <summary>Refuse to stage projects larger than this (bin/obj/node_modules excluded).</summary>
    public long MaxProjectBytes { get; set; } = 300_000_000;
    public SandboxOptions Sandbox { get; set; } = new();
}

public sealed class SandboxOptions
{
    public SandboxMode Mode { get; set; } = SandboxMode.Docker;
    public string DockerPath { get; set; } = "docker";
    public int MemoryMb { get; set; } = 2048;
    public double Cpus { get; set; } = 2;
    public int PidsLimit { get; set; } = 512;
    /// <summary>Per command (restore, build or test).</summary>
    public int TimeoutSeconds { get; set; } = 300;
    /// <summary>Package restore (dotnet restore, npm install, pip install) may use the network; build, run and test never do.</summary>
    public bool AllowNetworkForRestore { get; set; } = true;
    /// <summary>Optional container user, e.g. "1000:1000". Default: the image's user, with all capabilities dropped.</summary>
    public string? User { get; set; }
    /// <summary>
    /// When JARVIS itself runs in a container and talks to the host's Docker daemon, bind mounts need host paths.
    /// Map the data folder prefix inside the container to the host folder, e.g. "/app/data=/srv/jarvis/data".
    /// </summary>
    public string? HostPathMap { get; set; }
    public Dictionary<string, string> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dotnet"] = "mcr.microsoft.com/dotnet/sdk:10.0",
        ["node"] = "node:22-alpine",
        ["python"] = "python:3.12-slim",
    };
}
