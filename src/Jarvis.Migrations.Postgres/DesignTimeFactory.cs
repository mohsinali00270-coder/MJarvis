using Jarvis.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Jarvis.Migrations.Postgres;

/// <summary>Used only by `dotnet ef migrations add ... --project src/Jarvis.Migrations.Postgres`. No server is contacted.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<JarvisDbContext>
{
    public JarvisDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<JarvisDbContext>()
            .UseNpgsql("Host=localhost;Database=jarvis_design", b => b.MigrationsAssembly(typeof(DesignTimeFactory).Assembly.GetName().Name))
            .Options);
}
