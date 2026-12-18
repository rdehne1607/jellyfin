using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.DbConfiguration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql;

namespace Jellyfin.Database.Providers.PostgreSQL;

/// <summary>
/// Configures Jellyfin to use PostgreSQL.
/// </summary>
[JellyfinDatabaseProviderKey("Jellyfin-PostgreSQL")]
public sealed class PostgreSQLDatabaseProvider : IJellyfinDatabaseProvider
{
    private static readonly CaseInsensitiveLikeInterceptor _likeInterceptor = new();

    /// <inheritdoc/>
    public IDbContextFactory<JellyfinDbContext>? DbContextFactory { get; set; }

    /// <inheritdoc/>
    public bool RequiresExternalMigrationBackup => true;

    /// <inheritdoc/>
    public void Initialise(DbContextOptionsBuilder options, DatabaseConfigurationOptions databaseConfiguration)
    {
        var connectionString = databaseConfiguration.CustomProviderOptions?.ConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Jellyfin-PostgreSQL requires CustomProviderOptions/ConnectionString in database.xml.");
        }

        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database))
        {
            throw new InvalidOperationException("The PostgreSQL connection string must specify Host and Database.");
        }

        // Compiling the many subqueries in played-state filters can take longer than the
        // command timeout, even on small libraries. Respect explicit session options.
        settings.Options ??= "-c jit=off";
        ConfigureOptions(options, settings.ConnectionString);
    }

    internal static void ConfigureOptions(DbContextOptionsBuilder options, string connectionString)
    {
        options.UseNpgsql(connectionString, pg => pg.MigrationsAssembly(typeof(PostgreSQLDatabaseProvider).Assembly))
            .AddInterceptors(_likeInterceptor);
    }

    /// <inheritdoc/>
    public void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // Media metadata may supply local or unspecified times. PostgreSQL timestamptz requires UTC.
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        // RowVersion is incremented by Jellyfin, independent of PostgreSQL's xmin system column.
        configurationBuilder.Properties<uint>().HaveConversion<long>();
    }

    /// <inheritdoc/>
    public void OnModelCreating(ModelBuilder modelBuilder)
    {
    }

    /// <inheritdoc/>
    /// <remarks>Leave vacuuming to PostgreSQL autovacuum.</remarks>
    public Task RunScheduledOptimisation(CancellationToken cancellationToken) => RefreshStatistics(cancellationToken);

    /// <inheritdoc/>
    public async Task RefreshStatistics(CancellationToken cancellationToken)
    {
        if (DbContextFactory is null)
        {
            return;
        }

        var context = await DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var sql = context.GetService<ISqlGenerationHelper>();
            var tables = context.Model.GetRelationalModel().Tables.Select(t => sql.DelimitIdentifier(t.Name, t.Schema));
            var command = $"ANALYZE {string.Join(", ", tables)}";
            await context.Database.ExecuteSqlRawAsync(command, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public Task RunShutdownTask(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc/>
    public Task<string> MigrationBackupFast(CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <inheritdoc/>
    public Task RestoreBackupFast(string key, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <inheritdoc/>
    public Task DeleteBackup(string key) => throw new NotSupportedException();

    /// <inheritdoc/>
    public async Task PurgeDatabase(JellyfinDbContext dbContext, IEnumerable<string>? tableNames)
    {
        var sql = dbContext.GetService<ISqlGenerationHelper>();
        // The restore service lists DbSets. Include their cascade dependents without a DbSet
        // (e.g. HomeSection), since TRUNCATE does not follow ON DELETE CASCADE.
        var requested = tableNames?.ToHashSet(StringComparer.Ordinal);
        var tables = dbContext.Model.GetRelationalModel().Tables
            .Where(table => requested is null || requested.Contains(table.Name)
                || table.ForeignKeyConstraints.Any(fk => fk.OnDeleteAction == ReferentialAction.Cascade && requested.Contains(fk.PrincipalTable.Name)))
            .Select(table => sql.DelimitIdentifier(table.Name, table.Schema))
            .ToArray();
        if (tables.Length > 0)
        {
            // Truncate all related tables together, without cascading to tables outside the model.
            var command = $"TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY";
            await dbContext.Database.ExecuteSqlRawAsync(command).ConfigureAwait(false);
        }
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        value => value.ToUniversalTime(),
        value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
