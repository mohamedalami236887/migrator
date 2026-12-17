using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator.Tests;

public sealed class TransferFactAttribute : FactAttribute
{
    public TransferFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable)) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SqlServerFactAttribute.Variable)))
            Skip = "Set both MIGRATOR_TEST_POSTGRES and MIGRATOR_TEST_SQLSERVER for cross-database transfer.";
    }
}

[Trait("Category", "Integration")]
public class TransferIntegrationTests
{
    private static readonly CancellationToken Token = CancellationToken.None;
    private const string Fixture = """
        CREATE SCHEMA "Odd.Schema";
        CREATE TABLE "Odd.Schema"."order]s" (
            label varchar(6), "i""d" int PRIMARY KEY, small smallint, big bigint, flag boolean,
            guid uuid, notes text, day_value date, local_time timestamp, instant timestamptz,
            amount numeric(38,4)
        );
        INSERT INTO "Odd.Schema"."order]s" ("i""d") VALUES (9), (5), (2), (7);
        INSERT INTO "Odd.Schema"."order]s" VALUES (
            'café', -1, -32768, 9223372036854775807, true, '067957dc-2906-4fc7-beae-c5a2ec12add2',
            '東京 🌍', '0001-01-01', '2024-05-01 12:34:56.123456', '2024-05-01 12:34:56.123456+02',
            1234567890123456789012345678901234.5678
        );
        """;

    internal static async Task<SchemaTranslation> SetupAsync(string source, NpgsqlConnection pg)
    {
        await using var setup = new NpgsqlCommand(Fixture, pg);
        await setup.ExecuteNonQueryAsync();
        var table = Assert.Single(await Databases.DiscoverAsync(source, "Odd.Schema", Token));
        var plan = SchemaTranslation.Translate(table);
        Assert.True(plan.Supported);
        return plan;
    }

    [PostgresFact]
    public Task RealReaderPreservesValuesOrderAndBatchBoundaries() =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (source, pg) =>
        {
            var transfer = new Transfer(await SetupAsync(source, pg), 2);
            await using var query = new NpgsqlCommand(transfer.Query, pg);
            await using var reader = await query.ExecuteReaderAsync();
            using var batch = transfer.CreateBatch();
            Assert.Equal(2, await transfer.ReadBatchAsync(reader, batch, Token));
            var row = batch.Rows[0];
            Assert.Equal(-1, row[1]);
            Assert.Equal("東京 🌍", row[6]);
            Assert.Equal(DateTime.MinValue, row[7]);
            Assert.Equal(DateTimeKind.Unspecified, ((DateTime)row[8]).Kind);
            Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 34, 56, TimeSpan.Zero).AddTicks(1234560), row[9]);
            Assert.Equal("1234567890123456789012345678901234.5678", ((SqlDecimal)row[10]).ToString());
            Assert.True(batch.Rows[1].IsNull(10));
            Assert.Equal(2, batch.Rows[1][1]);
            Assert.Equal(2, await transfer.ReadBatchAsync(reader, batch, Token));
            Assert.Equal(5, batch.Rows[0][1]);
            Assert.Equal(7, batch.Rows[1][1]);
            Assert.Equal(1, await transfer.ReadBatchAsync(reader, batch, Token));
            Assert.Equal(9, batch.Rows[0][1]);
            Assert.Equal(0, await transfer.ReadBatchAsync(reader, batch, Token));
        });

    [TransferFact]
    public Task CopiesAllTypesAcrossBatchesAndRefusesToAppend() =>
        WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            var transfer = new Transfer(plan, 2);
            await transfer.RunAsync(source, destination, Token);
            Assert.Equal(5, transfer.CommittedRows);
            Assert.Equal(3, transfer.CommittedBatches);
            var repeat = new Transfer(plan, 2);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => repeat.RunAsync(source, destination, Token));
            Assert.Contains("not empty", error.Message);
            Assert.Equal(0, repeat.CommittedRows);

            await using var query = new SqlCommand("""
                SELECT label, [i"d], small, big, flag, guid, notes, day_value, local_time, instant, amount
                FROM dbo.[order]]s] ORDER BY [i"d]
                """, sql);
            await using var rows = await query.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal("café", rows.GetString(0));
            Assert.Equal(-1, rows.GetInt32(1));
            Assert.Equal(short.MinValue, rows.GetInt16(2));
            Assert.Equal(long.MaxValue, rows.GetInt64(3));
            Assert.True(rows.GetBoolean(4));
            Assert.Equal(Guid.Parse("067957dc-2906-4fc7-beae-c5a2ec12add2"), rows.GetGuid(5));
            Assert.Equal("東京 🌍", rows.GetString(6));
            Assert.Equal(DateTime.MinValue, rows.GetDateTime(7));
            Assert.Equal(new DateTime(2024, 5, 1, 12, 34, 56).AddTicks(1234560), rows.GetDateTime(8));
            Assert.Equal(TimeSpan.Zero, rows.GetDateTimeOffset(9).Offset);
            Assert.Equal(new DateTimeOffset(2024, 5, 1, 10, 34, 56, TimeSpan.Zero).AddTicks(1234560),
                rows.GetDateTimeOffset(9));
            Assert.Equal("1234567890123456789012345678901234.5678", rows.GetSqlDecimal(10).ToString());
            foreach (int id in new[] { 2, 5, 7, 9 })
            {
                Assert.True(await rows.ReadAsync());
                Assert.Equal(id, rows.GetInt32(1));
                for (int i = 0; i < rows.FieldCount; i++)
                    if (i != 1) Assert.True(rows.IsDBNull(i));
            }
            Assert.False(await rows.ReadAsync());
        });

    [TransferFact]
    public Task EmptySourceAndMismatchedDestinationNeverCommit() =>
        WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            var transfer = new Transfer(plan, 2);
            await Assert.ThrowsAsync<InvalidDataException>(() => transfer.RunAsync(source, destination, Token));
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            await using var change = new SqlCommand("ALTER TABLE dbo.[order]]s] ALTER COLUMN label NVARCHAR(5) NULL", sql);
            await change.ExecuteNonQueryAsync();
            var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => transfer.RunAsync(source, destination, Token));
            Assert.Contains("label", mismatch.Message);
            // Recreate the empty fixture's first column at the end to test name-based mappings.
            change.CommandText = "ALTER TABLE dbo.[order]]s] DROP COLUMN label";
            await change.ExecuteNonQueryAsync();
            change.CommandText = "ALTER TABLE dbo.[order]]s] ADD label NVARCHAR(6) NULL";
            await change.ExecuteNonQueryAsync();
            await using var empty = new NpgsqlCommand("DELETE FROM \"Odd.Schema\".\"order]s\"", pg);
            await empty.ExecuteNonQueryAsync();
            // An empty completed run permanently owns its destination. Keep dbo for the reordered-column case.
            change.CommandText = "CREATE SCHEMA [empty_case]";
            await change.ExecuteNonQueryAsync();
            var emptyPlan = SchemaTranslation.Translate(
                Assert.Single(await Databases.DiscoverAsync(source, "Odd.Schema", Token)), "empty_case");
            await SchemaCreation.ApplyAsync(destination, emptyPlan, Token);
            var emptyTransfer = new Transfer(emptyPlan, 2);
            await emptyTransfer.RunAsync(source, destination, Token);
            Assert.Equal(0, emptyTransfer.CommittedRows);
            Assert.Equal(0, emptyTransfer.CommittedBatches);
            Assert.True(emptyTransfer.Current.Completed);
            change.CommandText = "SELECT COUNT(*) FROM empty_case.[order]]s]";
            Assert.Equal(0, await change.ExecuteScalarAsync());
            change.CommandText = "SELECT COUNT(*) FROM dbo.[order]]s]";
            Assert.Equal(0, await change.ExecuteScalarAsync());
            empty.CommandText = """
                INSERT INTO "Odd.Schema"."order]s" ("i""d", label) VALUES (42, 'moved')
                """;
            await empty.ExecuteNonQueryAsync();
            await new Transfer(plan, 1).RunAsync(source, destination, Token);
            change.CommandText = "SELECT label FROM dbo.[order]]s] WHERE [i\"d] = 42";
            Assert.Equal("moved", await change.ExecuteScalarAsync());
        });

    [TransferFact]
    public Task ConstraintFailureRollsBackOnlySecondBatch() =>
        WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            await using var constraint = new SqlCommand("""
                ALTER TABLE dbo.[order]]s] ADD CONSTRAINT reject_seven CHECK ([i"d] <> 7)
                """, sql);
            await constraint.ExecuteNonQueryAsync();
            var transfer = new Transfer(plan, 2);
            var failure = await Assert.ThrowsAsync<SqlException>(() => transfer.RunAsync(source, destination, Token));
            Assert.Contains(failure.Errors.Cast<SqlError>(), e => e.Number == 547);
            Assert.Equal(2, transfer.CommittedRows);
            Assert.Equal(1, transfer.CommittedBatches);
            await using var checkpoint = new SqlCommand("""
                SELECT last_key FROM migrator_meta.checkpoints
                WHERE committed_rows = 2 AND committed_batches = 1 AND [state] = 'active'
                """, sql);
            Assert.Equal(2, await checkpoint.ExecuteScalarAsync());
            await using var query = new SqlCommand("SELECT [i\"d] FROM dbo.[order]]s] ORDER BY [i\"d]", sql);
            await using var rows = await query.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal(-1, rows.GetInt32(0));
            Assert.True(await rows.ReadAsync());
            Assert.Equal(2, rows.GetInt32(0));
            Assert.False(await rows.ReadAsync());
        });

    internal static Task WithDatabasesAsync(Func<string, string, SchemaTranslation, NpgsqlConnection, SqlConnection, Task> test) =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (source, pg) =>
        {
            var plan = await SetupAsync(source, pg);
            await SqlServerCreationTests.WithTestDatabaseAsync((destination, sql) =>
                test(source, destination, plan, pg, sql));
        });

    [PostgresFact]
    public Task RealReaderRejectsInvalidValues() =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (source, pg) =>
        {
            var transfer = new Transfer(await SetupAsync(source, pg), 2);
            using var batch = transfer.CreateBatch();
            foreach (var (field, value) in new[] { ("amount", "'NaN'"), ("day_value", "'-infinity'"),
                ("instant", "'infinity'"), ("local_time", "'12000-01-01'"), ("label", "'🌍🌍🌍🌍'") })
            {
                await using var tx = await pg.BeginTransactionAsync();
                await using var update = new NpgsqlCommand(
                    $"UPDATE \"Odd.Schema\".\"order]s\" SET {field} = {value}", pg, tx);
                await update.ExecuteNonQueryAsync();
                await using var query = new NpgsqlCommand(transfer.Query, pg, tx);
                await using var reader = await query.ExecuteReaderAsync();
                var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    transfer.ReadBatchAsync(reader, batch, Token));
                Assert.Contains(field, error.Message);
                // Disposing this transaction restores the original fixture before the next case.
            }
        });
}
