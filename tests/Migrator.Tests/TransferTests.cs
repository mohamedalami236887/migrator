using System.Data;
using System.Data.SqlTypes;
using static Migrator.Tests.SchemaTranslationTests;

namespace Migrator.Tests;

public class TransferTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("100000", true)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("100001", false)]
    [InlineData("1.5", false)]
    [InlineData(" ", false)]
    [InlineData("2147483648", false)]
    public void ValidatesSize(string value, bool valid)
    {
        Assert.Equal(1000, Transfer.DefaultSize);
        Assert.Equal(valid, Transfer.TryParseSize(value, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task ReadsAtMostTwoRowsWithoutSkippingOrRepeating(int count)
    {
        var transfer = new Transfer(SchemaTranslation.Translate(Example()), 2);
        using var input = new DataTable();
        input.Columns.Add("id", typeof(int));
        for (int i = 0; i < count; i++) input.Rows.Add(i);
        using var reader = input.CreateDataReader();
        using var batch = transfer.CreateBatch();
        for (int i = 0; i < count; i += 2)
        {
            Assert.Equal(Math.Min(2, count - i), await transfer.ReadBatchAsync(reader, batch, default));
            for (int j = 0; j < batch.Rows.Count; j++) Assert.Equal(i + j, batch.Rows[j][0]);
        }
        Assert.Equal(0, await transfer.ReadBatchAsync(reader, batch, default));
        Assert.Empty(batch.Rows);
        Assert.Equal(0, transfer.CommittedRows);
        Assert.Equal(0, transfer.CommittedBatches);
    }

    [Fact]
    public void QueryQuotesEveryIdentifierAndOrdersByTheKey()
    {
        var table = Example(Field("x\"y", "text")) with { Schema = "a.b", Name = "T\"1" };
        var transfer = new Transfer(SchemaTranslation.Translate(table), 1);
        Assert.Equal("""
            SELECT "i]d", "x""y" FROM "a.b"."T""1" ORDER BY "i]d" ASC
            """, transfer.Query);
    }

    private static TransferColumn Column(string type, bool nullable = true) =>
        TransferColumn.From(new SqlColumn("value", type, nullable), "id");

    [Fact]
    public void PreservesNullsAndChecksUtf16Units()
    {
        var field = Column("NVARCHAR(2)");
        Assert.Same(DBNull.Value, field.ConvertValue(DBNull.Value));
        Assert.Throws<InvalidDataException>(() => Column("INT", false).ConvertValue(DBNull.Value));
        Assert.Equal("🌍", field.ConvertValue("🌍"));
        Assert.Throws<InvalidDataException>(() => field.ConvertValue("🌍a"));
        Assert.Equal("🌍a", Column("NVARCHAR(MAX)").ConvertValue("🌍a"));
    }

    [Fact]
    public void PreservesWallTimeAndNormalizesInstantsToUtc()
    {
        var time = (DateTime)Column("DATETIME2(6)").ConvertValue(-1L);
        Assert.Equal(DateTimeKind.Unspecified, time.Kind);
        Assert.Equal(new DateTime(2000, 1, 1).AddTicks(-10), time);
        var instant = (DateTimeOffset)Column("DATETIMEOFFSET(6)").ConvertValue(-1L);
        Assert.Equal(time, instant.DateTime);
        Assert.Equal(TimeSpan.Zero, instant.Offset);
        Assert.Throws<OverflowException>(() => Column("DATETIME2(6)").ConvertValue(long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => Column("DATE").ConvertValue(int.MinValue));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-1000.00")]
    [InlineData("1.234")]
    public void RejectsNonFiniteOrInexactDecimal(string value) =>
        Assert.Throws<InvalidDataException>(() => Column("DECIMAL(5,2)").ConvertValue(value));

    [Theory]
    [InlineData("DECIMAL(5,2)", "-999.99")]
    [InlineData("DECIMAL(38,0)", "99999999999999999999999999999999999999")]
    [InlineData("DECIMAL(38,38)", "0.99999999999999999999999999999999999999")]
    public void PreservesExactDecimals(string type, string value) =>
        Assert.Equal(value, ((SqlDecimal)Column(type).ConvertValue(value)).ToString());

    [Fact]
    public void MatchesByNameAndChecksEveryMetadataField()
    {
        var id = TransferColumn.From(new SqlColumn("id", "INT", false), "id");
        var data = Column("DECIMAL(9,2)");
        var shape = data.Shape;
        TransferColumn[] expected = [id, data];
        Assert.Equal(new[] { 1, 0 }, TransferDestination.Match(expected, [("value", shape), ("id", id.Shape)]));
        foreach (var bad in new[] { shape with { Type = "INT" }, shape with { Length = 9 },
            shape with { Precision = 8 }, shape with { Scale = 3 }, shape with { Nullable = false },
            shape with { KeyOrdinal = 2 } })
            Assert.Throws<InvalidDataException>(() => TransferDestination.Match(expected, [("id", id.Shape), ("value", bad)]));
        Assert.Throws<InvalidDataException>(() => TransferDestination.Match(expected, [("id", id.Shape), ("Value", shape)]));
        Assert.Throws<InvalidDataException>(() => TransferDestination.Match(expected, []));
        Assert.Throws<InvalidDataException>(() => TransferDestination.Match(expected, [("id", id.Shape)]));
    }

    [Fact]
    public void UnknownCommitRetainsCauseAndIdentifiesUnconfirmedBatch()
    {
        var cause = new IOException("connection lost");
        var failure = new BatchCommitUnknownException(3, 25, cause);
        Assert.Same(cause, failure.InnerException);
        Assert.Contains("Batch 3 (25 rows)", failure.Message);
        Assert.Contains("outcome unknown", failure.Message);
    }
}
