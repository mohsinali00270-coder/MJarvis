using Jarvis.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Jarvis.Migrations.Sqlite;

/// <summary>Used only by `dotnet ef migrations add ... --project src/Jarvis.Migrations.Sqlite`.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<JarvisDbContext>
{
    public JarvisDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<JarvisDbContext>()
            .UseSqlite("Data Source=design-time.db", b => b.MigrationsAssembly(typeof(DesignTimeFactory).Assembly.GetName().Name))
            .Options);
}
