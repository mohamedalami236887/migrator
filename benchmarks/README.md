# MIGRATOR performance benchmark

Use Windows PowerShell 5.1, the .NET 10 SDK and runtime, PostgreSQL with psql, and SQL Server LocalDB (MSSQLLocalDB). Use a dedicated local PostgreSQL role with CREATEDB, access to the postgres maintenance database and permission to create tables in the new database. Use a UTF-8 cluster. The Windows account must be able to create LocalDB databases. Leave several GB of disk space free for database files and logs.

## Run from the solution root

The example assumes PostgreSQL 18 on 127.0.0.1 port 5432. Adjust the bin directory, role and port to your installation. Configure authentication for both psql and Npgsql using a local password file matching the host, port and role with a wildcard database name. Alternatively use the temporary prompt below. The runner supplies its own database names and ignores existing MIGRATOR connection strings.

~~~powershell
$env:Path = "C:\Program Files\PostgreSQL\18\bin;$env:Path"
dotnet restore MIGRATOR.slnx
dotnet build MIGRATOR.slnx -c Release --no-restore
sqllocaldb start MSSQLLocalDB

# Omit this assignment if using a password file.
$env:PGPASSWORD = (Get-Credential -UserName migrator_test -Message 'PostgreSQL benchmark login').GetNetworkCredential().Password
try {
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\benchmarks\Run.ps1 -PgUser migrator_test -Repetitions 3
    if ($LASTEXITCODE) { throw 'Benchmark incomplete' }
} finally {
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}
~~~

The prompt option exposes the password to child processes via their environment for the run. Prefer the password file. Use a fresh PowerShell session. RemoteSigned applies only to the invoked PowerShell process.

For a PostgreSQL-only check, use this command with the same authentication in place. It creates, counts, discovers, previews and drops the three fixtures. It writes no measurements.

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\benchmarks\Run.ps1 -PgHost 127.0.0.1 -PgPort 5432 -PgUser migrator_test -SourceOnly
~~~

## Method

- Each size gets a new PostgreSQL database from template0. The fixture uses consecutive integer keys, cycling customer references and regions, nullable Unicode text of varying length, fixed-point amounts, booleans and two timestamp types. Larger tables extend the same deterministic prefix. It runs ANALYZE before discovery and DDL preview. Do not run orders.sql against an existing database.
- For each size, keep the source frozen. Run one unrecorded full migration and verification per batch size. Then run three measured rounds by default, rotating 500, 1000 and 5000 to vary their position. This yields 9 warm-ups and 27 samples. Use the same machine, power mode, storage and server settings, close competing workloads and leave caches enabled. This measures warmed servers with a fresh CLI process per command. It does not measure a cold server or a continuously running application.
- Each warm-up and measured trial creates a new GUID-named LocalDB database. The CLI runs apply, init with the selected batch size and verify with zero detailed errors. The runner checks the empty starting boundary, newly committed rows and batches, completed key, migration ID, verification status and matched counts. It never calls resume.
- The administration connections use postgres and master for database management. The runner only drops the exact generated names after successful creation in this invocation, in finally blocks. A crash or failed cleanup can leave a database behind. Inspect the names in the console before any manual cleanup. There is no wildcard deletion.
- Stopwatch wall time covers each child process from launch through exit, including runtime startup, discovery, connections and checkpoint work inside init. Verification has its own process and timer. Standalone discovery, preview, apply, fixture creation, CSV writing and cleanup are excluded. Throughput equals confirmed records divided by init seconds. This scope differs from the CLI's internal timer.
- The runner launches the Release DLL directly with the highest installed stable .NET 10 runtime pinned by --fx-version. It samples the Windows process lifetime peak working set about every 10 ms until exit. The last sample can miss a peak immediately before exit. MiB means 1,048,576 bytes. Working set includes resident runtime and shared pages. It excludes the PowerShell parent and database server processes and does not measure managed heap allocation or total machine memory.

## Results

The checked-in results.csv contains the column header only. Each full execution prints a unique benchmarks/runs/<id> directory. Its results.csv records each successful measured trial with UTC end time, row and batch counts, durations in seconds, throughput, separate process peaks, runtime, OS and database versions and migration ID. Numeric fields use invariant decimal points. A command failure, mismatch or unexpected output stops the run. Discard partial runs. Only a complete matrix produces medians.csv, with each metric aggregated independently per size and batch size. An even number of repetitions uses the mean of the middle two samples.

Keep the raw CSV with the report. Use REPORT.md for a single complete run. Record the machine, source revision, database settings, run count and limitations. Compare median throughput within each dataset and include the memory cost. Avoid extrapolating beyond this workload.
