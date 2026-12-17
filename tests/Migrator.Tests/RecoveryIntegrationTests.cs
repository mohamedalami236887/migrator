using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator.Tests;

[Trait("Category", "Integration")]
public class RecoveryIntegrationTests
{
    private static readonly int[] Keys = [int.MinValue, -8, -3, 0, 6, 9, 99, 1001, 1009];
    private static readonly CancellationToken Token = CancellationToken.None;
    private const string Fixture = """
        CREATE TABLE public.items (label varchar(8), id integer PRIMARY KEY);
        INSERT INTO public.items (id) VALUES (6), (1009), (-3), (0), (-2147483648), (99), (-8), (9), (1001);
        """;

    private static async Task<SchemaTranslation> Discover(string source) =>
        SchemaTranslation.Translate(Assert.Single(await Databases.DiscoverAsync(source, "public", Token)));

    private static Task WithDatabases(Func<string, string, SchemaTranslation, NpgsqlConnection, SqlConnection, Task> test) =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (source, pg) =>
        {
            await using var setup = new NpgsqlCommand(Fixture, pg);
            await setup.ExecuteNonQueryAsync();
            var plan = await Discover(source);
            await SqlServerCreationTests.WithTestDatabaseAsync(async (destination, sql) =>
            {
                await SchemaCreation.ApplyAsync(destination, plan, Token);
                await test(source, destination, plan, pg, sql);
            });
        });

    private static async Task Execute(SqlConnection sql, string statement)
    {
        await using var command = new SqlCommand(statement, sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertBoundary(SqlConnection sql, Checkpoint expected)
    {
        await using var command = new SqlCommand("""
            SELECT last_key, committed_rows, committed_batches, [state], updated_utc
            FROM migrator_meta.checkpoints WHERE destination_schema = 'dbo' AND destination_table = 'items';
            SELECT id FROM dbo.items ORDER BY id;
            """, sql);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expected.LastKey, reader.IsDBNull(0) ? (int?)null : reader.GetInt32(0));
        Assert.Equal(expected.Rows, reader.GetInt64(1));
        Assert.Equal(expected.Batches, reader.GetInt64(2));
        Assert.Equal(expected.Completed ? "completed" : "active", reader.GetString(3));
        Assert.False(reader.IsDBNull(4));
        Assert.False(await reader.ReadAsync());
        Assert.True(await reader.NextResultAsync());
        var keys = new List<int>();
        while (await reader.ReadAsync()) keys.Add(reader.GetInt32(0));
        Assert.Equal(Keys.Take((int)expected.Rows), keys);
    }

    private static async Task<Transfer> Interrupt(string source, string destination, SchemaTranslation plan,
        int size, int stopAt)
    {
        using var cancel = new CancellationTokenSource();
        var transfer = new Transfer(plan, size)
        {
            BeforeAcknowledgement = next =>
            {
                if (next.Batches == stopAt) cancel.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.RunAsync(source, destination, cancel.Token));
        Assert.Equal(stopAt, transfer.CommittedBatches);
        return transfer;
    }

    [PostgresFact]
    public Task ResumePredicateUsesAnExclusiveTypedBoundary() =>
        PostgresDiscoveryTests.WithTestDatabaseAsync(async (source, pg) =>
        {
            await using var setup = new NpgsqlCommand(Fixture, pg);
            await setup.ExecuteNonQueryAsync();
            var transfer = new Transfer(await Discover(source), 2);
            foreach (int? key in new int?[] { null, int.MinValue, -8, 0, 10, int.MaxValue })
            {
                await using var query = transfer.Select(pg, key);
                Assert.Equal(key.HasValue ? 1 : 0, query.Parameters.Count);
                if (key.HasValue) Assert.Contains("WHERE \"id\" > $1 ORDER BY \"id\" ASC", query.CommandText);
                await using var reader = await query.ExecuteReaderAsync();
                var rows = new List<int>();
                while (await reader.ReadAsync()) rows.Add(reader.GetInt32(1));
                Assert.Equal(Keys.Where(k => !key.HasValue || k > key), rows);
            }
        });

    [TransferFact]
    public Task TwoCommittedBatchesResumeAfterZeroWithDifferentSize() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            var first = await Interrupt(source, destination, plan, 2, 2);
            var boundary = new Checkpoint(0, 4, 2, false);
            await AssertBoundary(sql, boundary);
            var resumed = new Transfer(await Discover(source), 3);
            await resumed.RunAsync(source, destination, Token, resume: true);
            Assert.Equal(first.MigrationId, resumed.MigrationId);
            Assert.Equal(boundary, resumed.Starting);
            Assert.Equal(5, resumed.CommittedRows);
            Assert.Equal(2, resumed.CommittedBatches);
            await AssertBoundary(sql, new(1009, 9, 4, true));
            var repeat = new Transfer(plan, 1);
            await repeat.RunAsync(source, destination, Token, resume: true);
            Assert.Equal(0, repeat.CommittedRows);
            Assert.Equal(0, repeat.CommittedBatches);
            await AssertBoundary(sql, new(1009, 9, 4, true));
        });

    [TransferFact]
    public Task RejectedCheckpointRollsBackSuccessfulBulkCopy() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            await Interrupt(source, destination, plan, 2, 1);
            await Execute(sql, "ALTER TABLE migrator_meta.checkpoints ADD CONSTRAINT reject_second CHECK (committed_batches < 2)");
            var second = new Transfer(plan, 2);
            var failure = await Assert.ThrowsAsync<SqlException>(() =>
                second.RunAsync(source, destination, Token, resume: true));
            Assert.Contains(failure.Errors.Cast<SqlError>(), e => e.Number == 547);
            Assert.Contains("Checkpoint update", second.Stage);
            Assert.Equal(0, second.CommittedRows);
            await AssertBoundary(sql, new(-8, 2, 1, false));
            await Execute(sql, "ALTER TABLE migrator_meta.checkpoints DROP CONSTRAINT reject_second");
            await new Transfer(plan, 2).RunAsync(source, destination, Token, resume: true);
            await AssertBoundary(sql, new(1009, 9, 5, true));
        });

    [TransferFact]
    public Task LostAcknowledgementResumesFromStoredCommit() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            var first = new Transfer(plan, 3)
            {
                BeforeAcknowledgement = _ => throw new IOException("Simulated lost reply")
            };
            await Assert.ThrowsAsync<BatchCommitUnknownException>(() => first.RunAsync(source, destination, Token));
            Assert.Equal(0, first.CommittedRows);
            await AssertBoundary(sql, new(-3, 3, 1, false));
            var resumed = new Transfer(plan, 3);
            await resumed.RunAsync(source, destination, Token, resume: true);
            Assert.Equal(6, resumed.CommittedRows);
            await AssertBoundary(sql, new(1009, 9, 3, true));
        });

    [TransferFact]
    public Task LastBatchCanCommitBeforeCompletion() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            await Interrupt(source, destination, plan, 9, 1);
            await AssertBoundary(sql, new(1009, 9, 1, false));
            var finish = new Transfer(plan, 1);
            await finish.RunAsync(source, destination, Token, resume: true);
            Assert.Equal(0, finish.CommittedRows);
            await AssertBoundary(sql, new(1009, 9, 1, true));
        });

    [TransferFact]
    public Task ChangedSourceModifierRejectsResumeBeforeCopy() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            await Interrupt(source, destination, plan, 2, 1);
            await using var alter = new NpgsqlCommand("ALTER TABLE public.items ALTER COLUMN label TYPE varchar(9)", pg);
            await alter.ExecuteNonQueryAsync();
            var changed = new Transfer(await Discover(source), 2);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                changed.RunAsync(source, destination, Token, resume: true));
            Assert.Contains("Fingerprint mismatch", error.Message);
            await AssertBoundary(sql, new(-8, 2, 1, false));
        });

    [TransferFact]
    public Task EmptyCompletionIsDurableEvenWhenAcknowledgementIsLost() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            await using var empty = new NpgsqlCommand("DELETE FROM public.items", pg);
            await empty.ExecuteNonQueryAsync();
            var first = new Transfer(plan, 10) { BeforeAcknowledgement = _ => throw new IOException() };
            await Assert.ThrowsAsync<CheckpointCommitUnknownException>(() => first.RunAsync(source, destination, Token));
            Assert.False(first.Current.Completed);
            var done = new Checkpoint(null, 0, 0, true);
            await AssertBoundary(sql, done);
            var repeat = new Transfer(plan, 1);
            await repeat.RunAsync(source, destination, Token, resume: true);
            Assert.Equal(done, repeat.Starting);
            Assert.Equal(0, repeat.CommittedRows);
            await Assert.ThrowsAsync<InvalidDataException>(() => new Transfer(plan, 1).RunAsync(source, destination, Token));
            await AssertBoundary(sql, done);
        });

    [TransferFact]
    public Task NonemptyDestinationCannotBeAdoptedAndResumeNeverInstallsMetadata() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            await Execute(sql, "INSERT INTO dbo.items (id) VALUES (42)");
            var missing = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new Transfer(plan, 2).RunAsync(source, destination, Token, resume: true));
            Assert.Contains("migrator_meta", missing.Message);
            var adoption = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new Transfer(plan, 2).RunAsync(source, destination, Token));
            Assert.Contains("not empty", adoption.Message);
            await using var verify = new SqlCommand("SELECT id FROM dbo.items WHERE SCHEMA_ID('migrator_meta') IS NULL", sql);
            Assert.Equal(42, await verify.ExecuteScalarAsync());
        });

    [TransferFact]
    public Task MetadataSafetyRejectsResetWrongIdentityVersionAndMissingRow() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            await Execute(sql, "CREATE TABLE dbo.unrelated (id int); INSERT INTO dbo.unrelated VALUES (42)");
            await Interrupt(source, destination, plan, 2, 1);
            await Assert.ThrowsAsync<InvalidDataException>(() => new Transfer(plan, 2).RunAsync(source, destination, Token));
            await AssertBoundary(sql, new(-8, 2, 1, false));
            await Execute(sql, "ALTER TABLE dbo.items ALTER COLUMN label nvarchar(10) NULL");
            var incompatible = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new Transfer(plan, 2).RunAsync(source, destination, Token, resume: true));
            Assert.Contains("Incompatible column", incompatible.Message);
            await Execute(sql, "ALTER TABLE dbo.items ALTER COLUMN label nvarchar(8) NULL");
            await using var other = new NpgsqlCommand("CREATE SCHEMA another; CREATE TABLE another.items (id int PRIMARY KEY)", pg);
            await other.ExecuteNonQueryAsync();
            var otherPlan = SchemaTranslation.Translate(Assert.Single(await Databases.DiscoverAsync(source, "another", Token)));
            var wrong = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new Transfer(otherPlan, 2).RunAsync(source, destination, Token, resume: true));
            Assert.Contains("identity mismatch", wrong.Message);

            await Execute(sql, "UPDATE migrator_meta.schema_version SET version_number = 99");
            var version = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new Transfer(plan, 2).RunAsync(source, destination, Token, resume: true));
            Assert.Contains("version", version.Message);
            await AssertBoundary(sql, new(-8, 2, 1, false));
            await Execute(sql, "UPDATE migrator_meta.schema_version SET version_number = 1; DELETE FROM migrator_meta.checkpoints");
            var missing = await Assert.ThrowsAsync<InvalidDataException>(() =>
                new Transfer(plan, 2).RunAsync(source, destination, Token, resume: true));
            Assert.Contains("Missing checkpoint", missing.Message);
            await using var check = new SqlCommand("""
                SELECT id FROM dbo.unrelated WHERE NOT EXISTS (SELECT 1 FROM migrator_meta.checkpoints)
                    AND (SELECT COUNT(*) FROM dbo.items) = 2
                """, sql);
            Assert.Equal(42, await check.ExecuteScalarAsync());
        });

    [TransferFact]
    public Task InterruptedBeforeFirstReadCanResumeFromNullBoundary() =>
        WithDatabases(async (source, destination, plan, pg, sql) =>
        {
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new Transfer(plan, 2).RunAsync(source, destination, cancel.Token, started: (_, _) => cancel.Cancel()));
            await AssertBoundary(sql, Checkpoint.Initial);
            await new Transfer(plan, 3).RunAsync(source, destination, Token, resume: true);
            await AssertBoundary(sql, new(1009, 9, 3, true));
        });
}
