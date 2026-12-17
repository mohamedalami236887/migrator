# CLI, permissions and testing

[Project overview](../README.md) · [Architecture and supported definitions](ARCHITECTURE.md)

## Run in PowerShell

Open `MIGRATOR.slnx` in Visual Studio or run these commands from the solution directory with a .NET 10 SDK and access to NuGet.

```powershell
dotnet restore MIGRATOR.slnx
dotnet build MIGRATOR.slnx --no-restore
dotnet test MIGRATOR.slnx --no-build
dotnet run --project src/Migrator --no-build -- --help
```

Replace the sample names with existing databases. Configure authentication locally. The example assumes PostgreSQL credentials are available through a password file and uses Windows authentication for SQL Server LocalDB. Keep secrets out of source control and shell history.

```powershell
$env:MIGRATOR_POSTGRES = 'Host=localhost;Port=5432;Database=source_db;Username=migrator'
$env:MIGRATOR_SQLSERVER = 'Server=(localdb)\MSSQLLocalDB;Database=destination_db;Integrated Security=True;Encrypt=True;TrustServerCertificate=True'

dotnet run --project src/Migrator -- check
dotnet run --project src/Migrator -- discover
dotnet run --project src/Migrator -- discover public
```

The certificate trust override is for local development only. Use a trusted certificate for a remote SQL Server.

- `check` runs `SELECT 1` on PostgreSQL and then SQL Server. It stops at the first error and does not check write permissions.
- `discover [schema]` needs only PostgreSQL. The optional schema is an exact, case-sensitive value. Discovery reports missing schema `USAGE` and table-level `SELECT` separately for tables visible in the catalog.
- Except for `verify` (below), exit codes are 0 for success, 1 for an unsupported or missing table or database failure, 2 for invalid arguments or missing settings, and 130 for cancellation.

## Preview and apply

Use separate, case-sensitive source schema and table arguments. The optional last argument is an existing destination schema (default `dbo`). The destination table keeps the source name.

```powershell
dotnet run --project src/Migrator -- preview public customers
dotnet run --project src/Migrator -- preview public customers reporting
# Run only after reviewing the preview and confirming MIGRATOR_SQLSERVER.
dotnet run --project src/Migrator -- apply public customers reporting
```

Preview only connects to PostgreSQL. It writes DDL to standard output and diagnostics to standard error. Unsupported plans have no DDL. Apply independently rediscovers and translates the table, so keep the source schema stable between commands. Apply does not execute saved SQL files.

Specify a user database explicitly in `MIGRATOR_SQLSERVER`. The login needs CREATE TABLE and access to the target schema, including ALTER on that schema. Apply checks for conflicts and executes a single CREATE TABLE inside a SQL Server transaction. It never drops, truncates, reuses or replaces a table. A concurrent conflicting CREATE also fails. If the connection breaks during commit, inspect the destination before retrying.

## Start and resume

**Freeze the PostgreSQL source data and schema before initialization and keep them frozen across interruptions.** Give one MIGRATOR process exclusive ownership of the destination table and migration metadata through verification. Stop the previous process before resuming. These are operating assumptions. MIGRATOR cannot prove immutability or enforce exclusive ownership and does not coordinate concurrent workers.

Use the two application connection strings above. The SQL Server destination must be an explicitly named user database with an existing compatible table. Use `apply` first if needed. Only `init` installs metadata. It requires an empty application table and no checkpoint for that destination. It registers a starting boundary and immediately begins copying. The old untracked `transfer` command exits with a usage error.

```powershell
# Start once, with the default dbo destination schema.
dotnet run --project src/Migrator -- init public customers --batch-size 500

# After interruption, use the same endpoints and tables. Changing batch size is safe.
dotnet run --project src/Migrator -- resume public customers --batch-size 1000
```

For an existing table under a different destination schema, use the same schema argument on both commands.

```powershell
dotnet run --project src/Migrator -- init public customers reporting
dotnet run --project src/Migrator -- resume public customers reporting --batch-size 250
```

The SQL Server account needs metadata visibility, application SELECT and INSERT, and permissions for constrained bulk copy. Initial installation also requires CREATE SCHEMA and CREATE TABLE, plus rights to create objects in the new schema. Allow SELECT on the metadata tables and INSERT and UPDATE on the checkpoint table. The initial installation inserts the version record. MIGRATOR rejects databases with forced delayed durability.

The default batch size is 1,000 rows. Valid values are 1 through 100,000. Place the option after the optional destination schema. See [checkpoint recovery](ARCHITECTURE.md#transactions-and-recovery) for uncertain commits and interrupted initialization.

## Verify a completed transfer

Keep the PostgreSQL source frozen and the destination exclusive from initialization until verification finishes. These are operator guarantees. The two readers have no shared snapshot, and a schema fingerprint cannot detect edits to source values.

Use the same endpoints and schema names as the migration. Choose the command matching your destination.

```powershell
dotnet run --project src/Migrator -- verify public customers
dotnet run --project src/Migrator -- verify public customers reporting --max-errors 20
$LASTEXITCODE
```

Verification needs read access to the source, destination, catalogs and checkpoint metadata. It requires a completed transfer. The default detail limit is 20, with a range of 0 through 1,000. Use `--max-errors 0` to suppress detailed row values. Keep reports private because values may be sensitive. The limit affects display only. The command scans the full tables and leaves the checkpoint untouched.

### Verification exit codes

| Exit | Meaning |
| --- | --- |
| 0 | Passed. Both streams ended, all keys matched and all values agreed. |
| 1 | Failed. Comparison finished with differences. |
| 2 | Invalid arguments, missing settings or incomplete verification. Any reported counts are partial. |
| 130 | Cancelled. Rerun verification from the beginning. |

## Running the test suite

Use dedicated test connections. The examples below assume a local PostgreSQL password file and Windows authentication. Set both test variables in the same shell for the full suite. PostgreSQL 15 or later is required for the negative-scale numeric fixture.

### PostgreSQL

The PostgreSQL tests are skipped unless `MIGRATOR_TEST_POSTGRES` is set. Use a dedicated test server and a role with `CREATEDB`. The example assumes a local password file.

```powershell
$env:MIGRATOR_TEST_POSTGRES = 'Host=localhost;Database=postgres;Username=migrator_test'
dotnet test MIGRATOR.slnx --logger "console;verbosity=normal"
```

The discovery test uses this connection to create a uniquely named database from `template0`. It creates fixtures and calls `Databases.DiscoverAsync` inside that new database, then drops the database in a `finally` block. A forced process termination can leave a `migrator_test_<guid>` database behind. The test never falls back to `MIGRATOR_POSTGRES`. Use the CLI `check` command separately to verify SQL Server connectivity.

### SQL Server

Set a separate test connection with CREATE DATABASE rights. The test uses master to create a uniquely named database, verifies that translation alone creates nothing, applies DDL, checks catalog metadata and verifies that a second apply leaves a sentinel row intact. It drops only the database it created in a `finally` block. Pooling is disabled. Forced termination can leave the test database behind.

```powershell
$env:MIGRATOR_TEST_SQLSERVER = 'Server=(localdb)\MSSQLLocalDB;Database=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True'
dotnet test MIGRATOR.slnx --filter 'Category=Integration'
dotnet test MIGRATOR.slnx --filter 'Category!=Integration'
```

### Cross-database tests

Set both test variables from the examples above in the same PowerShell session. The transfer tests use fresh, uniquely named databases on each server. They check ordered batches, typed values, nulls, empty and incompatible targets, and a CHECK constraint failure in the second batch. The PostgreSQL reader tests also run independently of SQL Server.

```powershell
dotnet test MIGRATOR.slnx --filter 'FullyQualifiedName~TransferIntegrationTests' --logger 'console;verbosity=normal'
```

The recovery tests use the same disposable databases. They simulate cancellation after real commits, a SQL constraint that rejects a checkpoint update, and a lost reply after a real commit. The test-only hooks do not require network disruption or terminating the test process.

```powershell
dotnet test MIGRATOR.slnx --filter 'FullyQualifiedName~RecoveryIntegrationTests' --logger 'console;verbosity=normal'
```

The verification suite includes two PostgreSQL reader tests with an in-memory destination. With both test connections configured, it also performs actual migrations and checks matching data, deliberate corruption, missing and extra keys, bounded details, empty tables, checkpoint and schema rejection, and read-only behavior in disposable databases.

```powershell
dotnet test MIGRATOR.slnx --filter 'FullyQualifiedName~VerificationIntegrationTests' --logger 'console;verbosity=normal'
```

Integration tests report a skip when a required test connection is absent. A configured connection that fails to open fails its test.

To run everything after building, including the in-memory tests, use the following command and check the skipped count.

```powershell
dotnet test MIGRATOR.slnx --no-build --logger 'console;verbosity=normal'
```
