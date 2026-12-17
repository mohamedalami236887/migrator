using System.Data.Common;
using System.Data.SqlTypes;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator;

internal static class Verifier
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 1000;

    public static bool TryParseLimit(string value, out int limit) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit is >= 0 and <= MaxLimit;

    public static Task<VerificationResult> VerifyAsync(string source, string destination, string schema,
        string table, string targetSchema, int limit, CancellationToken token)
    {
        var report = new VerificationResult($"{Table.Quote(schema)}.{Table.Quote(table)}",
            $"{SchemaTranslation.Quote(targetSchema)}.{SchemaTranslation.Quote(table)}", limit);
        return RunAsync(report, async () =>
        {
            if (limit is < 0 or > MaxLimit) throw new InvalidDataException("Invalid diagnostic limit.");
            Databases.ValidateDestination(destination);
            var tables = await Databases.DiscoverAsync(source, schema, token);
            var found = tables.SingleOrDefault(t => t.Name == table && t.Schema == schema)
                ?? throw new InvalidDataException("No matching source table in discovery scope.");
            var plan = SchemaTranslation.Translate(found, targetSchema);
            if (!plan.Supported) throw new InvalidDataException(string.Join(" ", plan.Errors));
            var columns = TransferColumn.ForPlan(plan);

            await using var origin = new NpgsqlConnection(source);
            await origin.OpenAsync(token);
            await using var target = new SqlConnection(destination);
            await target.OpenAsync(token);
            var contract = MigrationContract.Create(plan, origin, target, destination);
            report.MigrationId = contract.Id;
            await TransferDestination.ValidateAsync(target, plan, columns, requireEmpty: false, token);
            var checkpoint = await new CheckpointStore(target, plan, contract).LoadAsync(token);
            if (!checkpoint.Completed)
                throw new InvalidDataException("Transfer is still active. Complete it with resume before verifying.");

            // Both projections follow the translated order, regardless of physical destination order.
            await using var select = new NpgsqlCommand(Transfer.OrderedQuery(plan, columns, false), origin);
            await using var query = new SqlCommand(DestinationQuery(plan), target);
            await using var left = await select.ExecuteReaderAsync(token);
            await using var right = await query.ExecuteReaderAsync(token);
            await MergeAsync(report, columns, left, right, token);
        }, token);
    }

    internal static string DestinationQuery(SchemaTranslation plan)
    {
        var fields = plan.Columns.Select(c => SchemaTranslation.Quote(c.Name));
        var key = SchemaTranslation.Quote(plan.PrimaryKey.Single());
        return $"SELECT {string.Join(", ", fields)} FROM {plan.QualifiedName} ORDER BY {key} ASC";
    }

    internal static Task<VerificationResult> CompareAsync(SchemaTranslation plan, DbDataReader left,
        DbDataReader right, int limit, CancellationToken token)
    {
        var report = new VerificationResult(plan.SourceName, plan.QualifiedName, limit);
        return RunAsync(report, () => MergeAsync(report, TransferColumn.ForPlan(plan), left, right, token), token);
    }

    // Publish success only after both streams finish and provider resources are disposed.
    private static async Task<VerificationResult> RunAsync(VerificationResult report, Func<Task> scan, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            await scan();
            token.ThrowIfCancellationRequested();
            report.Finish();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            report.Finish("Verification cancelled.", cancelled: true);
        }
        catch (InvalidDataException ex)
        {
            report.Finish(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Provider messages and connection strings can contain credentials.
            report.Finish(ex switch
            {
                SqlException sql => $"SQL Server verification error {sql.Number}. Check connectivity and permissions.",
                PostgresException pg => $"PostgreSQL verification error (SQLSTATE {pg.SqlState}).",
                NpgsqlException => "PostgreSQL verification error. Check connectivity and permissions.",
                _ => $"Verification could not complete ({ex.GetType().Name})."
            });
        }
        return report;
    }

    private static async Task MergeAsync(VerificationResult report, TransferColumn[] columns, DbDataReader left,
        DbDataReader right, CancellationToken token)
    {
        int keyIndex = Array.FindIndex(columns, c => c.Shape.KeyOrdinal == 1);
        int? source = await NextKeyAsync(left, keyIndex, null, token);
        int? target = await NextKeyAsync(right, keyIndex, null, token);
        while (source.HasValue || target.HasValue)
        {
            token.ThrowIfCancellationRequested();
            if (target is int extra && (source is null || extra < source))
            {
                report.Unpaired(extra, DifferenceKind.Unexpected);
                report.DestinationRows++;
                target = await NextKeyAsync(right, keyIndex, extra, token);
                continue;
            }

            int key = source!.Value;
            bool paired = key == target;
            bool different = false;
            for (int i = 0; i < columns.Length; i++)
            {
                if (i == keyIndex) continue;
                var column = columns[i];
                // Even missing rows must be representable under the migration contract.
                var expected = column.ReadSource(left, i, report.SourceRows + 1);
                if (!paired) continue;
                object actual = ReadDestination(right, i, column);
                if (Equivalent(expected, actual)) continue;
                report.Mismatch(key, column.Name, expected, actual);
                different = true;
            }

            report.SourceRows++;
            if (paired)
            {
                report.MatchedKeys++;
                report.DestinationRows++;
                if (different) report.MismatchedRows++;
                target = await NextKeyAsync(right, keyIndex, key, token);
            }
            else report.Unpaired(key, DifferenceKind.Missing);
            source = await NextKeyAsync(left, keyIndex, key, token);
        }
    }

    private static object ReadDestination(DbDataReader reader, int ordinal, TransferColumn column)
    {
        if (reader.IsDBNull(ordinal)) return DBNull.Value;
        // SqlClient.GetValue would narrow DECIMAL(38,s) to System.Decimal.
        if (column.ClrType == typeof(SqlDecimal) && reader is SqlDataReader sql)
            return sql.GetSqlDecimal(ordinal);
        return reader.GetValue(ordinal);
    }

    private static async Task<int?> NextKeyAsync(DbDataReader reader, int ordinal, int? previous, CancellationToken token)
    {
        if (!await reader.ReadAsync(token)) return null;
        int key = reader.GetInt32(ordinal);
        if (key <= previous) throw new InvalidDataException("Reader keys are not strictly increasing.");
        return key;
    }

    internal static bool Equivalent(object expected, object actual) => (expected, actual) switch
    {
        (DBNull, DBNull) => true,
        (DBNull, _) or (_, DBNull) => false,
        (string a, string b) => string.Equals(a, b, StringComparison.Ordinal),
        (SqlDecimal a, SqlDecimal b) => (a == b).IsTrue,
        (DateTime a, DateTime b) => a.Ticks == b.Ticks,
        (DateTimeOffset a, DateTimeOffset b) => a.UtcTicks == b.UtcTicks,
        _ => expected.Equals(actual)
    };
}
