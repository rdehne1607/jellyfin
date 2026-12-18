using Jellyfin.Database.Providers.PostgreSQL.Migrations;
using Jellyfin.Database.Providers.Sqlite.Migrations;
using Jellyfin.Server.Implementations.Migrations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.EfMigrations;

public class EfMigrationTests
{
    [Fact]
    public void CheckForUnappliedMigrations_SqLite()
    {
        var dbDesignContext = new SqliteDesignTimeJellyfinDbFactory();
        var context = dbDesignContext.CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges(), "There are unapplied changes to the EFCore model for SQLite. Please create a Migration.");
    }

    [Fact]
    public void CheckForUnappliedMigrations_PostgreSQL()
    {
        using var context = new PostgreSQLDesignTimeJellyfinDbFactory().CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges(), "Please create a PostgreSQL migration for the pending model changes.");
    }
}
