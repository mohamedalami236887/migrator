# How MIGRATOR moves and verifies data

[Project overview](../README.md) · [CLI, permissions and tests](CLI.md)

The unit of work is one PostgreSQL table and one SQL Server table. The source data and definition must stay frozen from initialization through verification, including downtime. One process owns the destination table and metadata exclusively. MIGRATOR cannot enforce these conditions. There is no distributed transaction or shared snapshot across servers.

## Discovery scope

Discovery labels ordinary tables, partitioned parents, partition children and children that are themselves partitioned. These are metadata only. System schemas and `migrator_meta` are always excluded, even when requested explicitly. Views, foreign tables and dropped columns are omitted.

The inaccessible count uses a conservative requirement of schema `USAGE` and table-level `SELECT`. It does not evaluate column-only grants or row-level security. Zero results means no matching catalog entries in scope. An empty, missing or excluded schema can produce the same result. The query requires read access to the PostgreSQL catalogs.

Columns retain declaration order, nullability and one-based primary key positions. Each type carries its database-local OID, schema, internal name, raw column modifier (`atttypmod`) and display name. The modifier is type-specific. For example, `varchar(40)` has modifier 44. Key checks use the qualified type identity `pg_catalog.int4`.

The discovery key diagnostic is advisory. Use preview to validate the complete supported definition.

[Catalog.cs](../src/Migrator/Catalog.cs) reads `pg_catalog` and binds the schema filter as a parameter. PostgreSQL identifiers are double-quoted, with embedded quotes doubled. [SchemaTranslation.cs](../src/Migrator/SchemaTranslation.cs) uses structured type metadata to produce column definitions, a key, warnings and DDL. Unsupported definitions yield errors and no executable DDL.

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

Nullability and the single non-null integer primary key are preserved. The destination assigns the key constraint name. SQL Server identifiers are bracket-quoted, with embedded closing brackets doubled. Validation rejects temporary table names, control characters, trailing whitespace, identifiers over 128 UTF-16 units, case-insensitive duplicate columns, more than 1024 columns and estimated minimum row sizes above 8,060 bytes. Destination collation and final physical limits are checked by SQL Server at execution.

Schema previews do not check individual values. NVARCHAR counts UTF-16 units, so supplementary characters can consume two units. MAX relaxes the original length limit. SQL Server queries use the destination collation by default. The verifier compares strings in .NET with ordinal equality. Dates must be finite and in years 0001–9999. PostgreSQL does not retain the original TIMESTAMPTZ offset. Lower timestamp precisions widen to six places. DECIMAL has no NaN.

Unsupported cases include missing or composite keys, other key types, domains, arrays, unbounded varchar or numeric, negative scales, partitions, inheritance, inaccessible tables, unlogged tables, row-level security, rules, triggers, secondary indexes, additional constraints, deferrable keys, included columns, custom column collations, defaults (including serial), identity and generated columns. Discovery targets PostgreSQL 12+ catalogs. The PostgreSQL test uses negative numeric scales and needs PostgreSQL 15+. Grants, ownership, comments and physical storage settings are outside the table definition scope.

The destination schema must already exist. The translator reserves `sys`, `INFORMATION_SCHEMA` and `migrator_meta`. [SchemaCreation.cs](../src/Migrator/SchemaCreation.cs) checks for name conflicts and creates the application table in its own transaction. An unknown DDL commit requires inspecting SQL Server before another attempt.

## Transfer and conversion

[TransferDestination.cs](../src/Migrator/TransferDestination.cs) checks exact names and matches columns by name before mapping their ordinals for bulk copy. It rejects incompatible types, lengths, precision, scale, nullability and primary key positions. It also checks for features that could change or hide data, including enabled triggers, security predicates, temporal tables, hidden or computed columns, disabled indexes and indexes with `IGNORE_DUP_KEY`.

[Transfer.cs](../src/Migrator/Transfer.cs) uses a forward-only Npgsql reader. The default batch size is 1,000 rows, configurable from 1 through 100,000. One typed `DataTable` is reused. The limit counts rows rather than bytes. Large text fields, wide tables and provider buffers can consume substantial memory. Reduce the batch size for large rows.

Values are checked as each batch is read. Oversized UTF-16 strings, non-finite or out-of-range dates and timestamps, NaN and inexact decimals stop the migration. TIMESTAMP keeps wall-clock time. TIMESTAMPTZ becomes UTC with offset +00:00. NUMERIC uses an exact PostgreSQL text projection and SqlDecimal to retain up to 38 digits.

[TransferColumn.cs](../src/Migrator/TransferColumn.cs) reads dates as days and timestamps as microseconds since 2000-01-01. Reading raw values distinguishes PostgreSQL infinity from valid .NET date extrema. The numeric projection casts only numeric columns to PostgreSQL fixed-point text. The converter checks whole and fractional digit counts before parsing, avoiding rounding through a floating-point value or the narrower .NET `decimal` type. Transfer and verification call the same converter.

## Checkpoints and restart

### Persistent boundary

[CheckpointStore.cs](../src/Migrator/CheckpointStore.cs) manages registration and updates. The first successful initialization transaction creates `migrator_meta` if absent, installs both tables and inserts the first active checkpoint. An existing schema must have a compatible definition. There is no automatic upgrade, adoption, deletion or reset.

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

[MigrationContract.cs](../src/Migrator/MigrationContract.cs) defines the route and fingerprint. The route uses the PostgreSQL host, port, database and qualified table, plus SQL Server data source, database and qualified table. Keep endpoint spelling stable. An alias change can cause identity rejection. The digest does not authenticate servers or detect a database restored under the same name. No passwords or complete connection strings are stored.

Fingerprint input uses length-prefixed UTF-8 strings, fixed-width little-endian integers and boolean flags in a fixed order. It includes the route ID, conversion version, column count and ordered column names, PostgreSQL type schemas, internal names, raw modifiers, nullability, key positions, canonical destination types and destination nullability. Bump the conversion version when changing conversion or ordering semantics. Credentials, batch size, display strings, PostgreSQL type OIDs, warnings and data values are excluded. The fingerprint cannot detect changed source rows.

### Transactions and recovery

1. `init` and `resume` rediscover and translate the source, then validate destination column names, types, lengths, precision, scale, nullability and key positions. Physical column order may differ. Only initialization checks emptiness. Resume requires the stored identity, fingerprint and object ID to match.
2. One ordered PostgreSQL query reads from the beginning if `last_key` is NULL. Otherwise a typed integer parameter restricts the query to `WHERE key > $1 ORDER BY key ASC`. No OFFSET or client-side replay is used.
3. MIGRATOR converts a full batch before opening its SQL Server transaction. The bulk copy uses `SqlBulkCopyOptions.KeepNulls` and `CheckConstraints` with the external SQL Server transaction. A guarded UPDATE then advances the prior active boundary in **the same transaction**. The old key and counters must still match. Failure before commit discards the uncommitted transaction. Earlier commits remain.
4. In-memory counts advance only after commit acknowledgement. At EOF a separate guarded transaction marks completion without incrementing either counter. This covers empty sources and a crash between the final data commit and completion. A completed resume validates metadata and returns without executing the source data query.
5. After cancellation, crash or an unknown commit outcome, use `resume`. It reads SQL Server's durable boundary before selecting rows. If the commit succeeded, it skips that batch. Otherwise the batch remains eligible. No automatic retry occurs. If initialization itself was uncertain and no registration exists, confirm the original destination is still empty and the correct database is selected before running `init` again. Never initialize over existing data.

The CLI prints the migration ID, starting key and counts, newly confirmed rows and batches, cumulative confirmed state, time and throughput. During an ambiguous commit the last confirmed totals can lag SQL Server. Completion records successful traversal and commits, without a content verification pass.

## Read-only verification

`verify` rediscovers and translates the source, validates the destination columns and key, then requires compatible metadata, the original migration ID, fingerprint, destination object ID and a completed checkpoint. Finish an active migration with `resume`. Verification only reads data. It never creates metadata or updates the checkpoint. The completed state records transfer completion alone. Save the console report separately if you need a verification record.

[Verifier.cs](../src/Migrator/Verifier.cs) opens two ordered readers. Both queries project columns by name in the same order and sort by the integer primary key. If the PostgreSQL key is smaller, the destination is missing a row. If the SQL Server key is smaller, that row is unexpected. Only the reader with the smaller key advances. Equal keys trigger a field comparison and advance both readers. Once one reader ends, every remaining key on the other side is unpaired. Keys must increase strictly within each stream. Matched keys include rows with differing values. The scan continues beyond the detail limit.

- NULL matches only NULL. Integers, booleans and UUIDs compare as exact typed values.
- VARCHAR and TEXT compare ordinally, including case, trailing spaces and Unicode normalization differences, independent of SQL collation.
- NUMERIC uses the transfer conversion and SQL Server's `GetSqlDecimal`. Numeric equality accommodates different scales and preserves all 38 digits.
- DATE compares calendar dates at midnight. TIMESTAMP compares wall-clock ticks and TIMESTAMPTZ compares UTC ticks, so different offsets for the same instant match. A single microsecond (10 ticks) matters. Unrepresentable source values stop verification.

The client makes one pass per table and retains the current rows, provider buffers and bounded detail previews. Wide rows and large strings still require memory. Database engines may sort internally. `--max-errors` accepts 0 through 1000 and defaults to 20. Text previews show up to 96 UTF-16 units, JSON escaped. Comparisons use full values. Treat diagnostics as sensitive and use 0 to suppress row details.

[VerificationResult.cs](../src/Migrator/VerificationResult.cs) counts mismatched fields separately from affected rows. A pass requires both readers to finish, equal counts, all keys paired and no value differences. A completed scan with differences fails. Read, conversion and validation errors leave the result incomplete, even if every row compared so far matched. Cancellation also leaves the scan incomplete. Verification has no restart checkpoint of its own.
