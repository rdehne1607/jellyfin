using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Database.Providers.PostgreSQL.Migrations;

/// <summary>
/// Builds the PostgreSQL model for EF migrations without requiring server configuration.
/// </summary>
internal sealed class PostgreSQLDesignTimeJellyfinDbFactory : IDesignTimeDbContextFactory<JellyfinDbContext>
{
    public JellyfinDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<JellyfinDbContext>();
        PostgreSQLDatabaseProvider.ConfigureOptions(options, "Host=localhost;Database=jellyfin");
        return new JellyfinDbContext(
            options.Options,
            NullLogger<JellyfinDbContext>.Instance,
            new PostgreSQLDatabaseProvider(),
            new NoLockBehavior(NullLogger<NoLockBehavior>.Instance));
    }
}
