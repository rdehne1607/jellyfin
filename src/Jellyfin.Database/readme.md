# Jellyfin database providers

SQLite remains the default. This build also includes an experimental PostgreSQL provider, tested with PostgreSQL 17. The server selects one provider at startup from `database.xml` in its configuration directory. The clients use the same Jellyfin API with either provider.

## Configure PostgreSQL

Create a dedicated empty database and a login that owns it. The login must be able to create tables, indexes, sequences, a function and an aggregate in the target schema. A PostgreSQL administrator can run these commands in `psql` to create a login and database.

```sql
CREATE ROLE jellyfin LOGIN;
\password jellyfin
CREATE DATABASE jellyfin OWNER jellyfin;
```

Stop Jellyfin and save a copy of its current configuration. Put the following in `database.xml`, changing the host, port, database, username and password file path to match your installation.

```xml
<DatabaseConfigurationOptions>
  <DatabaseType>Jellyfin-PostgreSQL</DatabaseType>
  <LockingBehavior>NoLock</LockingBehavior>
  <CustomProviderOptions>
    <ConnectionString>Host=127.0.0.1;Port=5432;Database=jellyfin;Username=jellyfin;Passfile=/run/secrets/jellyfin.pgpass</ConnectionString>
  </CustomProviderOptions>
</DatabaseConfigurationOptions>
```

The example uses a PostgreSQL password file readable only by the Jellyfin service account (mode `0600` on Unix). Its entry must match the connection settings.

```text
127.0.0.1:5432:jellyfin:jellyfin:your-password
```

Jellyfin includes `database.xml` in its configuration archives. Keep the password file outside the configuration directory. For a remote database, configure certificate verification in the Npgsql connection string, for example `SSL Mode=VerifyFull;Root Certificate=/path/to/ca.crt`.

For a **new installation**, start Jellyfin normally and complete the setup wizard. Jellyfin creates the schema and records its PostgreSQL migrations. For an existing installation, import the data **before** starting the server with the new configuration.

## Move an existing SQLite library

1. Back up the server's configuration, data and SQLite files. Start this build once with the original SQLite configuration, let all migrations finish and stop the server cleanly.
2. Keep the same data and configuration directories. Save the original `database.xml` separately, then configure an empty PostgreSQL database as above.
3. Run the server with `--import-sqlite` as the Jellyfin service account. Use your normal directory options and the actual path to the current `jellyfin.db`. For example, from the server source root after a Debug build, run

   ```sh
   dotnet Jellyfin.Server/bin/Debug/net10.0/jellyfin.dll \
     --configdir /etc/jellyfin --datadir /var/lib/jellyfin \
     --import-sqlite /var/lib/jellyfin/data/jellyfin.db
   ```

4. After the command succeeds, start Jellyfin normally without the import flag. Check sign-in, library contents and playback progress before retiring the SQLite copy.

The import runs offline and exits. It reads SQLite in a read-only transaction, checks migration history and refuses a PostgreSQL schema that already contains tables. It creates the schema and copies the data in one PostgreSQL transaction. If the import fails, correct the reported problem and retry. The original SQLite file stays in place. To switch back, stop the server and restore the original database configuration. Changes made on PostgreSQL after the switch are separate from the SQLite copy.

## Operations

PostgreSQL handles routine vacuuming through autovacuum. Jellyfin refreshes planner statistics after a scan. By default Jellyfin sets `jit=off` for its own connections to avoid compilation delays in complex library filters. An explicit Npgsql `Options` value overrides this default.

Arrange PostgreSQL backups, including a backup before each upgrade. Jellyfin's automatic SQLite file snapshot and rollback during migrations are unavailable with PostgreSQL. Use PostgreSQL tools such as `pg_dump` and `pg_restore` to back up and recover the database, and back up the Jellyfin configuration and metadata separately.

## Develop and test

Both providers use `JellyfinDbContext` with separate EF Core migrations. When the shared model changes, generate a migration in **each** project. Run these commands from the server repository root, replacing `MigrationName` with a descriptive name.

```sh
dotnet tool restore
dotnet ef migrations add MigrationName --project src/Jellyfin.Database/Jellyfin.Database.Providers.Sqlite --output-dir Migrations
dotnet ef migrations add MigrationName --project src/Jellyfin.Database/Jellyfin.Database.Providers.PostgreSQL --output-dir Migrations
```

The migration snapshot checks run without a database. To enable PostgreSQL integration tests, set `POSTGRES_TEST_CONNECTION_STRING` to an Npgsql connection string for a disposable database whose role can create schemas. The tests use randomly named schemas and remove them afterward.

```sh
dotnet test tests/Jellyfin.Server.Implementations.Tests --filter 'FullyQualifiedName~PostgreSQL|FullyQualifiedName~EfMigrationTests'
dotnet test tests/Jellyfin.Server.Tests --filter 'FullyQualifiedName~JellyfinMigrationServiceTests'
```
