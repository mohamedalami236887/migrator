using Microsoft.Data.SqlClient;
using static Migrator.Tests.SchemaTranslationTests;

namespace Migrator.Tests;

public sealed class SqlServerFactAttribute : FactAttribute
{
    public const string Variable = "MIGRATOR_TEST_SQLSERVER";

    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to a SQL Server test instance with CREATE DATABASE permission.";
    }
}

public class SqlServerCreationTests
{
    [SqlServerFact]
    [Trait("Category", "Integration")]
    public Task PreviewIsReadOnlyAndApplyCreatesOnceWithoutReplacingData() =>
        WithTestDatabaseAsync(async (destination, probe) =>
        {
            var plan = SchemaTranslation.Translate(Example(Field("label", "varchar", 44),
                Field("amount", "numeric", (9 << 16) + 2 + 4, false), Field("instant", "timestamptz")));
            Assert.True(plan.Supported);
            await using var count = new SqlCommand("SELECT COUNT(*) FROM sys.tables WHERE name = N'order]s'", probe);
            Assert.Equal(0, await count.ExecuteScalarAsync());

            await SchemaCreation.ApplyAsync(destination, plan, CancellationToken.None);
            await using var metadata = new SqlCommand("""
                SELECT c.name, TYPE_NAME(c.user_type_id), c.max_length, c.precision, c.scale,
                       c.is_nullable, ISNULL(k.key_ordinal, 0)
                FROM sys.tables t
                JOIN sys.columns c ON c.object_id = t.object_id
                LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
                LEFT JOIN sys.index_columns k ON k.object_id = i.object_id
                    AND k.index_id = i.index_id AND k.column_id = c.column_id
                WHERE t.schema_id = SCHEMA_ID('dbo') AND t.name = N'order]s'
                ORDER BY c.column_id
                """, probe);
            // Name, SQL type, storage bytes, precision, scale, nullable, primary-key ordinal.
            (string, string, int, int, int, bool, int)[] expected =
            [
                ("i]d", "int", 4, 10, 0, false, 1),
                ("label", "nvarchar", 80, 0, 0, true, 0),
                ("amount", "decimal", 5, 9, 2, false, 0),
                ("instant", "datetimeoffset", 10, 33, 6, true, 0)
            ];
            await using (var rows = await metadata.ExecuteReaderAsync())
            {
                foreach (var column in expected)
                {
                    Assert.True(await rows.ReadAsync());
                    Assert.Equal(column, (rows.GetString(0), rows.GetString(1), (int)rows.GetInt16(2),
                        (int)rows.GetByte(3), (int)rows.GetByte(4), rows.GetBoolean(5), (int)rows.GetByte(6)));
                }
                Assert.False(await rows.ReadAsync());
            }

            await ExecuteAsync(probe, "INSERT INTO dbo.[order]]s] ([i]]d], amount) VALUES (42, 1.25)");
            var conflict = await Assert.ThrowsAsync<SqlException>(() =>
                SchemaCreation.ApplyAsync(destination, plan, CancellationToken.None));
            Assert.Equal(50003, conflict.Number);
            await using var sentinel = new SqlCommand("SELECT [i]]d] FROM dbo.[order]]s]", probe);
            Assert.Equal(42, await sentinel.ExecuteScalarAsync());
        });

    [SqlServerFact]
    [Trait("Category", "Integration")]
    public Task FailedCreateDoesNotLeaveADestinationTable() =>
        WithTestDatabaseAsync(async (destination, probe) =>
        {
            var plan = SchemaTranslation.Translate(Example());
            Assert.True(plan.Supported);
            await ExecuteAsync(probe, """
                CREATE TRIGGER RejectCreate ON DATABASE FOR CREATE_TABLE AS
                BEGIN
                    THROW 51001, 'Intentional CREATE TABLE failure for rollback test.', 1;
                END
                """);

            var failure = await Assert.ThrowsAsync<SqlException>(() =>
                SchemaCreation.ApplyAsync(destination, plan, CancellationToken.None));
            Assert.Contains(failure.Errors.Cast<SqlError>(), error => error.Number == 51001);
            await using var count = new SqlCommand(
                "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name = @name", probe);
            count.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = plan.TableName;
            Assert.Equal(0, await count.ExecuteScalarAsync());
        });

    internal static async Task WithTestDatabaseAsync(Func<string, SqlConnection, Task> test)
    {
        var settings = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(SqlServerFactAttribute.Variable))
        {
            InitialCatalog = "master", Pooling = false
        };
        Assert.Empty(settings.AttachDBFilename);
        await using var admin = new SqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        var database = $"MigratorTest_{Guid.NewGuid():N}";
        await ExecuteAsync(admin, $"CREATE DATABASE [{database}]");
        try
        {
            settings.InitialCatalog = database;
            var destination = settings.ConnectionString;
            await using var probe = new SqlConnection(destination);
            await probe.OpenAsync();
            Assert.Equal(database, probe.Database);
            await test(destination, probe);
            // The non-pooled probe is disposed on leaving this scope, before DROP DATABASE.
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP DATABASE [{database}]");
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
