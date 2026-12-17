namespace Migrator.Tests;

public class SchemaTranslationTests
{
    internal static Column Field(string name, string type, int modifier = -1, bool nullable = true, int? key = null)
        => new(name, new PostgresType(0, "pg_catalog", type, modifier, type), nullable, key);

    internal static Table Example(params Column[] fields) => new("public", "order]s",
        [Field("i]d", "int4", nullable: false, key: 1), .. fields], false, false, true, true);

    [Fact]
    public void PreservesFidelityWarningsForEachAffectedColumn()
    {
        var plan = SchemaTranslation.Translate(Example(
            Field("first", "varchar", 44), Field("second", "varchar", 44), Field("wide", "varchar", 4005),
            Field("local", "timestamp", 3), Field("instant", "timestamptz"),
            Field("cost", "numeric", (9 << 16) + 2 + 4)));
        Assert.True(plan.Supported);
        void Check(string column, string detail) =>
            Assert.Contains(plan.Warnings, w => w.ColumnName == column && w.Message.Contains(detail));

        Check("first", "UTF-16");
        Check("second", "UTF-16");
        Check("wide", "NVARCHAR(MAX)");
        Check("local", "9999");
        Check("local", "wall-clock");
        Check("local", "precision");
        Check("instant", "9999");
        Check("instant", "UTC");
        Check("cost", "NaN");
    }

    [Fact]
    public void UnknownCommitDiagnosticIdentifiesTheTargetAndRetainsTheCause()
    {
        var plan = SchemaTranslation.Translate(Example());
        var cause = new IOException("lost connection");
        var failure = new SchemaCommitUnknownException(plan, cause);
        Assert.Same(cause, failure.InnerException);
        Assert.Contains("outcome unknown", failure.Message);
        Assert.Contains("[dbo].[order]]s]", failure.Message);
        Assert.Contains("before retrying", failure.Message);
    }

    [Theory]
    [InlineData("int2", -1, "SMALLINT")]
    [InlineData("int4", -1, "INT")]
    [InlineData("int8", -1, "BIGINT")]
    [InlineData("bool", -1, "BIT")]
    [InlineData("uuid", -1, "UNIQUEIDENTIFIER")]
    [InlineData("varchar", 5, "NVARCHAR(1)")]
    [InlineData("varchar", 4004, "NVARCHAR(4000)")]
    [InlineData("varchar", 4005, "NVARCHAR(MAX)")]
    [InlineData("text", -1, "NVARCHAR(MAX)")]
    [InlineData("date", -1, "DATE")]
    [InlineData("timestamp", -1, "DATETIME2(6)")]
    [InlineData("timestamp", 0, "DATETIME2(6)")]
    [InlineData("timestamptz", 6, "DATETIMEOFFSET(6)")]
    [InlineData("numeric", (38 << 16) + 38 + 4, "DECIMAL(38,38)")]
    [InlineData("numeric", (1 << 16) + 4, "DECIMAL(1,0)")]
    public void MapsStructuredType(string type, int modifier, string expected)
    {
        var plan = SchemaTranslation.Translate(Example(Field("data", type, modifier)));
        Assert.True(plan.Supported);
        Assert.Empty(plan.Errors);
        Assert.Equal(new SqlColumn("data", expected, true), plan.Columns[1]);
        Assert.Contains($"[data] {expected} NULL", plan.Ddl);
    }

    [Theory]
    [InlineData("jsonb", -1)]
    [InlineData("_int4", -1)]
    [InlineData("varchar", -1)]
    [InlineData("varchar", 4)]
    [InlineData("timestamp", 7)]
    [InlineData("numeric", -1)]
    [InlineData("numeric", 4)]
    [InlineData("numeric", (39 << 16) + 4)]
    [InlineData("numeric", (3 << 16) + 5 + 4)]
    [InlineData("numeric", (3 << 16) + 2047 + 4)]
    public void InvalidColumnSuppressesAllDdl(string type, int modifier)
    {
        var plan = SchemaTranslation.Translate(Example(Field("bad", type, modifier)));
        Assert.False(plan.Supported);
        Assert.Null(plan.Ddl);
        Assert.Contains("bad", Assert.Single(plan.Errors));
    }

    [Fact]
    public void PreviewQuotesIdentifiersAndPreservesNullabilityAndKey()
    {
        var plan = SchemaTranslation.Translate(Example(Field("select", "text")), "a].b");
        Assert.Equal("i]d", Assert.Single(plan.PrimaryKey));
        Assert.Equal("""
            CREATE TABLE [a]].b].[order]]s] (
                [i]]d] INT NOT NULL,
                [select] NVARCHAR(MAX) NULL,
                PRIMARY KEY ([i]]d])
            );
            """.ReplaceLineEndings("\n"), plan.Ddl);
    }

    [Fact]
    public async Task ApplyRequiresAnExplicitDatabaseBeforeOpeningSqlServer()
    {
        var plan = SchemaTranslation.Translate(Example());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            SchemaCreation.ApplyAsync("Server=localhost;Integrated Security=True", plan, CancellationToken.None));
    }

    [Fact]
    public void PreservesCompositeKeyOrderForDiagnosticsButGeneratesNoDdl()
    {
        var source = Example() with { Columns = [
            Field("id", "int4", nullable: false, key: 2),
            Field("tenant", "int4", nullable: false, key: 1)
        ] };
        var plan = SchemaTranslation.Translate(source);
        Assert.Equal(new[] { "tenant", "id" }, plan.PrimaryKey);
        Assert.Contains("composite", Assert.Single(plan.Errors));
        Assert.Null(plan.Ddl);
    }

    [Fact]
    public async Task InvalidTablesCannotReachTheConnection()
    {
        var table = Example();
        Table[] invalid = [
            table with { IsPartitioned = true },
            table with { IsPartition = true },
            table with { HasTableSelect = false },
            table with { Columns = [Field("a", "int4")] },
            table with { Columns = [Field("a", "int8", nullable: false, key: 1)] },
            table with { UnsupportedFeatures = "user triggers" },
            table with { Name = "#temporary" },
            table with { Name = new string('x', 129) },
            Example(Field("more", "int4", nullable: false, key: 2)),
            Example(Field("I]D", "int4")),
            Example(Field("a", "text") with { UnsupportedFeatures = "default expression" }),
            Example(new Column("a", new PostgresType(42, "other", "int4", -1, "integer"), true, null)),
            Example(Enumerable.Range(0, 520).Select(i => Field($"col{i}", "uuid")).ToArray())
        ];
        foreach (var source in invalid)
        {
            var plan = SchemaTranslation.Translate(source);
            Assert.NotEmpty(plan.Errors);
            Assert.Null(plan.Ddl);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SchemaCreation.ApplyAsync("invalid connection string", plan, CancellationToken.None));
        }
        Assert.Null(SchemaTranslation.Translate(table, "migrator_meta").Ddl);
    }
}
