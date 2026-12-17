# MIGRATOR performance benchmark

[Measured results](REPORT.md) · [Project overview](../README.md)

This benchmark measures how batch size affects transfer throughput and MIGRATOR's peak working set. It times verification separately. The default run covers three dataset sizes and three batch sizes, with **9 warm-ups and 27 measured trials**.

## Setup

Run the commands from the **repository root** in a fresh Windows PowerShell 5.1 session. Use dedicated local database instances and leave several GB free for database files and logs.

| Component | Requirements |
| --- | --- |
| .NET | .NET 10 SDK and runtime, with `dotnet.exe` on `PATH` |
| PostgreSQL | UTF-8 cluster, `psql.exe`, and a role with `CREATEDB`, access to `postgres` and permission to create tables in the new databases |
| SQL Server | LocalDB instance `MSSQLLocalDB` and a Windows account that can create databases. Only the full benchmark needs LocalDB. |

### Build the Release executable

The example uses PostgreSQL 18. Adjust the binary directory for your installation. The runner expects the Release build even for the PostgreSQL-only check.

```powershell
$env:Path = "C:\Program Files\PostgreSQL\18\bin;$env:Path"
dotnet restore MIGRATOR.slnx
dotnet build MIGRATOR.slnx -c Release --no-restore
```

### Configure PostgreSQL authentication

[Run.ps1](Run.ps1) supplies its own database names and connection settings. It ignores existing `MIGRATOR_POSTGRES` and `MIGRATOR_SQLSERVER` values. The defaults are host `127.0.0.1`, port `5432` and role `migrator_test`. Change `-PgHost`, `-PgPort` and `-PgUser` together in the examples if needed.

Prefer a local PostgreSQL password file that both `psql` and Npgsql can read. Match the host, port and role, and use a wildcard for the database name because each fixture has a new name. The runner calls `psql` with `-w`, so it cannot prompt interactively.

If you use a password file, skip the next block. Otherwise, run it immediately before either command in the execution section. The password is visible to child processes through the environment until the command's `finally` block removes it.

```powershell
$env:PGPASSWORD = (Get-Credential -UserName migrator_test -Message 'PostgreSQL benchmark login').GetNetworkCredential().Password
```

## Execution

### Optional PostgreSQL-only check

This creates all three source databases in sequence, checks their row counts, runs discovery and previews the SQL Server DDL. It drops each fixture after use. It opens no LocalDB connection and writes no measurements.

```powershell
try {
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\benchmarks\Run.ps1 -PgHost 127.0.0.1 -PgPort 5432 -PgUser migrator_test -SourceOnly
    if ($LASTEXITCODE) { throw 'Source check failed' }
} finally {
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}
```

### Full benchmark

Start LocalDB and run the matrix. If you used the temporary password prompt for the optional check, repeat it first. `RemoteSigned` applies only to the child PowerShell process.

```powershell
try {
    sqllocaldb start MSSQLLocalDB
    if ($LASTEXITCODE) { throw 'LocalDB failed to start' }

    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\benchmarks\Run.ps1 -PgHost 127.0.0.1 -PgPort 5432 -PgUser migrator_test -Repetitions 3
    if ($LASTEXITCODE) { throw 'Benchmark incomplete' }
} finally {
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}
```

`-Repetitions` accepts 1 through 30 measured rounds per configuration. Use 3 to reproduce the [reported experiment](REPORT.md). Keep the same machine, power mode, storage and server settings throughout. Close competing workloads, leave server caches enabled and keep each source frozen.

## Methodology

### Workload and trial order

[orders.sql](orders.sql) generates 100,000, 500,000 and 1,000,000 synthetic orders. Larger datasets extend the same deterministic sequence. Each row has an integer key, a customer reference, a region, nullable variable-length Unicode text, a fixed-point amount, a boolean and timestamps with and without time zones. The fixture runs `ANALYZE` before discovery and preview.

For each size, the runner performs one excluded full transfer and verification per batch size. It then rotates the order to vary each configuration's position in the measured rounds.

| Round | First batch size | Second | Third |
| --- | ---: | ---: | ---: |
| Warm-up | 500 | 1,000 | 5,000 |
| 1 | 1,000 | 5,000 | 500 |
| 2 | 5,000 | 500 | 1,000 |
| 3 | 500 | 1,000 | 5,000 |

### Isolation and correctness checks

The runner uses `postgres` and `master` for database administration. It creates a PostgreSQL database from `template0` for each size and checks the current database name before loading the fixture. **Do not run the fixture against an existing application database.**

Every trial, including warm-ups, gets a fresh GUID-named LocalDB database and its own checkpoint. The runner executes `apply public orders`, `init public orders --batch-size N` and `verify public orders --max-errors 0`. It never calls `resume`. Zero suppresses discrepancy details while retaining the full comparison.

The runner checks the empty starting checkpoint, newly committed rows and batches, final key and completed state. Verification must pass with the same migration ID, expected row counts and matching key count.

Cleanup runs in `finally` blocks and targets only the exact names successfully created by this invocation. A crash or failed cleanup can leave a database behind. Check the names printed by the runner before any manual cleanup. There is no wildcard deletion.

### Timing and memory

[Measurements.ps1](Measurements.ps1) launches the Release DLL directly in a fresh process for each command. It pins the highest installed stable .NET 10 runtime with `--fx-version`.

| Metric | Measurement |
| --- | --- |
| Transfer seconds | Stopwatch time from launching `init` through process exit, including startup, rediscovery, connections and checkpoint work |
| Rows per second | Confirmed committed rows divided by transfer seconds |
| Verification seconds | Separate wall-clock timing of the entire `verify` process |
| Transfer and verification peak MiB | Highest observed Windows `PeakWorkingSet64` for each process, polled approximately every 10 ms. One MiB is 1,048,576 bytes. |

Fixture creation, standalone discovery, preview, schema creation, CSV output and cleanup are outside the two measured intervals. The CLI's internal timer covers a narrower interval.

## Results

The [benchmark report](REPORT.md) contains the measured results for all nine configurations. The tracked [results.csv](results.csv) contains only the header. Each full run prints a new output directory under `benchmarks/runs/<id>/`.

| Generated file | Contents |
| --- | --- |
| `results.csv` | One row per successful measured trial, with UTC end time, dataset and batch sizes, repetition, confirmed counts, timings, throughput, verification outcome, process peaks, runtime, OS, server versions and migration ID |
| `medians.csv` | One row per dataset and batch size, with the run count and independent medians for each timing, throughput and memory metric |

Numeric fields use a period as the decimal separator. With an even number of repetitions, the median is the mean of the middle two values. A failed command, verification mismatch or unexpected output stops the run. Discard partial runs. The runner generates medians only after checking that the full matrix is present.

Keep the raw CSV with the report for each complete run. Record the machine, source revision, database settings, repetition count and limitations. Compare throughput within each dataset size alongside its memory cost.

## Limitations

These measurements describe local synthetic data on warmed servers with a fresh CLI process per command. Cold servers, long-running clients, different row widths and remote connections can produce different results.

Working set includes resident runtime and shared pages. It excludes the parent PowerShell process and both database servers. It measures neither managed heap allocation nor total machine memory. A peak immediately before process exit can fall after the last sample.
