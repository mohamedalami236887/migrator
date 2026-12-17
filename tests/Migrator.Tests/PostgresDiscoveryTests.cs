using Npgsql;

namespace Migrator.Tests;

public sealed class PostgresFactAttribute : FactAttribute
{
    public const string Variable = "MIGRATOR_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"PostgreSQL integration test skipped. Set {Variable} to a test server with CREATEDB.";
    }
}

public class PostgresDiscoveryTests
{
    [PostgresFact]
    [Trait("Category", "Integration")]
    public Task DiscoversOnlyApplicationTablesWithOrderedKeysTypesAndPartitionFlags() =>
        WithTestDatabaseAsync(async (source, fixture) =>
        {
            await ExecuteAsync(fixture, """
                CREATE SCHEMA "Odd.Schema";
                CREATE DOMAIN "Odd.Schema".code AS integer NOT NULL;
                CREATE TABLE "Odd.Schema".items (
                    id integer, tenant integer, label varchar(40), amount numeric(9,2),
                    code "Odd.Schema".code, PRIMARY KEY (tenant, id)
                );
                CREATE VIEW "Odd.Schema".ignored AS SELECT 1 AS x;
                CREATE SCHEMA migrator_meta;
                CREATE TABLE migrator_meta.hidden (id integer);
                CREATE TABLE public.items (id integer PRIMARY KEY) PARTITION BY RANGE (id);
                CREATE TABLE public.middle PARTITION OF public.items
                    FOR VALUES FROM (0) TO (100) PARTITION BY RANGE (id);
                CREATE TABLE public.leaf PARTITION OF public.middle DEFAULT;
                """);

            Task<IReadOnlyList<Table>> Discover(string? schema) =>
                Databases.DiscoverAsync(source, schema, CancellationToken.None);

            var table = Assert.Single(await Discover("Odd.Schema"));
            Assert.Equal("Odd.Schema", table.Schema);
            Assert.Equal("items", table.Name);
            Assert.True(table.CanRead);
            Assert.False(table.IsPartitioned);
            Assert.False(table.IsPartition);
            Assert.Equal(new[] { "id", "tenant", "label", "amount", "code" }, table.Columns.Select(c => c.Name));
            Assert.Equal(2, table.Columns[0].KeyPosition);
            Assert.Equal(1, table.Columns[1].KeyPosition);
            Assert.False(table.Columns[0].Nullable);
            Assert.Equal(new PostgresType(23, "pg_catalog", "int4", -1, "integer"), table.Columns[0].Type);
            Assert.True(table.Columns[2].Nullable);
            Assert.Null(table.Columns[2].KeyPosition);
            Assert.Equal(new PostgresType(1043, "pg_catalog", "varchar", 44, "character varying(40)"),
                table.Columns[2].Type);
            Assert.Equal((9 << 16) + 2 + 4, table.Columns[3].Type.Modifier);
            Assert.Equal("Odd.Schema", table.Columns[4].Type.Schema);
            Assert.Equal("code", table.Columns[4].Type.Name);
            Assert.False(table.Columns[4].Nullable);

            var all = await Discover(null);
            Assert.Equal(4, all.Count);
            Assert.DoesNotContain(all, t => t.Schema == "migrator_meta");
            var partitions = all.Where(t => t.Schema == "public").ToDictionary(t => t.Name);
            Assert.True(partitions["items"].IsPartitioned);
            Assert.False(partitions["items"].IsPartition);
            Assert.True(partitions["middle"].IsPartitioned);
            Assert.True(partitions["middle"].IsPartition);
            Assert.False(partitions["leaf"].IsPartitioned);
            Assert.True(partitions["leaf"].IsPartition);
            Assert.Empty(await Discover("migrator_meta"));
            Assert.Empty(await Discover("missing"));
            Assert.Empty(await Discover("Odd.Schema' OR TRUE --"));

            await ExecuteAsync(fixture, """
                CREATE SCHEMA translation;
                CREATE TABLE translation.valid (
                    id int PRIMARY KEY, label varchar(4001), cost numeric(38,4),
                    created timestamp, observed timestamptz
                );
                CREATE TABLE translation.invalid (
                    id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    amount numeric(5,-2) DEFAULT 0 CHECK (amount >= 0),
                    computed int GENERATED ALWAYS AS (id + 1) STORED
                );
                """);
            var sources = (await Discover("translation")).ToDictionary(t => t.Name);
            var preview = SchemaTranslation.Translate(sources["valid"]);
            Assert.Contains("[label] NVARCHAR(MAX)", preview.Ddl);
            Assert.Contains("[cost] DECIMAL(38,4)", preview.Ddl);
            Assert.Contains("[created] DATETIME2(6)", preview.Ddl);
            Assert.Contains("[observed] DATETIMEOFFSET(6)", preview.Ddl);
            var rejected = SchemaTranslation.Translate(sources["invalid"]);
            Assert.Null(rejected.Ddl);
            foreach (var reason in new[] { "identity", "default", "generated", "constraints", "NUMERIC(5,-2)" })
                Assert.Contains(rejected.Errors, e => e.Contains(reason));
        });

    internal static async Task WithTestDatabaseAsync(Func<string, NpgsqlConnection, Task> test)
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(PostgresFactAttribute.Variable))
        {
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        var database = $"migrator_test_{Guid.NewGuid():N}";
        var quoted = Table.Quote(database);
        await ExecuteAsync(admin, $"CREATE DATABASE {quoted} TEMPLATE template0");
        try
        {
            settings.Database = database;
            var source = settings.ConnectionString;
            await using var fixture = new NpgsqlConnection(source);
            await fixture.OpenAsync();
            Assert.Equal(database, fixture.Database);
            await test(source, fixture);
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP DATABASE {quoted}");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
