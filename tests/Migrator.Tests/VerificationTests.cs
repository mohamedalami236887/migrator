using System.Data;
using System.Data.SqlTypes;
using static Migrator.Tests.SchemaTranslationTests;

namespace Migrator.Tests;

public class VerificationTests
{
    private static readonly SchemaTranslation Plan = SchemaTranslation.Translate(
        Example(Field("label", "text"), Field("notes", "text")));

    private static async Task<VerificationResult> Compare(
        (int? Key, string? Label, string? Notes)[] source, (int? Key, string? Label, string? Notes)[] target,
        int limit = 20, CancellationToken token = default)
    {
        using var left = new Transfer(Plan, 1).CreateBatch();
        using var right = left.Clone();
        foreach (var row in source) left.Rows.Add(row.Key, row.Label, row.Notes);
        foreach (var row in target) right.Rows.Add(row.Key, row.Label, row.Notes);
        using var a = left.CreateDataReader();
        using var b = right.CreateDataReader();
        return await Verifier.CompareAsync(Plan, a, b, limit, token);
    }

    [Fact]
    public async Task EmptyStreamsPassOnlyAfterBothReachEof()
    {
        var result = await Compare([], []);
        Assert.True(result.Completed);
        Assert.True(result.DataMatched);
        Assert.Equal(VerificationStatus.Passed, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Details);
        Assert.True(result.FinishedUtc >= result.StartedUtc);
    }

    [Fact]
    public async Task EqualRowsWithGapsNullsAndBoundaryKeysPass()
    {
        (int?, string?, string?)[] rows = [(int.MinValue, "東京 🌍", null), (0, "", null), (int.MaxValue, null, "x")];
        var result = await Compare(rows, rows);
        Assert.True(result.DataMatched);
        Assert.Equal(3, result.MatchedKeys);
        Assert.Equal(3, result.SourceRows);
        Assert.Equal(3, result.DestinationRows);
    }

    [Fact]
    public async Task SameCountsDoNotHideDifferentKeysOrMismatchedRows()
    {
        var result = await Compare([(-2,"a",null), (0,"b","c"), (7,"d",null), (9,"x",null)],
            [(int.MinValue,"a",null), (0,"B","c"), (7,"d",null), (int.MaxValue,"x",null)]);
        Assert.Equal(VerificationStatus.Failed, result.Status);
        Assert.True(result.Completed);
        Assert.False(result.DataMatched);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(4, result.SourceRows);
        Assert.Equal(4, result.DestinationRows);
        Assert.Equal(2, result.MatchedKeys);
        Assert.Equal(2, result.MissingRows);
        Assert.Equal(2, result.UnexpectedRows);
        Assert.Equal(1, result.MismatchedRows);
        Assert.Equal(new[] { int.MinValue, -2, 0, 9, int.MaxValue }, result.Details.Select(d => d.Key));
        Assert.Equal(DifferenceKind.Missing, result.Details[1].Kind);
        Assert.Equal(DifferenceKind.Unexpected, result.Details[4].Kind);
        Assert.Equal("label", result.Details[2].Column);
    }

    [Fact]
    public async Task EitherStreamMayBeEmpty()
    {
        var missing = await Compare([(1,null,null),(2,null,null)], []);
        var extra = await Compare([], [(1,null,null),(2,null,null)]);
        Assert.Equal(2, missing.MissingRows);
        Assert.Equal(2, extra.UnexpectedRows);
        Assert.Equal(0, missing.DestinationRows);
        Assert.Equal(0, extra.SourceRows);
        Assert.False(missing.DataMatched);
        Assert.False(extra.DataMatched);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LimitOnlyAffectsDetails(int limit)
    {
        var result = await Compare([(1,null,""), (2,"x","a"), (4,"z",null)],
            [(1,"",null), (2,"X","b"), (3,"z",null)], limit);
        Assert.Equal(limit, result.Details.Count);
        Assert.Equal(2, result.MismatchedRows);
        Assert.Equal(4, result.MismatchedFields);
        Assert.Equal(1, result.MissingRows);
        Assert.Equal(1, result.UnexpectedRows);
        if (limit > 0)
        {
            Assert.Equal("NULL", result.Details[0].Expected);
            Assert.Equal("\"\"", result.Details[0].Actual);
        }
    }

    [Fact]
    public async Task StringsAreOrdinalAndTruncatedOnlyAfterComparison()
    {
        string prefix = new('x', 100_000);
        var result = await Compare([(1,"é",prefix + "🌍"), (2,"a ","🌍")],
            [(1,"e\u0301",prefix + "🌎"), (2,"a","🌍")]);
        Assert.Equal(3, result.MismatchedFields);
        Assert.Equal(2, result.MismatchedRows);
        Assert.All(result.Details, d => Assert.True(d.Expected!.Length < 256));
    }

    [Fact]
    public async Task CredentialLikeTextIsRedacted()
    {
        var result = await Compare([(4,"Host=localhost;Password=private",null)], [(4,"pwd=other",null)]);
        Assert.Equal("[redacted]", Assert.Single(result.Details).Expected);
        Assert.Equal("[redacted]", result.Details[0].Actual);
    }

    [Fact]
    public void DecimalComparisonUsesExactNumericEquality()
    {
        Assert.True(Verifier.Equivalent(SqlDecimal.Parse("1.2"), SqlDecimal.Parse("1.2000")));
        Assert.False(Verifier.Equivalent(SqlDecimal.Parse("1234567890123456789012345678901234.5678"),
            SqlDecimal.Parse("1234567890123456789012345678901234.5679")));
        Assert.False(Verifier.Equivalent(SqlDecimal.Parse("1.2"), 1.2m));
    }

    [Fact]
    public void TimestampsCompareWallClockTicksAndOffsetsCompareInstants()
    {
        var local = new DateTime(2024, 4, 1, 10, 0, 0).AddTicks(10);
        Assert.True(Verifier.Equivalent(local, DateTime.SpecifyKind(local, DateTimeKind.Utc)));
        Assert.False(Verifier.Equivalent(local, local.AddTicks(10)));
        var instant = new DateTimeOffset(local, TimeSpan.FromHours(2));
        Assert.True(Verifier.Equivalent(instant, instant.ToUniversalTime()));
        Assert.False(Verifier.Equivalent(instant, instant.AddTicks(10)));
        Assert.False(Verifier.Equivalent(local, instant));
    }

    [Fact]
    public async Task InvalidReaderKeyAfterFirstMatchLeavesPartialCounts()
    {
        var result = await Compare([(1,"ok",null), (2,"ok",null)], [(1,"ok",null), (null,"ok",null)]);
        Assert.Equal(1, result.MatchedKeys);
        Assert.False(result.Completed);
        Assert.False(result.DataMatched);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task OutOfOrderKeysAndCancellationNeverPass()
    {
        var result = await Compare([(2,null,null),(1,null,null)], [(2,null,null)]);
        Assert.Equal(VerificationStatus.Incomplete, result.Status);
        var cancelled = await Compare([], [], token: new CancellationToken(true));
        Assert.True(cancelled.Cancelled);
        Assert.Equal(130, cancelled.ExitCode);
        Assert.False(cancelled.Completed);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("1000", true)]
    [InlineData("-1", false)]
    [InlineData("1001", false)]
    [InlineData("1.5", false)]
    public void DiagnosticLimitHasAFixedUpperBound(string input, bool valid) =>
        Assert.Equal(valid, Verifier.TryParseLimit(input, out _));

    [Fact]
    public void DestinationQueryProjectsAndQuotesInSourceOrder()
    {
        Assert.Equal("SELECT [i]]d], [label], [notes] FROM [dbo].[order]]s] ORDER BY [i]]d] ASC",
            Verifier.DestinationQuery(Plan));
    }
}
