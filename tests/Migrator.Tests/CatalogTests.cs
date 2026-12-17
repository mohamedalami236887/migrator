using System.Data;

namespace Migrator.Tests;

public class CatalogTests
{
    [Fact]
    public async Task GroupsBySchemaAndTableAndPreservesKeyOrder()
    {
        using var rows = CreateRows();
        rows.Rows.Add("a", "items", "id", "integer", false, 1, 23u, "pg_catalog", "int4", -1, false, false, true, true);
        rows.Rows.Add("a", "items", "note", "character varying(40)", true, DBNull.Value,
            1043u, "pg_catalog", "varchar", 44, false, false, true, true);
        rows.Rows.Add("b", "items", "id", "integer", false, 2, 23u, "pg_catalog", "int4", -1, false, false, true, false);
        rows.Rows.Add("b", "items", "tenant", "integer", false, 1, 23u, "pg_catalog", "int4", -1, false, false, true, false);
        rows.Rows.Add("b", "zero", null, null, null, null, null, null, null, null, false, false, false, true);
        using var reader = rows.CreateDataReader();

        var tables = await Catalog.ReadAsync(reader, CancellationToken.None);

        Assert.Equal(3, tables.Count);
        Assert.Equal("a", tables[0].Schema);
        var varchar = new PostgresType(1043, "pg_catalog", "varchar", 44, "character varying(40)");
        Assert.Equal(new Column("note", varchar, true, null), tables[0].Columns[1]);
        Assert.True(tables[0].CanRead);
        Assert.False(tables[1].CanRead);
        Assert.False(tables[2].CanRead);
        Assert.Equal("Single integer primary key.", tables[0].KeyDiagnostic());
        Assert.Equal("b", tables[1].Schema);
        Assert.Equal(2, tables[1].Columns[0].KeyPosition);
        Assert.Equal(1, tables[1].Columns[1].KeyPosition);
        Assert.Contains("composite", tables[1].KeyDiagnostic());
        Assert.Empty(tables[2].Columns);
        Assert.Contains("no primary key", tables[2].KeyDiagnostic());
    }

    [Theory]
    [InlineData("pg_catalog", "uuid", "uuid")]
    [InlineData("pg_catalog", "int8", "bigint")]
    [InlineData("pg_catalog", "_int4", "integer[]")]
    [InlineData("custom", "int4", "integer")]
    public void RejectsNonInt32Keys(string schema, string name, string display)
    {
        var type = new PostgresType(99999, schema, name, -1, display);
        var table = new Table("public", "items", [new Column("id", type, false, 1)], false, false, true, true);
        Assert.StartsWith("Unsupported:", table.KeyDiagnostic());
        Assert.Contains(display, table.KeyDiagnostic());
    }

    [Fact]
    public void QuotesEachIdentifierSeparately()
    {
        var table = new Table("Odd.Schema", "A\"B", [], false, false, true, true);
        Assert.Equal("\"Odd.Schema\".\"A\"\"B\"", table.QualifiedName);
    }

    [Fact]
    public async Task EmptyCatalogReturnsNoTables()
    {
        using var rows = CreateRows();
        using var reader = rows.CreateDataReader();
        Assert.Empty(await Catalog.ReadAsync(reader, CancellationToken.None));
    }

    private static DataTable CreateRows()
    {
        var rows = new DataTable();
        rows.Columns.Add("schema", typeof(string));
        rows.Columns.Add("table", typeof(string));
        rows.Columns.Add("column", typeof(string));
        rows.Columns.Add("type", typeof(string));
        rows.Columns.Add("nullable", typeof(bool));
        rows.Columns.Add("position", typeof(int));
        rows.Columns.Add("oid", typeof(uint));
        rows.Columns.Add("type_schema", typeof(string));
        rows.Columns.Add("type_name", typeof(string));
        rows.Columns.Add("modifier", typeof(int));
        rows.Columns.Add("partitioned", typeof(bool));
        rows.Columns.Add("partition", typeof(bool));
        rows.Columns.Add("schema_usage", typeof(bool));
        rows.Columns.Add("table_select", typeof(bool));
        rows.Columns.Add("table_features", typeof(string)).DefaultValue = "";
        rows.Columns.Add("column_features", typeof(string)).DefaultValue = "";
        return rows;
    }
}
