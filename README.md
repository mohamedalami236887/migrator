# MIGRATOR

I built MIGRATOR to move a table from PostgreSQL to SQL Server, pick up after an interruption, and check every value at the destination. It's a C# command-line application built on .NET 10, Npgsql and Microsoft.Data.SqlClient.

## Why I built it

Suppose SQL Server commits a batch of 5,000 rows and the connection drops before the client hears back. Should the next run send those rows again?

That question gets at what I wanted to explore. A migration has to keep track of what reached the destination, stay within a practical memory budget and preserve the meaning of values across two database engines. Even a transfer that finishes with the right row count can get the data wrong.

## What it does

| Stage | What happens |
| --- | --- |
| Discover | Read PostgreSQL catalogs to identify tables, column types, primary keys, permissions and unsupported features. |
| Translate | Preview the SQL Server definition and its conversion warnings. A separate `apply` command creates the table. |
| Transfer | Read rows in primary key order and send bounded batches to SQL Server with `SqlBulkCopy`. |
| Recover | Commit each batch with its checkpoint. After an interruption, `resume` reads the last committed key from SQL Server. |
| Verify | Read both tables in order and report missing keys, unexpected keys and individual field differences. |

## How it works

```mermaid
flowchart TD
    PG[(PostgreSQL)] -->|Catalog| Plan[Discover and translate]
    Plan -->|Preview DDL| Review[Review schema and warnings]
    Plan -->|Apply| Table[SQL Server table]
    PG -->|Ordered rows| Batch[Stream into a bounded batch]
    Table -->|Validate destination| Batch
    Batch -->|Nonempty| Copy[SqlBulkCopy]
    subgraph Tx[One SQL Server transaction per batch]
        Copy --> Update[Advance checkpoint]
        Update --> Commit[Commit rows and checkpoint]
    end
    Commit -->|Next batch| Batch
    Batch -->|End of input| Done[Record completion separately]
    Done -->|Required for verification| Verify[Compare ordered rows]
    PG -->|Source values| Verify
    Table -->|Destination values| Verify
```

### Where to restart

I use a single ordered PostgreSQL reader and reuse a typed `DataTable` for each batch. That keeps the number of rows in memory independent of the total table size. A batch of long text values can still be large, so the row limit is configurable.

The recovery decision belongs in SQL Server. If the rows committed first and the checkpoint update failed, a retry could insert duplicates. Reversing those steps could skip rows. I put both writes in **the same SQL Server transaction**.

After a lost acknowledgement, `resume` reads the durable checkpoint. If the last committed key is 42, the source query asks for keys greater than 42 in ascending order. It works even if the next key is 90. A separate completion transaction covers the case where the last batch committed but the process stopped before recording completion.

### What counts as equal

Two tables can each have a million rows and disagree on a single key. The verifier walks both ordered streams together. For shared keys it compares every field using the same source conversions as the transfer. It finishes counting differences even after reaching the display limit.

Some of the most interesting differences are in the types. A PostgreSQL `NUMERIC` can exceed the precision of a .NET `decimal`. I use an exact fixed-point projection and `SqlDecimal` for supported values up to 38 digits. A `TIMESTAMP` keeps its wall-clock time, while a `TIMESTAMPTZ` represents an instant and transfers as UTC. Verification can detect a one-microsecond difference.

The [architecture notes](docs/ARCHITECTURE.md) cover the type mappings, checkpoint fields, schema fingerprint and recovery rules.

## Performance

I benchmarked synthetic orders locally using PostgreSQL 18.4 and SQL Server LocalDB. Each configuration had a separate warm-up and three measured runs, each with a fresh destination database. All 27 measured transfers passed verification.

**One million rows, median of three runs per batch size**

| Batch size | Transfer | Rows/s | Transfer peak | Verification | Verification peak |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 500 | 20.52 s | 48,743 | 67.3 MiB | 5.87 s | 65.6 MiB |
| 1,000 | 16.73 s | 59,778 | 72.4 MiB | 5.90 s | 65.5 MiB |
| 5,000 | 13.63 s | 73,366 | 71.6 MiB | 5.77 s | 65.5 MiB |

The largest batch was fastest in this workload. What interested me more was how little the memory figures changed as the table grew. At 5,000 rows per batch, the median peak working set was **72.6 MiB for 100,000 rows** and **71.6 MiB for 1,000,000**. That is consistent with keeping one batch in memory.

Times include CLI startup. Memory figures cover only the MIGRATOR process and exclude both database servers. Row width, storage and network conditions can change these results considerably.

[See all nine configurations and timing ranges](benchmarks/REPORT.md) · [Reproduce the benchmark](benchmarks/README.md)

## Testing

With PostgreSQL and SQL Server test connections configured, **115 automated tests passed, with 0 failures and 0 skipped**.

I tested the transaction boundary by forcing SQL Server to reject a checkpoint update after bulk insertion. The test checks that the failing batch disappears while earlier commits survive. Other [recovery tests](tests/Migrator.Tests/RecoveryIntegrationTests.cs) interrupt a transfer between batches and simulate a lost acknowledgement after a real commit. These use deterministic hooks and cancellation. They don't kill the operating system process.

The [verification tests](tests/Migrator.Tests/VerificationIntegrationTests.cs) change the last digit of a 38-digit number, remove and insert keys, and check Unicode text and timestamp precision. They also compare snapshots of the destination and checkpoint before and after verification to check that both stay unchanged.

## Getting started

From the repository root, use the .NET 10 SDK and PowerShell. The [test setup](docs/CLI.md#running-the-test-suite) explains how to enable the database tests. Without their separate test connections, those tests are skipped.

```powershell
dotnet restore MIGRATOR.slnx
dotnet build MIGRATOR.slnx --no-restore
dotnet test MIGRATOR.slnx --no-build
```

Use existing databases and replace the example names below. This local example uses a PostgreSQL password file and Windows authentication for LocalDB. Keep credentials out of the repository. Use a trusted certificate for remote SQL Server connections.

```powershell
$env:MIGRATOR_POSTGRES = 'Host=localhost;Port=5432;Database=source_db;Username=migrator'
$env:MIGRATOR_SQLSERVER = 'Server=(localdb)\MSSQLLocalDB;Database=destination_db;Integrated Security=True;Encrypt=True;TrustServerCertificate=True'

dotnet run --project src/Migrator -- check
dotnet run --project src/Migrator -- discover public
dotnet run --project src/Migrator -- preview public customers
```

Review the DDL and warnings. For this example, `public.customers` must be supported and `dbo.customers` must be absent before `apply`. **Freeze the source and keep the destination exclusive through verification**, including any downtime.

```powershell
dotnet run --project src/Migrator -- apply public customers
dotnet run --project src/Migrator -- init public customers --batch-size 1000
```

`init` registers the empty table and starts copying immediately. If the transfer is interrupted, stop the previous process and resume the registered migration.

```powershell
dotnet run --project src/Migrator -- resume public customers --batch-size 1000
```

Once the transfer is complete, run the independent read-only comparison.

```powershell
dotnet run --project src/Migrator -- verify public customers --max-errors 20
$LASTEXITCODE
```

Verification returns `0` for a match, `1` for differences, `2` for invalid arguments or an incomplete scan, and `130` for cancellation. The [CLI guide](docs/CLI.md) covers permissions, custom destination schemas and recovery after an uncertain commit.

## Limitations and future improvements

I kept the first version to one process, one worker and one table per invocation. It requires a single non-null PostgreSQL `INTEGER` primary key. There is no change capture, live synchronization or distributed coordination. The operator must keep the source stable. A schema fingerprint cannot detect edits to row values.

Discovery can describe more than the translator accepts. For example, it recognizes partitioned tables and composite keys, but translation rejects them. Defaults, identity columns, foreign keys and secondary indexes are also outside the [supported definitions](docs/ARCHITECTURE.md#supported-definitions).

One extension I'd explore is composite keys. That would mean defining the same ordering for the source query, the stored checkpoint and the verification merge, including cases where many rows share the first key component.

## What I learned

The distinction I take away from this project is between reading a row, committing it and proving it arrived intact. Streaming controls how much data the client holds. The transaction tells the next process where it can safely restart. Verification still needs a precise definition of equality for each type, right down to a decimal digit or a microsecond.
