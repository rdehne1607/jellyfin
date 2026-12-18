using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Providers.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace Jellyfin.Server.Migrations;

/// <summary>
/// Copies a fully migrated SQLite server into a new PostgreSQL schema in a single transaction.
/// </summary>
internal static class SqliteImporter
{
    public static async Task ImportAsync(string path, JellyfinDbContext target, IEnumerable<string> codeMigrations, ILogger logger)
    {
        if (!target.Database.IsNpgsql())
        {
            throw new InvalidOperationException("Configure Jellyfin-PostgreSQL in database.xml before importing SQLite.");
        }

        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        using var snapshot = OpenSnapshot(source);
        var history = ReadHistory(snapshot, codeMigrations);

        var transaction = await target.Database.BeginTransactionAsync().ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var connection = (NpgsqlConnection)target.Database.GetDbConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS (SELECT FROM information_schema.tables WHERE table_schema = current_schema())";
            if (await command.ExecuteScalarAsync().ConfigureAwait(false) is true)
            {
                throw new InvalidOperationException("Import requires an empty PostgreSQL schema. No existing tables will be overwritten.");
            }

            // The schema, history and data must commit together. Keep PostgreSQL's EF history,
            // and carry over only the server's provider-independent code migrations.
            command.CommandText = target.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            var historyRepository = target.GetService<IHistoryRepository>();
            foreach (var row in history)
            {
                command.CommandText = historyRepository.GetInsertScript(row);
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            // Replace the seeded placeholder with its original row from the source.
            await target.BaseItems.ExecuteDeleteAsync().ConfigureAwait(false);
            var sql = target.GetService<ISqlGenerationHelper>();
            var pending = target.Model.GetRelationalModel().Tables.ToHashSet();
            while (pending.Count > 0)
            {
                // COPY validates self-references at the end of the statement. Other parents must already exist.
                var table = pending.First(t => t.ForeignKeyConstraints.All(f => f.PrincipalTable == t || !pending.Contains(f.PrincipalTable)));
                logger.LogInformation("Importing {Table}", table.Name);
                CopyTable(snapshot, connection, table, sql);
                pending.Remove(table);
            }

            await transaction.CommitAsync().ConfigureAwait(false);
        }

        logger.LogInformation("SQLite import completed. Restart Jellyfin without --import-sqlite.");
    }

    private static SqliteTransaction OpenSnapshot(SqliteConnection source)
    {
        source.Open();
        // Only the synchronous overload accepts deferred, required for a read-only connection.
        return source.BeginTransaction(deferred: true);
    }

    private static List<HistoryRow> ReadHistory(SqliteTransaction snapshot, IEnumerable<string> codeMigrations)
    {
        var schema = typeof(SqliteDatabaseProvider).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var pending = codeMigrations.ToHashSet(StringComparer.Ordinal);
        var history = new List<HistoryRow>();
        using var command = snapshot.Connection!.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = "SELECT MigrationId, ProductVersion FROM __EFMigrationsHistory";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (pending.Remove(id))
            {
                history.Add(new HistoryRow(id, reader.GetString(1)));
            }
            else if (!schema.Remove(id))
            {
                throw new InvalidOperationException($"Unknown source migration '{id}'. Import from the same Jellyfin version.");
            }
        }

        if (schema.Count > 0 || pending.Count > 0)
        {
            throw new InvalidOperationException("Start this version of Jellyfin with SQLite and complete all migrations before importing.");
        }

        return history;
    }

    private static void CopyTable(SqliteTransaction snapshot, NpgsqlConnection target, ITable table, ISqlGenerationHelper sql)
    {
        var name = sql.DelimitIdentifier(table.Name);
        var columns = table.Columns.ToArray();
        var fields = columns.Select(c => sql.DelimitIdentifier(c.Name)).ToArray();
        using var select = snapshot.Connection!.CreateCommand();
        select.Transaction = snapshot;
        // Qualify names so SQLite rejects missing columns instead of treating them as string literals.
        select.CommandText = $"SELECT s.{string.Join(", s.", fields)} FROM {name} AS s";
        using var reader = select.ExecuteReader();
        using (var writer = target.BeginBinaryImport($"COPY {name} ({string.Join(", ", fields)}) FROM STDIN (FORMAT BINARY)"))
        {
            while (reader.Read())
            {
                writer.StartRow();
                for (var i = 0; i < columns.Length; i++)
                {
                    if (reader.IsDBNull(i))
                    {
                        writer.WriteNull();
                    }
                    else
                    {
                        WriteValue(writer, reader, i, columns[i].StoreType);
                    }
                }
            }

            writer.Complete();
        }

        // COPY preserves explicit keys without advancing PostgreSQL identity sequences.
        var identities = columns.Where(c => c.PropertyMappings.Any(m =>
            NpgsqlPropertyExtensions.GetValueGenerationStrategy(m.Property) == NpgsqlValueGenerationStrategy.IdentityByDefaultColumn));
        foreach (var column in identities)
        {
            using var reset = target.CreateCommand();
            var id = sql.DelimitIdentifier(column.Name);
            reset.CommandText = $"SELECT setval(pg_get_serial_sequence($1, $2), COALESCE(MAX({id}), 0)::bigint + 1, false) FROM {name}";
            reset.Parameters.Add(new NpgsqlParameter<string> { TypedValue = name });
            reset.Parameters.Add(new NpgsqlParameter<string> { TypedValue = column.Name });
            reset.ExecuteNonQuery();
        }
    }

    private static void WriteValue(NpgsqlBinaryImporter writer, SqliteDataReader reader, int index, string type)
    {
        switch (type)
        {
            case "uuid":
                writer.Write(reader.GetGuid(index));
                break;
            case "timestamp with time zone":
                writer.Write(DateTime.SpecifyKind(reader.GetDateTime(index), DateTimeKind.Utc));
                break;
            case "boolean":
                writer.Write(reader.GetBoolean(index));
                break;
            case "integer":
                writer.Write(reader.GetInt32(index));
                break;
            case "bigint":
                writer.Write(reader.GetInt64(index));
                break;
            case "real":
                writer.Write(reader.GetFloat(index));
                break;
            case "double precision":
                writer.Write(reader.GetDouble(index));
                break;
            case "bytea":
                writer.Write(reader.GetFieldValue<byte[]>(index));
                break;
            case "bigint[]":
                writer.Write(JsonSerializer.Deserialize<long[]>(reader.GetString(index)));
                break;
            case "text":
            case var _ when type.StartsWith("character varying", StringComparison.Ordinal):
                writer.Write(reader.GetString(index));
                break;
            default:
                throw new NotSupportedException($"Cannot import PostgreSQL type '{type}'.");
        }
    }
}
