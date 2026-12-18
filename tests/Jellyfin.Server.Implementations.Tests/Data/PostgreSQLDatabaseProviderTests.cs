using System;
using System.Linq;
using System.Threading.Tasks;
using Emby.Server.Implementations.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.DbConfiguration;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Providers.PostgreSQL;
using Jellyfin.Server.Implementations.Extensions;
using Jellyfin.Server.Implementations.Item;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Xunit;
using BaseItemKind = Jellyfin.Data.Enums.BaseItemKind;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Server.Implementations.Tests.Data;

public sealed class PostgreSQLDatabaseProviderTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Host=localhost")]
    [InlineData("Database=jellyfin")]
    public void Initialise_IncompleteConfiguration_RejectsConnection(string? connectionString)
    {
        using var services = CreateServices(connectionString);
        Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>());
    }

    [Fact]
    public void AddJellyfinDbContext_UsesPostgreSQLMigrations()
    {
        using var services = CreateServices("Host=localhost;Database=jellyfin");
        Assert.IsType<PostgreSQLDatabaseProvider>(services.GetRequiredService<IJellyfinDatabaseProvider>());
        using var context = services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>().CreateDbContext();
        Assert.True(context.Database.IsNpgsql());
        Assert.Contains(context.Database.GetMigrations(), id => id.EndsWith("_InitialPostgreSQL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MigrateAndQueryLibrary_PostgreSQL()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_TEST_CONNECTION_STRING");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(connectionString), "Set POSTGRES_TEST_CONNECTION_STRING to run PostgreSQL integration tests.");
        var cancellationToken = TestContext.Current.CancellationToken;
        var schema = "jellyfin_test_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {schema}";
        await command.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            await using var services = CreateServices(settings.ConnectionString);
            var factory = services.GetRequiredService<IDbContextFactory<JellyfinDbContext>>();
            var provider = services.GetRequiredService<IJellyfinDatabaseProvider>();
            provider.DbContextFactory = factory;
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(cancellationToken));
            Assert.Equal(BaseItemRepository.PlaceholderId, (await db.BaseItems.SingleAsync(cancellationToken)).Id);

            var lookup = new ItemTypeLookup();
            var movie = new BaseItemEntity
            {
                Id = Guid.NewGuid(),
                Type = lookup.BaseItemKindNames[BaseItemKind.Movie],
                Name = "Movie",
                OriginalTitle = "Mixed Case",
                PresentationUniqueKey = "movie",
                PremiereDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)
            };
            var user = new User("viewer", "auth", "reset");
            db.BaseItems.Add(new BaseItemEntity
            {
                Id = Guid.NewGuid(),
                Type = movie.Type,
                Name = "Alternate version",
                PresentationUniqueKey = movie.PresentationUniqueKey,
                PrimaryVersionId = movie.Id
            });
            db.UserData.Add(new UserData
            {
                User = user,
                UserId = user.Id,
                Item = movie,
                ItemId = movie.Id,
                CustomDataKey = "movie",
                Played = true,
                LastPlayedDate = DateTime.UtcNow
            });
            db.KeyframeData.Add(new KeyframeData { ItemId = movie.Id, KeyframeTicks = [1, 2, 3] });
            await db.SaveChangesAsync(cancellationToken);
            user.Username = "renamed";
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            await provider.RefreshStatistics(cancellationToken);
            var jit = await db.Database.SqlQueryRaw<string>("SHOW jit").ToListAsync(cancellationToken);
            Assert.Equal("off", Assert.Single(jit));

            Assert.Equal(1u, (await db.Users.SingleAsync(cancellationToken)).RowVersion);
            var played = await db.UserData.SingleAsync(d => d.Played, cancellationToken);
            Assert.Equal(DateTimeKind.Utc, played.LastPlayedDate!.Value.Kind);
            Assert.Equal([1L, 2L, 3L], (await db.KeyframeData.SingleAsync(cancellationToken)).KeyframeTicks);

            var repository = new BaseItemRepository(
                factory,
                Mock.Of<IServerApplicationHost>(),
                lookup,
                Mock.Of<IServerConfigurationManager>(m => m.Configuration == new ServerConfiguration()),
                Mock.Of<ILocalizationManager>(),
                NullLogger<BaseItemRepository>.Instance);
            var query = new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Movie], IncludeOwnedItems = true };
            Assert.Equal(movie.Id, Assert.Single(repository.GetItemList(query)).Id);

            var search = new InternalItemsQuery(user) { SearchTerm = "mixed case" };
            Assert.Equal(movie.Id, Assert.Single(repository.GetItemList(search)).Id);

            var restoreTables = typeof(JellyfinDbContext).GetProperties()
                .Where(p => p.PropertyType.IsAssignableTo(typeof(IQueryable)))
                .Select(p => p.Name);
            await provider.PurgeDatabase(db, restoreTables);
            Assert.False(await db.BaseItems.AnyAsync(cancellationToken));
            Assert.False(await db.Users.AnyAsync(cancellationToken));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(cancellationToken));
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA {schema} CASCADE";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    private static ServiceProvider CreateServices(string? connectionString)
    {
        var config = new Mock<IServerConfigurationManager>();
        config.Setup(m => m.GetConfiguration("database")).Returns(new DatabaseConfigurationOptions
        {
            DatabaseType = "Jellyfin-PostgreSQL",
            CustomProviderOptions = connectionString is null ? null : new CustomDatabaseOptions
            {
                PluginName = string.Empty,
                PluginAssembly = string.Empty,
                ConnectionString = connectionString
            }
        });
        return new ServiceCollection()
            .AddLogging()
            .AddJellyfinDbContext(config.Object, new ConfigurationBuilder().Build())
            .BuildServiceProvider();
    }
}
