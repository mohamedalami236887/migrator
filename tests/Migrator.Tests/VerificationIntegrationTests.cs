using System.Data;
using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator.Tests;

[Trait("Category", "Integration")]
public class VerificationIntegrationTests
{
    private static readonly CancellationToken Token = CancellationToken.None;

    private static Task<VerificationResult> Verify(string source, string destination, int limit = 20,
        string schema = "dbo") =>
        Verifier.VerifyAsync(source, destination, "Odd.Schema", "order]s", schema, limit, Token);

    private static async Task Execute(SqlConnection sql, string statement)
    {
        await using var command = new SqlCommand(statement, sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> Snapshot(SqlConnection sql)
    {
        // Small, isolated fixture only. Include updated_utc so even a checkpoint touch is detected.
        await using var query = new SqlCommand("""
            SELECT (SELECT * FROM dbo.[order]]s] ORDER BY [i"d] FOR JSON PATH, INCLUDE_NULL_VALUES)
                 + (SELECT * FROM migrator_meta.checkpoints FOR JSON PATH, INCLUDE_NULL_VALUES)
            """, sql);
        return Assert.IsType<string>(await query.ExecuteScalarAsync());
    }

    private static Task WithMigration(Func<string, string, SqlConnection, Task> test) =>
        TransferIntegrationTests.WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            await new Transfer(plan, 2).RunAsync(source, destination, Token);
            await test(source, destination, sql);
        });

    [PostgresFact]
    public Task RealPostgresReaderDetectsCorruptionAndUnrepresentableSource() =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (source, pg) =>
        {
            var plan = await TransferIntegrationTests.SetupAsync(source, pg);
            var transfer = new Transfer(plan, 10);
            using var target = transfer.CreateBatch();
            await using (var select = transfer.Select(pg, null))
            await using (var reader = await select.ExecuteReaderAsync())
                Assert.Equal(5, await transfer.ReadBatchAsync(reader, target, Token));

            async Task<VerificationResult> Scan()
            {
                await using var query = transfer.Select(pg, null);
                await using var left = await query.ExecuteReaderAsync();
                using var right = target.CreateDataReader();
                return await Verifier.CompareAsync(plan, left, right, 20, Token);
            }

            Assert.True((await Scan()).DataMatched);
            target.Rows[0]["amount"] = SqlDecimal.Parse("1234567890123456789012345678901234.5679");
            target.Rows[0]["notes"] = "東京 🌎";
            var mismatch = await Scan();
            Assert.Equal(VerificationStatus.Failed, mismatch.Status);
            Assert.Equal(1, mismatch.MismatchedRows);
            Assert.Equal(2, mismatch.MismatchedFields);
            Assert.Equal("amount", mismatch.Details[1].Column);

            await using var corrupt = new NpgsqlCommand("""
                UPDATE "Odd.Schema"."order]s" SET amount = 'NaN' WHERE "i""d" = 5
                """, pg);
            await corrupt.ExecuteNonQueryAsync();
            var incomplete = await Scan();
            Assert.Equal(VerificationStatus.Incomplete, incomplete.Status);
            Assert.Contains("NaN", incomplete.Error);
            Assert.Equal(2, incomplete.MatchedKeys);
        });

    [PostgresFact]
    public Task ProviderFailureAfterFirstRowCannotPass() =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (_, pg) =>
        {
            var plan = SchemaTranslation.Translate(SchemaTranslationTests.Example());
            await using var query = new NpgsqlCommand("SELECT 1 / (2 - i) FROM generate_series(1, 2) AS i", pg);
            await using var left = await query.ExecuteReaderAsync();
            using var target = new DataTable();
            target.Columns.Add("id", typeof(int));
            target.Rows.Add(1);
            using var right = target.CreateDataReader();
            var result = await Verifier.CompareAsync(plan, left, right, 20, Token);
            Assert.Equal(VerificationStatus.Incomplete, result.Status);
            Assert.Equal(1, result.MatchedKeys);
            Assert.Contains("22012", result.Error);
        });

    [TransferFact]
    public Task AllTypesMatchAndVerificationIsReadOnly() =>
        WithMigration(async (source, destination, sql) =>
        {
            var before = await Snapshot(sql);
            var result = await Verify(source, destination);
            Assert.Equal(VerificationStatus.Passed, result.Status);
            Assert.NotNull(result.MigrationId);
            Assert.Equal(5, result.SourceRows);
            Assert.Equal(5, result.DestinationRows);
            Assert.Equal(5, result.MatchedKeys);
            Assert.Empty(result.Details);
            Assert.Equal(before, await Snapshot(sql));
        });

    [TransferFact]
    public Task DetectsOneUnitOfDecimalCorruptionWithoutTouchingDataOrCheckpoint() =>
        WithMigration(async (source, destination, sql) =>
        {
            await Execute(sql, """
                UPDATE dbo.[order]]s] SET amount = 1234567890123456789012345678901234.5679 WHERE [i"d] = -1
                """);
            var before = await Snapshot(sql);
            var result = await Verify(source, destination);
            Assert.Equal(VerificationStatus.Failed, result.Status);
            var detail = Assert.Single(result.Details);
            Assert.Equal(-1, detail.Key);
            Assert.Equal("amount", detail.Column);
            Assert.EndsWith(".5678", detail.Expected);
            Assert.EndsWith(".5679", detail.Actual);
            Assert.Equal(before, await Snapshot(sql));
        });

    [TransferFact]
    public Task MissingAndUnexpectedKeysIncludeBothTails() =>
        WithMigration(async (source, destination, sql) =>
        {
            await Execute(sql, """DELETE FROM dbo.[order]]s] WHERE [i"d] = 5""");
            var missing = await Verify(source, destination);
            Assert.Equal(VerificationStatus.Failed, missing.Status);
            Assert.Equal(new Difference(5, DifferenceKind.Missing), Assert.Single(missing.Details));
            await Execute(sql, """INSERT dbo.[order]]s] ([i"d]) VALUES (-2147483648), (0), (2147483647)""");
            var result = await Verify(source, destination);
            Assert.Equal(5, result.SourceRows);
            Assert.Equal(7, result.DestinationRows);
            Assert.Equal(4, result.MatchedKeys);
            Assert.Equal(1, result.MissingRows);
            Assert.Equal(3, result.UnexpectedRows);
            Assert.Equal(new[] { int.MinValue, 0, 5, int.MaxValue }, result.Details.Select(d => d.Key));
        });

    [TransferFact]
    public Task MultipleFieldChangesAreCountedPastLimit() =>
        WithMigration(async (source, destination, sql) =>
        {
            await Execute(sql, """
                UPDATE dbo.[order]]s] SET label = N'CAFÉ', notes = N'changed' WHERE [i"d] = -1;
                UPDATE dbo.[order]]s] SET notes = N'' WHERE [i"d] = 9;
                """);
            var result = await Verify(source, destination, limit: 1);
            Assert.Equal(VerificationStatus.Failed, result.Status);
            Assert.Equal(2, result.MismatchedRows);
            Assert.Equal(3, result.MismatchedFields);
            Assert.Equal(5, result.MatchedKeys);
            Assert.Equal("label", Assert.Single(result.Details).Column);
        });

    [TransferFact]
    public Task DifferentPhysicalOrderLargeUnicodeAndEquivalentOffsets() =>
        TransferIntegrationTests.WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            await using var large = new NpgsqlCommand("""
                UPDATE "Odd.Schema"."order]s" SET notes = repeat('🌍', 20000) || 'a' WHERE "i""d" = -1
                """, pg);
            await large.ExecuteNonQueryAsync();
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            await Execute(sql, "ALTER TABLE dbo.[order]]s] DROP COLUMN label");
            await Execute(sql, "ALTER TABLE dbo.[order]]s] ADD label nvarchar(6) NULL");
            await new Transfer(plan, 2).RunAsync(source, destination, Token);
            await Execute(sql, """UPDATE dbo.[order]]s] SET instant = SWITCHOFFSET(instant, '+03:00') WHERE [i"d] = -1""");
            Assert.True((await Verify(source, destination)).DataMatched);
            await Execute(sql, """
                UPDATE dbo.[order]]s] SET notes = notes + N'b', local_time = DATEADD(microsecond, 1, local_time)
                WHERE [i"d] = -1
                """);
            var result = await Verify(source, destination);
            Assert.Equal(2, result.MismatchedFields);
            Assert.Equal(new[] { "notes", "local_time" }, result.Details.Select(d => d.Column));
        });

    [TransferFact]
    public Task EmptyCompletedMigrationInCustomSchemaPasses() =>
        TransferIntegrationTests.WithDatabasesAsync(async (source, destination, _, pg, sql) =>
        {
            await using var clear = new NpgsqlCommand("""DELETE FROM "Odd.Schema"."order]s" """, pg);
            await clear.ExecuteNonQueryAsync();
            await Execute(sql, "CREATE SCHEMA reporting");
            var table = Assert.Single(await Databases.DiscoverAsync(source, "Odd.Schema", Token));
            var plan = SchemaTranslation.Translate(table, "reporting");
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            await new Transfer(plan, 1).RunAsync(source, destination, Token);
            var result = await Verify(source, destination, schema: "reporting");
            Assert.True(result.DataMatched);
            Assert.Equal(0, result.MatchedKeys);
            Assert.Equal(0, result.SourceRows);
            Assert.Equal(0, result.DestinationRows);
        });

    [TransferFact]
    public Task MissingMetadataAndActiveCheckpointAreRejectedWithoutWrites() =>
        TransferIntegrationTests.WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            var missing = await Verify(source, destination);
            Assert.Contains("migrator_meta", missing.Error);
            Assert.Equal(2, missing.ExitCode);
            await using var check = new SqlCommand("SELECT SCHEMA_ID('migrator_meta')", sql);
            Assert.Equal(DBNull.Value, await check.ExecuteScalarAsync());
            using var cancel = new CancellationTokenSource();
            var transfer = new Transfer(plan, 2) { BeforeAcknowledgement = _ => cancel.Cancel() };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                transfer.RunAsync(source, destination, cancel.Token));
            var before = await Snapshot(sql);
            var active = await Verify(source, destination);
            Assert.Equal(VerificationStatus.Incomplete, active.Status);
            Assert.Contains("active", active.Error);
            Assert.Equal(0, active.SourceRows);
            Assert.Equal(before, await Snapshot(sql));
        });

    [TransferFact]
    public Task ChangedSourceContractOrDestinationMetadataRejectsVerification() =>
        TransferIntegrationTests.WithDatabasesAsync(async (source, destination, plan, pg, sql) =>
        {
            await SchemaCreation.ApplyAsync(destination, plan, Token);
            await new Transfer(plan, 2).RunAsync(source, destination, Token);
            await Execute(sql, "ALTER TABLE dbo.[order]]s] ALTER COLUMN label nvarchar(7) NULL");
            Assert.Contains("Incompatible column", (await Verify(source, destination)).Error);
            await Execute(sql, "ALTER TABLE dbo.[order]]s] ALTER COLUMN label nvarchar(6) NULL");
            await using var alter = new NpgsqlCommand("""
                ALTER TABLE "Odd.Schema"."order]s" ALTER COLUMN local_time TYPE timestamp(6)
                """, pg);
            await alter.ExecuteNonQueryAsync();
            // Same SQL Server shape, different PostgreSQL modifier.
            Assert.Contains("Fingerprint mismatch", (await Verify(source, destination)).Error);
        });

    [TransferFact]
    public Task InvalidVersionObjectIdentityOrMissingCheckpointIsNotRepaired() =>
        WithMigration(async (source, destination, sql) =>
        {
            await Execute(sql, "UPDATE migrator_meta.schema_version SET version_number = 99");
            Assert.Contains("version", (await Verify(source, destination)).Error);
            await Execute(sql, """
                UPDATE migrator_meta.schema_version SET version_number = 1;
                UPDATE migrator_meta.checkpoints SET destination_object_id = 0;
                """);
            Assert.Contains("identity mismatch", (await Verify(source, destination)).Error);
            await Execute(sql, "DELETE FROM migrator_meta.checkpoints");
            Assert.Contains("Missing checkpoint", (await Verify(source, destination)).Error);
            await using var count = new SqlCommand("SELECT COUNT(*) FROM migrator_meta.checkpoints", sql);
            Assert.Equal(0, await count.ExecuteScalarAsync());
        });
}
