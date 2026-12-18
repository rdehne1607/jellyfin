using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Emby.Server.Implementations;
using Emby.Server.Implementations.Configuration;
using Emby.Server.Implementations.Serialization;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Database.Providers.PostgreSQL;
using Jellyfin.Server.Implementations.DatabaseConfiguration;
using Jellyfin.Server.Implementations.Extensions;
using Jellyfin.Server.Migrations;
using Jellyfin.Server.ServerSetupApp;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Jellyfin.Server.Tests.Migrations;

/// <summary>
/// Covers how the migration service treats the database of a server that has been set up before.
/// </summary>
public sealed class JellyfinMigrationServiceTests : IDisposable
{
    private readonly string _root;
    private readonly ServerApplicationPaths _paths;
    private readonly List<ServiceProvider> _serviceProviders = [];

    public JellyfinMigrationServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "jellyfin-migration-service-tests", Guid.NewGuid().ToString("N"));
        _paths = new ServerApplicationPaths(
            Path.Combine(_root, "data"),
            Path.Combine(_root, "log"),
            Path.Combine(_root, "config"),
            Path.Combine(_root, "cache"),
            Path.Combine(_root, "web"));
        Directory.CreateDirectory(_paths.DataPath);
        Directory.CreateDirectory(_paths.LogDirectoryPath);
        Directory.CreateDirectory(_paths.ConfigurationDirectoryPath);
        Directory.CreateDirectory(_paths.CachePath);
    }

    private string DatabasePath => Path.Combine(_paths.DataPath, "jellyfin.db");

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_SetUpServerWithoutDatabase_ThrowsWithoutCreatingIt()
    {
        WriteServerConfiguration(wizardCompleted: true);
        var service = CreateService();
        var systemConfiguration = await File.ReadAllBytesAsync(_paths.SystemConfigurationFilePath, TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckFirstTimeRunOrMigration(_paths, new StartupOptions()));

        Assert.Contains("the database does not exist", exception.Message, StringComparison.Ordinal);
        Assert.Contains(_paths.SystemConfigurationFilePath, exception.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_paths.DataPath, "jellyfin.db*"));
        Assert.Equal(systemConfiguration, await File.ReadAllBytesAsync(_paths.SystemConfigurationFilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_SetUpServerWithEmptyDatabaseFile_Throws()
    {
        WriteServerConfiguration(wizardCompleted: true);
        await File.WriteAllBytesAsync(DatabasePath, [], TestContext.Current.CancellationToken);
        var service = CreateService();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckFirstTimeRunOrMigration(_paths, new StartupOptions()));

        Assert.Contains("the database has no migration history", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_SetUpServerWithEmptyHistory_Throws()
    {
        WriteServerConfiguration(wizardCompleted: true);
        var service = CreateService();
        await using (var context = await CreateDbContextAsync())
        {
            await context.GetService<IHistoryRepository>().CreateIfNotExistsAsync(TestContext.Current.CancellationToken);
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckFirstTimeRunOrMigration(_paths, new StartupOptions()));

        Assert.Contains("the migration history of the database is empty", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_SetUpServerWithHistory_Passes()
    {
        WriteServerConfiguration(wizardCompleted: false);
        await CreateService().CheckFirstTimeRunOrMigration(_paths, new StartupOptions());
        var applied = await GetAppliedMigrationIdsAsync();
        WriteServerConfiguration(wizardCompleted: true);

        await CreateService().CheckFirstTimeRunOrMigration(_paths, new StartupOptions());

        Assert.NotEmpty(applied);
        Assert.Equal(applied, await GetAppliedMigrationIdsAsync());
    }

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_SeedSystemOnSetUpServerWithoutDatabase_SeedsCodeMigrations()
    {
        WriteServerConfiguration(wizardCompleted: true);

        await CreateService().CheckFirstTimeRunOrMigration(_paths, new StartupOptions { StartupMode = Configuration.StartupMode.SeedSystem });

        Assert.NotEmpty(await GetAppliedMigrationIdsAsync());
    }

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_MigrateSystemOnSetUpServerWithoutDatabase_Passes()
    {
        WriteServerConfiguration(wizardCompleted: true);

        await CreateService().CheckFirstTimeRunOrMigration(_paths, new StartupOptions { StartupMode = Configuration.StartupMode.MigrateSystem });
    }

    [Fact]
    public async Task CheckFirstTimeRunOrMigration_RestoreArchiveOnSetUpServerWithoutDatabase_Passes()
    {
        WriteServerConfiguration(wizardCompleted: true);

        await CreateService().CheckFirstTimeRunOrMigration(_paths, new StartupOptions { RestoreArchive = Path.Combine(_root, "backup.zip") });
    }

    [Fact]
    public async Task ImportSqliteAsync_SqliteDestination_RejectsBeforeOpeningSource()
    {
        var service = CreateService();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ImportSqliteAsync(DatabasePath, NullLogger.Instance));
        Assert.Contains("Jellyfin-PostgreSQL", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public async Task ImportSqliteAsync_PostgreSQL_RollsBackOnErrorAndPreservesKeysAndHistory()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_TEST_CONNECTION_STRING");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(connectionString), "Set POSTGRES_TEST_CONNECTION_STRING to run PostgreSQL integration tests.");
        var cancellationToken = TestContext.Current.CancellationToken;
        const string CodeMigration = "20260101000000_TestMigration";
        var item = new BaseItemEntity { Id = Guid.NewGuid(), Name = "Movie", Type = "Movie", CommunityRating = 4.5f };
        var user = new User("viewer", "auth", "reset");
        CreateService();
        await using var source = await CreateDbContextAsync();
        await source.Database.EnsureCreatedAsync(cancellationToken);
        var history = source.GetService<IHistoryRepository>();
        await history.CreateIfNotExistsAsync(cancellationToken);
        foreach (var id in source.Database.GetMigrations().Append(CodeMigration))
        {
            await source.Database.ExecuteSqlRawAsync(history.GetInsertScript(new HistoryRow(id, "1.0.0")), cancellationToken);
        }

        source.UserData.Add(new UserData
        {
            Item = item,
            ItemId = item.Id,
            User = user,
            UserId = user.Id,
            CustomDataKey = "movie",
            PlaybackPositionTicks = 12345678900L,
            LastPlayedDate = new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc)
        });
        source.ActivityLogs.Add(new ActivityLog("Signed in", "Login", user.Id));
        source.KeyframeData.Add(new KeyframeData { ItemId = item.Id, KeyframeTicks = [0, 20] });
        await source.SaveChangesAsync(cancellationToken);
        await source.Database.ExecuteSqlRawAsync("UPDATE KeyframeData SET KeyframeTicks = '[0,'", cancellationToken);

        var schema = "jellyfin_import_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
        var options = new DbContextOptionsBuilder<JellyfinDbContext>()
            .UseNpgsql(settings.ConnectionString, pg => pg.MigrationsAssembly(typeof(PostgreSQLDatabaseProvider).Assembly));
        await using var target = new JellyfinDbContext(
            options.Options,
            NullLogger<JellyfinDbContext>.Instance,
            new PostgreSQLDatabaseProvider(),
            new NoLockBehavior(NullLogger<NoLockBehavior>.Instance));
        var createSchema = $"CREATE SCHEMA {schema}";
        await target.Database.ExecuteSqlRawAsync(createSchema, cancellationToken);
        try
        {
            Task ImportAsync() => SqliteImporter.ImportAsync(DatabasePath, target, [CodeMigration], NullLogger.Instance);
            await Assert.ThrowsAnyAsync<JsonException>(ImportAsync);
            Assert.Empty(await target.Database.GetAppliedMigrationsAsync(cancellationToken));

            await source.Database.ExecuteSqlRawAsync("UPDATE KeyframeData SET KeyframeTicks = '[0,20]'", cancellationToken);
            var before = await File.ReadAllBytesAsync(DatabasePath, cancellationToken);
            await ImportAsync();
            Assert.Equal(before, await File.ReadAllBytesAsync(DatabasePath, cancellationToken));
            Assert.Equal(
                target.Database.GetMigrations().Append(CodeMigration).Order(StringComparer.Ordinal),
                await target.Database.GetAppliedMigrationsAsync(cancellationToken));
            var data = await target.UserData.Include(d => d.User).Include(d => d.Item).SingleAsync(cancellationToken);
            Assert.Equal(user.Id, data.User!.Id);
            Assert.Equal(item.CommunityRating, data.Item!.CommunityRating);
            Assert.Equal(12345678900L, data.PlaybackPositionTicks);
            Assert.Equal(DateTimeKind.Utc, data.LastPlayedDate!.Value.Kind);
            Assert.Equal([0L, 20L], (await target.KeyframeData.SingleAsync(cancellationToken)).KeyframeTicks);

            var next = new ActivityLog("New entry", "Login", user.Id);
            target.ActivityLogs.Add(next);
            await target.SaveChangesAsync(cancellationToken);
            Assert.Equal(2, next.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(ImportAsync);
            Assert.Equal(2, await target.ActivityLogs.CountAsync(cancellationToken));
        }
        finally
        {
            var dropSchema = $"DROP SCHEMA {schema} CASCADE";
            await target.Database.ExecuteSqlRawAsync(dropSchema, cancellationToken);
        }
    }

    public void Dispose()
    {
        foreach (var serviceProvider in _serviceProviders)
        {
            serviceProvider.Dispose();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // Best effort, a locked file must not fail the test.
        }
    }

    private void WriteServerConfiguration(bool wizardCompleted)
    {
        new MyXmlSerializer().SerializeToFile(new ServerConfiguration { IsStartupWizardCompleted = wizardCompleted }, _paths.SystemConfigurationFilePath);
    }

    private JellyfinMigrationService CreateService()
    {
        var configurationManager = new ServerConfigurationManager(_paths, NullLoggerFactory.Instance, new MyXmlSerializer());
        configurationManager.AddParts([new DatabaseConfigurationFactory()]);
        var serviceProvider = new ServiceCollection()
            .AddLogging()
            .AddJellyfinDbContext(configurationManager, new ConfigurationBuilder().Build())
            .AddSingleton<IApplicationPaths>(_paths)
            .RegisterStartupLogger()
            .BuildServiceProvider();
        _serviceProviders.Add(serviceProvider);

        var factory = serviceProvider.GetRequiredService<IDbContextFactory<JellyfinDbContext>>();
        serviceProvider.GetRequiredService<IJellyfinDatabaseProvider>().DbContextFactory = factory;
        return ActivatorUtilities.CreateInstance<JellyfinMigrationService>(serviceProvider);
    }

    private async Task<JellyfinDbContext> CreateDbContextAsync()
    {
        var factory = _serviceProviders[^1].GetRequiredService<IDbContextFactory<JellyfinDbContext>>();
        return await factory.CreateDbContextAsync(TestContext.Current.CancellationToken);
    }

    private async Task<string[]> GetAppliedMigrationIdsAsync()
    {
        await using var context = await CreateDbContextAsync();
        var applied = await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);
        return applied.Order(StringComparer.Ordinal).ToArray();
    }
}
