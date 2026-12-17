using System.Data.Common;
using Microsoft.Data.SqlClient;
using System.Diagnostics;
using Migrator;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

if (args is ["--help"] or ["-h"] or [])
{
    Console.WriteLine("Usage: Migrator check | discover [schema]");
    Console.WriteLine("       Migrator preview|apply <source-schema> <table> [destination-schema]");
    Console.WriteLine("       Migrator init|resume <source-schema> <table> [destination-schema] [--batch-size N]");
    Console.WriteLine("       Migrator verify <source-schema> <table> [destination-schema] [--max-errors N]");
    Console.WriteLine("Destination schema defaults to dbo. apply creates the application table. init registers and starts copying.");
    Console.WriteLine("Set MIGRATOR_POSTGRES. check, apply, init, resume and verify also require MIGRATOR_SQLSERVER.");
    Console.WriteLine("Keep the source frozen and destination exclusive. Only init requires an empty table.");
    return 0;
}

if (args[0] == "transfer")
{
    Console.Error.WriteLine("Untracked transfer is retired. Use init for an empty destination or resume for an existing checkpoint.");
    return 2;
}
bool migration = args[0] is "init" or "resume";
bool verify = args[0] == "verify";
int limit = Verifier.DefaultLimit;
if (verify && args.Length >= 4 && args[^2] == "--max-errors")
{
    if (!Verifier.TryParseLimit(args[^1], out limit))
    {
        Console.Error.WriteLine($"--max-errors must be an integer from 0 to {Verifier.MaxLimit}.");
        return 2;
    }
    args = args[..^2];
}
int batchSize = Transfer.DefaultSize;
if (migration && args.Length >= 4 && args[^2] == "--batch-size")
{
    if (!Transfer.TryParseSize(args[^1], out batchSize))
    {
        Console.Error.WriteLine($"Batch size must be an integer from 1 to {Transfer.MaxSize}.");
        return 2;
    }
    args = args[..^2];
}
var schemaCommand = (migration || verify || args[0] is "preview" or "apply") && args.Length is 3 or 4
    && !((migration || verify) && args.Length == 4 && args[3].StartsWith("--", StringComparison.Ordinal))
    && !(verify && args[2].StartsWith("--", StringComparison.Ordinal));
if ((!schemaCommand && args is not (["check"] or ["discover"] or ["discover", _])) ||
    args.Any(string.IsNullOrWhiteSpace))
{
    Console.Error.WriteLine("Invalid arguments. Use --help for usage.");
    return 2;
}

var source = Environment.GetEnvironmentVariable("MIGRATOR_POSTGRES");
var destination = Environment.GetEnvironmentVariable("MIGRATOR_SQLSERVER");
if (string.IsNullOrWhiteSpace(source))
{
    Console.Error.WriteLine("Set MIGRATOR_POSTGRES to the PostgreSQL connection string.");
    return 2;
}

var operation = "PostgreSQL";
try
{
    var token = cancellation.Token;
    if ((migration || verify || args[0] is "check" or "apply") && string.IsNullOrWhiteSpace(destination))
    {
        Console.Error.WriteLine("Set MIGRATOR_SQLSERVER to the SQL Server connection string.");
        return 2;
    }
    if (verify)
    {
        var report = await Verifier.VerifyAsync(source, destination!, args[1], args[2],
            args.ElementAtOrDefault(3) ?? "dbo", limit, token);
        Console.WriteLine($"{report.Source} -> {report.Destination}");
        if (report.MigrationId is not null) Console.WriteLine($"Migration {report.MigrationId}");
        foreach (var item in report.Details)
        {
            string detail = item.Kind switch
            {
                DifferenceKind.Missing => "missing destination row",
                DifferenceKind.Unexpected => "unexpected destination row",
                _ => $"column {Table.Quote(item.Column!)} expected {item.Expected}, actual {item.Actual}"
            };
            Console.WriteLine($"Key {item.Key}: {detail}");
        }
        long omitted = report.MissingRows + report.UnexpectedRows + report.MismatchedFields - report.Details.Count;
        if (omitted > 0) Console.WriteLine($"{omitted} additional discrepancies omitted.");
        if (!report.Completed) Console.Error.WriteLine($"Incomplete scan. Counts are partial. {report.Error}");
        Console.WriteLine($"Rows: {report.SourceRows} source, {report.DestinationRows} destination. Matched keys: {report.MatchedKeys}");
        Console.WriteLine($"Missing: {report.MissingRows}, unexpected: {report.UnexpectedRows}, " +
            $"value mismatches: {report.MismatchedRows} rows, {report.MismatchedFields} fields.");
        Console.WriteLine($"Verification: {report.Status} | Elapsed: {report.Elapsed:c}");
        return report.ExitCode;
    }
    if (schemaCommand)
    {
        var tables = await Databases.DiscoverAsync(source, args[1], token);
        var table = tables.SingleOrDefault(t => t.Name == args[2]);
        if (table is null)
        {
            Console.Error.WriteLine("No matching source table in discovery scope. Names are case-sensitive.");
            return 1;
        }

        var plan = SchemaTranslation.Translate(table, args.ElementAtOrDefault(3) ?? "dbo");
        foreach (var error in plan.Errors) Console.Error.WriteLine(error);
        foreach (var warning in plan.Warnings)
            Console.Error.WriteLine($"Warning: {Table.Quote(warning.ColumnName)}: {warning.Message}");
        if (!plan.Supported) return 1;
        if (args[0] == "preview")
        {
            Console.WriteLine(plan.Ddl);
            return 0;
        }

        if (migration)
        {
            operation = "Transfer";
            var transfer = new Transfer(plan, batchSize);
            Console.WriteLine($"{plan.SourceName} -> {plan.QualifiedName} | batch size {batchSize}");
            Console.WriteLine("Keep source frozen and destination exclusive, including between runs.");
            var timer = Stopwatch.StartNew();
            bool complete = false;
            try
            {
                await transfer.RunAsync(source, destination!, token, args[0] == "resume", (id, start) =>
                {
                    Console.WriteLine($"Migration {id}");
                    Console.WriteLine($"Starting checkpoint: {Describe(start)}");
                });
                complete = true;
            }
            finally
            {
                timer.Stop();
                operation = transfer.Stage;
                if (transfer.Starting is not null)
                {
                    var rate = transfer.CommittedRows / Math.Max(timer.Elapsed.TotalSeconds, 0.000001);
                    Console.WriteLine($"New confirmed commits: {transfer.CommittedRows} rows, {transfer.CommittedBatches} batches " +
                        $"({rate:F2} rows/s).");
                    Console.WriteLine($"Last confirmed cumulative checkpoint: {Describe(transfer.Current)}");
                    if (transfer.Current.Completed)
                        Console.WriteLine("Transfer complete. Run verify separately to check data integrity.");
                }
                else if (transfer.MigrationId is not null)
                    Console.WriteLine($"Migration {transfer.MigrationId}. No starting checkpoint confirmed.");
                Console.WriteLine($"Elapsed: {timer.Elapsed:c}");
                if (!complete)
                    Console.Error.WriteLine("Invocation unsuccessful. Existing commits remain. Use resume for an initialized migration.");
            }
            return 0;
        }

        operation = "SQL Server schema creation";
        await SchemaCreation.ApplyAsync(destination!, plan, token);
        Console.WriteLine($"Created table {plan.TableName} in schema {plan.Schema}.");
    }
    else if (args[0] == "check")
    {
        await Databases.CheckPostgresAsync(source, token);
        Console.WriteLine("PostgreSQL: SELECT 1 succeeded.");
        operation = "SQL Server";
        await Databases.CheckSqlServerAsync(destination!, token);
        Console.WriteLine("SQL Server: SELECT 1 succeeded.");
    }
    else
    {
        var tables = await Databases.DiscoverAsync(source, args.ElementAtOrDefault(1), token);
        foreach (var table in tables)
        {
            Console.WriteLine($"{table.QualifiedName} [{table.RelationKind}]  {table.KeyDiagnostic()}");
            if (!table.HasSchemaUsage)
                Console.WriteLine("  Inaccessible: missing schema USAGE.");
            if (!table.HasTableSelect)
                Console.WriteLine("  Inaccessible: missing table-level SELECT.");
            foreach (var column in table.Columns)
            {
                var key = column.KeyPosition is int position ? $" PK[{position}]" : "";
                Console.WriteLine($"  {Table.Quote(column.Name)} {column.Type.DisplayName} {(column.Nullable ? "NULL" : "NOT NULL")}{key}");
            }
        }
        Console.WriteLine($"Found {tables.Count} table(s), {tables.Count(t => !t.CanRead)} inaccessible.");
    }
    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}
catch (Exception ex) when (ex is SchemaCommitUnknownException or BatchCommitUnknownException or CheckpointCommitUnknownException or InvalidDataException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (SqlException ex)
{
    var reason = ex.Number switch
    {
        50001 or 50002 or 50003 => ex.Message,
        2714 => "Destination object already exists.",
        50102 => "Checkpoint missing or changed. Resume from durable state.",
        207 or 208 when operation.StartsWith("Checkpoint") => "Missing or incompatible migrator_meta definition. Check version and permissions.",
        229 when migration => "Check application and migrator_meta permissions.",
        547 when operation.StartsWith("Checkpoint") => "A constraint rejected the checkpoint change.",
        547 => "A destination constraint rejected the batch.",
        2601 or 2627 => "A duplicate destination key was rejected.",
        262 or 2760 or 229 => "Check CREATE TABLE and destination schema permissions.",
        2705 => "Duplicate column names under the destination collation.",
        1701 => "Table exceeds SQL Server row size limits.",
        102 or 156 => $"SQL syntax error at line {ex.LineNumber}. Inspect the generated DDL.",
        18456 => "Login failed. Check SQL Server authentication.",
        4060 => "Cannot open the configured database. Check its name and access permissions.",
        -2 => "SQL Server timed out. Verify destination state before retrying.",
        _ => "Check connectivity and permissions. Verify destination state before retrying."
    };
    Console.Error.WriteLine($"{operation} failed (SQL Server {ex.Number}). {reason}");
    return 1;
}
catch (ArgumentException ex) when (ex.ParamName == "destination")
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (Exception ex) when (ex is DbException or ArgumentException or InvalidOperationException
                           or FormatException or TimeoutException or NotSupportedException)
{
    // Provider messages may include connection details.
    var state = ex is DbException { SqlState: string sqlState } ? $", SQLSTATE {sqlState}" : "";
    Console.Error.WriteLine($"{operation} failed ({ex.GetType().Name}{state}). Check connection settings and permissions.");
    return 1;
}

static string Describe(Checkpoint checkpoint) =>
    $"key {checkpoint.LastKey?.ToString() ?? "none"}, {checkpoint.Rows} rows, {checkpoint.Batches} batches, " +
    (checkpoint.Completed ? "completed" : "active");
