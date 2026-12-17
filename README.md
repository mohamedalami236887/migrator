# MIGRATOR

A .NET 10 command-line utility for PostgreSQL to SQL Server migration. Discover a table, preview and apply its schema, start or resume a checkpointed transfer, then verify the data independently.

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

**Freeze the PostgreSQL source data and schema before initialization and keep them frozen across interruptions.** Give one MIGRATOR process exclusive ownership of the destination table and migration metadata until completion. Stop the previous process before resuming. These are operating assumptions. MIGRATOR cannot prove immutability or enforce exclusive ownership and does not coordinate concurrent workers.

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

### Persistent boundary

The first successful initialization transaction creates `migrator_meta` if absent, installs both tables and inserts the first active checkpoint. An existing schema must have a compatible definition. There is no automatic upgrade, adoption, deletion or reset.

`migrator_meta.schema_version` holds a singleton row with `singleton = 1` and `version_number = 1`. This storage version is independent of the conversion contract version. `migrator_meta.checkpoints` stores one current boundary per destination, including completed migrations.

| Field | Purpose and invariant |
|---|---|
| `migration_id` | SHA-256 identity of the source and destination route, stored as 64 hexadecimal characters. Primary key. |
| `source_schema`, `source_table` | Exact source names. The table name is preserved on the destination. |
| `destination_schema`, `destination_table` | Exact SQL Server names, unique as a pair in this database. |
| `destination_object_id` | SQL Server object ID at registration. Resume and updates check it against the current table. |
| `fingerprint` | SHA-256 digest of the route and schema/conversion contract. A mismatch stops resume. |
| `last_key` | Greatest INTEGER key committed by this migration. NULL means no data batches. Negative keys and zero are ordinary keys. |
| `committed_rows`, `committed_batches` | Cumulative BIGINT counters. Both start at zero and advance only for nonempty batches. |
| `state` | `active` means resumable, including an interrupted run. `completed` is the durable completion flag. |
| `updated_utc` | Server UTC timestamp of registration, the latest advance or completion. It is informational and never used to order rows. |

The route uses the PostgreSQL host, port, database and qualified table, plus SQL Server data source, database and qualified table. Keep endpoint spelling stable. An alias change can cause identity rejection. The digest does not authenticate servers or detect a database restored under the same name. No passwords or complete connection strings are stored.

Fingerprint input uses length-prefixed UTF-8 strings, fixed-width little-endian integers and boolean flags in a fixed order. It includes the route ID, conversion version, column count and ordered column names, PostgreSQL type schemas, internal names, raw modifiers, nullability, key positions, canonical destination types and destination nullability. Bump the conversion version when changing conversion or ordering semantics. Credentials, batch size, display strings, PostgreSQL type OIDs, warnings and data values are excluded. The fingerprint cannot detect changed source rows.

### Transactions and recovery

1. Both commands rediscover and translate the source, then validate destination column names, types, lengths, precision, scale, nullability and key positions. Physical column order may differ. Only initialization checks emptiness. Resume requires the stored identity, fingerprint and object ID to match.
2. One ordered PostgreSQL query reads from the beginning if `last_key` is NULL. Otherwise a typed integer parameter restricts the query to `WHERE key > $1 ORDER BY key ASC`. No OFFSET or client-side replay is used.
3. MIGRATOR converts a full batch before opening its SQL Server transaction. The bulk copy preserves nulls and checks constraints. A guarded UPDATE then advances the prior active boundary in **the same transaction**. The old key and counters must still match. Failure before commit discards the uncommitted transaction. Earlier commits remain.
4. In-memory counts advance only after commit acknowledgement. At EOF a separate guarded transaction marks completion without incrementing either counter. This covers empty sources and a crash between the final data commit and completion. A completed resume validates metadata and returns without executing the source data query.
5. After cancellation, crash or an unknown commit outcome, use `resume`. It reads SQL Server's durable boundary before selecting rows. If the commit succeeded, it skips that batch. Otherwise the batch remains eligible. No automatic retry occurs. If initialization itself was uncertain and no registration exists, confirm the original destination is still empty and the correct database is selected before running `init` again. Never initialize over existing data.

The CLI prints the migration ID, starting key and counts, newly confirmed rows and batches, cumulative confirmed state, time and throughput. During an ambiguous commit the last confirmed totals can lag SQL Server. Completion records successful traversal and commits, without a content verification pass.

The default batch size is 1,000 rows, configurable from 1 through 100,000. One typed DataTable is reused. The row limit is not a byte limit. Large text fields, wide tables and provider buffers can consume substantial memory. Reduce the batch size for large rows.

Values are checked as each batch is read. Oversized UTF-16 strings, non-finite or out-of-range dates and timestamps, NaN and inexact decimals stop the migration. TIMESTAMP keeps wall-clock time. TIMESTAMPTZ becomes UTC with offset +00:00. NUMERIC uses an exact PostgreSQL text projection and SqlDecimal to retain up to 38 digits.

## Verify a completed transfer

Keep the PostgreSQL source frozen and the destination exclusive from initialization until verification finishes. These are operator guarantees. The two readers have no shared snapshot, and a schema fingerprint cannot detect edits to source values.

Use the same endpoints and schema names as the migration. Choose the command matching your destination.

```powershell
dotnet run --project src/Migrator -- verify public customers
dotnet run --project src/Migrator -- verify public customers reporting --max-errors 20
$LASTEXITCODE
```

`verify` rediscovers and translates the source, validates the destination columns and key, then requires compatible metadata, the original migration ID, fingerprint, destination object ID and a completed checkpoint. Finish an active migration with `resume`. Verification only reads data. It never creates metadata or updates the checkpoint. The completed state records transfer completion alone. Save the console report separately if you need a verification record.

Both queries project columns by name in the same order and sort by the integer primary key. A merge counts missing and unexpected rows, then compares every field for each shared key. Matched keys include rows with differing values. The scan continues beyond the detail limit.

- NULL matches only NULL. Integers, booleans and UUIDs compare as exact typed values.
- VARCHAR and TEXT compare ordinally, including case, trailing spaces and Unicode normalization differences, independent of SQL collation.
- NUMERIC uses the transfer conversion and SQL Server's `GetSqlDecimal`. Numeric equality accommodates different scales and preserves all 38 digits.
- DATE compares calendar dates at midnight. TIMESTAMP compares wall-clock ticks and TIMESTAMPTZ compares UTC ticks, so different offsets for the same instant match. A single microsecond (10 ticks) matters. Unrepresentable source values stop verification.

The client makes one pass per table and retains the current rows, provider buffers and bounded detail previews. Wide rows and large strings still require memory. Database engines may sort internally. `--max-errors` accepts 0 through 1000 and defaults to 20. Text previews show up to 96 UTF-16 units, JSON escaped. Comparisons use full values. Treat diagnostics as sensitive and use 0 to suppress row details.

| Exit | Meaning |
| --- | --- |
| 0 | Passed. Both streams ended, all keys matched and all values agreed. |
| 1 | Failed. Comparison finished with differences. |
| 2 | Invalid arguments, missing settings or incomplete verification. Any reported counts are partial. |
| 130 | Cancelled. Rerun verification from the beginning. |

## Supported definitions

| PostgreSQL | SQL Server |
|---|---|
| smallint, integer, bigint | SMALLINT, INT, BIGINT |
| boolean, uuid | BIT, UNIQUEIDENTIFIER |
| varchar(n) | NVARCHAR(n) through 4000, NVARCHAR(MAX) above 4000 |
| text | NVARCHAR(MAX) |
| date | DATE |
| timestamp without time zone | DATETIME2(6) |
| timestamp with time zone | DATETIMEOFFSET(6) |
| numeric(p,s) | DECIMAL(p,s) for 1 ≤ p ≤ 38 and 0 ≤ s ≤ p |

Nullability and the single non-null integer primary key are preserved. The destination assigns the key constraint name. SQL Server identifiers are bracket-quoted, with embedded closing brackets doubled. Validation rejects temporary table names, control characters, trailing whitespace, identifiers over 128 UTF-16 units, case-insensitive duplicate columns, more than 1024 columns and excessive minimum row sizes. Destination collation and final physical limits are checked by SQL Server at execution.

Schema previews do not check individual values. NVARCHAR counts UTF-16 units, so supplementary characters can consume two units. MAX relaxes the original length limit. String comparisons use the destination collation. Dates must be finite and in years 0001–9999. PostgreSQL does not retain the original TIMESTAMPTZ offset. Lower timestamp precisions widen to six places. DECIMAL has no NaN.

Unsupported cases include missing or composite keys, other key types, domains, arrays, unbounded varchar or numeric, negative scales, partitions, inheritance, inaccessible tables, unlogged tables, row-level security, rules, triggers, secondary indexes, additional constraints, deferrable keys, included columns, custom column collations, defaults (including serial), identity and generated columns. Discovery targets PostgreSQL 12+ catalogs. The PostgreSQL test uses negative numeric scales and needs PostgreSQL 15+. Grants, ownership, comments and physical storage settings are outside the table definition scope.

## Discovery scope

Discovery labels ordinary tables, partitioned parents, partition children and children that are themselves partitioned. These are metadata only. System schemas and `migrator_meta` are always excluded, even when requested explicitly. Views, foreign tables and dropped columns are omitted.

The inaccessible count uses a conservative requirement of schema `USAGE` and table-level `SELECT`. It does not evaluate column-only grants or row-level security. Zero results means no matching catalog entries in scope. An empty, missing or excluded schema can produce the same result. The query requires read access to the PostgreSQL catalogs.

Columns retain declaration order, nullability and one-based primary key positions. Each type carries its database-local OID, schema, internal name, raw column modifier (`atttypmod`) and display name. The modifier is type-specific. For example, `varchar(40)` has modifier 44. Key checks use the qualified type identity `pg_catalog.int4`.

The discovery key diagnostic is advisory. Use preview to validate the complete supported definition.

## PostgreSQL integration test

The default test run executes the in-memory cases and reports the PostgreSQL test as skipped unless `MIGRATOR_TEST_POSTGRES` is set. Use a dedicated test server and a role with `CREATEDB`. The example assumes a local password file.

```powershell
$env:MIGRATOR_TEST_POSTGRES = 'Host=localhost;Database=postgres;Username=migrator_test'
dotnet test MIGRATOR.slnx --logger "console;verbosity=normal"
```

The test uses this connection to create a uniquely named database from `template0`. It creates fixtures and calls `Databases.DiscoverAsync` inside that new database, then drops the database in a `finally` block. A forced process termination can leave a `migrator_test_<guid>` database behind. The test never falls back to `MIGRATOR_POSTGRES`. Use the CLI `check` command separately to verify SQL Server connectivity.

## SQL Server integration test

Set a separate test connection with CREATE DATABASE rights. The test uses master to create a uniquely named database, verifies that translation alone creates nothing, applies DDL, checks catalog metadata and verifies that a second apply leaves a sentinel row intact. It drops only the database it created in a `finally` block. Pooling is disabled. Forced termination can leave the test database behind.

```powershell
$env:MIGRATOR_TEST_SQLSERVER = 'Server=(localdb)\MSSQLLocalDB;Database=master;Integrated Security=True;Encrypt=True;TrustServerCertificate=True'
dotnet test MIGRATOR.slnx --filter 'Category=Integration'
dotnet test MIGRATOR.slnx --filter 'Category!=Integration'
```

## Cross-database tests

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
