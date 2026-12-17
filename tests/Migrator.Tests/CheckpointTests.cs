using System.Globalization;
using static Migrator.Tests.SchemaTranslationTests;

namespace Migrator.Tests;

public class CheckpointTests
{
    private static MigrationContract Contract(Table table, string schema = "dbo", string database = "source") =>
        MigrationContract.Create(SchemaTranslation.Translate(table, schema), "localhost", 5432, database, "server", "target");

    [Fact]
    public void AbsenceIsDistinctFromEveryIntegerAndBoundariesOnlyAdvance()
    {
        Assert.Null(Checkpoint.Initial.LastKey);
        var negative = Checkpoint.Initial.Advance(int.MinValue, 1);
        var zero = negative.Advance(0, 4);
        Assert.Equal(new Checkpoint(0, 5, 2, false), zero);
        Assert.Equal(new Checkpoint(int.MaxValue, 6, 3, false), zero.Advance(int.MaxValue, 1));
        Assert.Throws<InvalidDataException>(() => zero.Advance(0, 1));
        Assert.Throws<InvalidDataException>(() => zero.Advance(-1, 1));
        Assert.Throws<InvalidDataException>(() => zero.Advance(2, 0));
        Assert.Throws<InvalidDataException>(() => (zero with { Completed = true }).Advance(1, 1));
    }

    [Fact]
    public void FingerprintCoversRawModifiersOrderKeysNullabilityAndMapping()
    {
        var table = Example(Field("a", "varchar", 5004), Field("b", "int4", nullable: false));
        var original = Contract(table);
        var id = table.Columns[0];
        var a = table.Columns[1];
        var b = table.Columns[2];
        // Both VARCHAR lengths map to MAX but have distinct source contracts.
        Table[] changes = [
            table with { Columns = [id, a with { Type = a.Type with { Modifier = 5005 } }, b] },
            table with { Columns = [id, b, a] },
            table with { Columns = [id, a with { Nullable = false }, b] },
            table with { Columns = [id with { KeyPosition = null }, a, b with { KeyPosition = 1 }] },
            table with { Columns = [id, a with { Name = "A" }, b] },
            table with { Columns = [id, a, Field("b", "int8", nullable: false)] }
        ];
        foreach (var changed in changes)
        {
            var other = Contract(changed);
            Assert.Equal(original.Id, other.Id);
            Assert.NotEqual(original.Fingerprint, other.Fingerprint);
        }
    }

    [Fact]
    public void RouteBindsBothEndpointsAndLengthPrefixesSeparateIdentifiers()
    {
        var table = Example() with { Schema = "a.b", Name = "c" };
        var original = Contract(table);
        Assert.NotEqual(original.Id, Contract(table with { Schema = "a", Name = "b.c" }).Id);
        Assert.NotEqual(original.Id, Contract(table with { Schema = "other" }).Id);
        Assert.NotEqual(original.Id, Contract(table, "other").Id);
        Assert.NotEqual(original.Id, Contract(table, database: "other").Id);
        Assert.NotEqual(original.Id, MigrationContract.Create(SchemaTranslation.Translate(table),
            "localhost", 5432, "source", "server", "other").Id);
    }

    [Fact]
    public void FingerprintIsIndependentOfCultureDisplayNamesAndDatabaseLocalOids()
    {
        var table = Example(Field("amount", "numeric", (9 << 16) + 2 + 4));
        var expected = Contract(table);
        var column = table.Columns[1];
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-MA");
            var type = column.Type with { Oid = 42, DisplayName = "different" };
            Assert.Equal(expected, Contract(table with { Columns = [table.Columns[0], column with { Type = type }] }));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void UncertainMetadataCommitDirectsOperatorToResume()
    {
        var cause = new IOException();
        var error = new CheckpointCommitUnknownException("Completion", cause);
        Assert.Same(cause, error.InnerException);
        Assert.Contains("Completion commit outcome unknown", error.Message);
        Assert.Contains("resume", error.Message);
    }
}
