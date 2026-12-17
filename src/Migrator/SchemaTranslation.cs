namespace Migrator;

internal sealed record SqlColumn(string Name, string SqlType, bool Nullable);
internal sealed record FidelityWarning(string ColumnName, string Message);

internal sealed class SchemaTranslation
{
    public string Schema { get; }
    public string SourceName { get; }
    public string SourceSchema { get; }
    public IReadOnlyList<Column> SourceColumns { get; }
    public string TableName { get; }
    public string QualifiedName => $"{Quote(Schema)}.{Quote(TableName)}";
    public IReadOnlyList<SqlColumn> Columns { get; }
    public IReadOnlyList<string> PrimaryKey { get; }
    public IReadOnlyList<string> Errors { get; }
    public IReadOnlyList<FidelityWarning> Warnings { get; }
    public bool Supported => Ddl is not null;
    public string? Ddl { get; }

    public static SchemaTranslation Translate(Table source, string schema = "dbo") => new(source, schema);

    private SchemaTranslation(Table source, string schema)
    {
        Schema = schema;
        SourceName = source.QualifiedName;
        SourceSchema = source.Schema;
        SourceColumns = source.Columns.ToArray();
        TableName = source.Name;
        var errors = new List<string>();
        var warnings = new List<FidelityWarning>();
        var columns = new List<SqlColumn>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!ValidName(schema) || schema.Equals("migrator_meta", StringComparison.OrdinalIgnoreCase)
            || schema.Equals("sys", StringComparison.OrdinalIgnoreCase)
            || schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase))
            errors.Add("Invalid or reserved destination schema.");
        if (!ValidName(source.Name) || source.Name.StartsWith('#'))
            errors.Add("Invalid or temporary destination table name.");
        if (!source.CanRead)
            errors.Add("Source requires schema USAGE and table SELECT.");
        if (source.IsPartitioned || source.IsPartition)
            errors.Add($"Unsupported partition structure ({source.RelationKind}).");
        if (source.UnsupportedFeatures.Length > 0)
            errors.Add($"Unsupported table features: {source.UnsupportedFeatures}.");
        if (source.Columns.Count is < 1 or > 1024)
            errors.Add("SQL Server tables require 1 to 1024 columns.");

        var keys = source.Columns.Where(c => c.KeyPosition.HasValue).OrderBy(c => c.KeyPosition).ToArray();
        PrimaryKey = keys.Select(c => c.Name).ToArray();
        if (keys is not [{ Type: { Schema: "pg_catalog", Name: "int4" } }])
            errors.Add(source.KeyDiagnostic());
        else if (keys[0].Nullable || keys[0].KeyPosition != 1)
            errors.Add("Primary key metadata must describe a non-null column at key position 1.");

        // Minimum row size includes the row header, column count and null bitmap.
        int rowBytes = 6 + (source.Columns.Count + 7) / 8;
        int bits = 0, variable = 0;
        foreach (var column in source.Columns)
        {
            if (!ValidName(column.Name) || !names.Add(column.Name))
                errors.Add($"Invalid or duplicate destination column {Table.Quote(column.Name)}.");
            if (column.UnsupportedFeatures.Length > 0)
                errors.Add($"{Table.Quote(column.Name)}: unsupported {column.UnsupportedFeatures}.");

            var (sql, bytes, error) = Map(column.Type, message => warnings.Add(new(column.Name, message)));
            if (error is not null)
            {
                errors.Add($"{Table.Quote(column.Name)} ({column.Type.DisplayName}): {error}");
                continue;
            }
            columns.Add(new SqlColumn(column.Name, sql, column.Nullable));
            if (sql == "BIT") bits++;
            else if (bytes == 0) variable++;
            else rowBytes += bytes;
        }
        rowBytes += (bits + 7) / 8 + (variable > 0 ? 2 + 2 * variable : 0);
        if (rowBytes > 8060)
            errors.Add("Minimum row size exceeds SQL Server's 8060-byte limit.");

        Columns = columns.AsReadOnly();
        Errors = errors.AsReadOnly();
        Warnings = warnings.AsReadOnly();
        if (errors.Count != 0) return;

        var definitions = columns.Select(c =>
            $"    {Quote(c.Name)} {c.SqlType} {(c.Nullable ? "NULL" : "NOT NULL")}")
            .Append($"    PRIMARY KEY ({Quote(PrimaryKey[0])})");
        Ddl = $"CREATE TABLE {QualifiedName} (\n{string.Join(",\n", definitions)}\n);";
    }

    private static bool ValidName(string name) =>
        name.Length is >= 1 and <= 128 && !char.IsWhiteSpace(name[^1]) && !name.Any(char.IsControl);

    internal static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static (string Sql, int Bytes, string? Error) Map(PostgresType type, Action<string> warn)
    {
        if (type.Schema != "pg_catalog")
            return ("", 0, $"Unsupported type {type.Schema}.{type.Name} (including domains).");

        int modifier = type.Modifier;
        switch (type.Name)
        {
            case "int2" when modifier == -1: return ("SMALLINT", 2, null);
            case "int4" when modifier == -1: return ("INT", 4, null);
            case "int8" when modifier == -1: return ("BIGINT", 8, null);
            case "bool" when modifier == -1: return ("BIT", 0, null);
            case "uuid" when modifier == -1: return ("UNIQUEIDENTIFIER", 16, null);
            case "text" when modifier == -1: return ("NVARCHAR(MAX)", 0, null);
            case "varchar":
                // PostgreSQL includes the four-byte varlena header in atttypmod.
                if (modifier is < 5 or > 10_485_764)
                    return ("", 0, "Require an explicit valid VARCHAR(n) length.");
                int length = modifier - 4;
                if (length > 4000)
                {
                    warn($"NVARCHAR(MAX) does not enforce the original VARCHAR({length}) length.");
                    return ("NVARCHAR(MAX)", 0, null);
                }
                warn($"VARCHAR({length}) counts characters, NVARCHAR({length}) counts UTF-16 units. Supplementary characters may require two units.");
                return ($"NVARCHAR({length})", 0, null);
            case "date" when modifier == -1:
            case "timestamp" when modifier is >= -1 and <= 6:
            case "timestamptz" when modifier is >= -1 and <= 6:
                warn("SQL Server requires finite dates in years 0001 through 9999. Values are not scanned.");
                if (type.Name == "date") return ("DATE", 3, null);
                if (modifier is >= 0 and < 6)
                    warn("Timestamp precision is widened to six fractional digits.");
                if (type.Name == "timestamp")
                {
                    warn("TIMESTAMP has no time zone. Preserve wall-clock time without UTC conversion.");
                    return ("DATETIME2(6)", 8, null);
                }
                warn("TIMESTAMPTZ stores an instant. Transfer uses UTC (+00:00). Original offsets are unavailable.");
                return ("DATETIMEOFFSET(6)", 10, null);
            case "numeric":
                if (modifier < 4)
                    return ("", 0, "NUMERIC requires explicit precision and scale.");
                int packed = modifier - 4;
                int precision = packed >> 16;
                // The low 11 bits encode a signed scale, including negative scales.
                int scale = ((packed & 0x7ff) ^ 0x400) - 0x400;
                if ((packed & 0xf800) != 0 || precision is < 1 or > 38 || scale < 0 || scale > precision)
                    return ("", 0, $"NUMERIC({precision},{scale}) requires 1 <= precision <= 38 and 0 <= scale <= precision.");
                warn("DECIMAL cannot store PostgreSQL NUMERIC NaN. Values are not scanned.");
                int size = precision switch { <= 9 => 5, <= 19 => 9, <= 28 => 13, _ => 17 };
                return ($"DECIMAL({precision},{scale})", size, null);
            default:
                return ("", 0, $"Unsupported PostgreSQL type or modifier: {type.Name} ({modifier}).");
        }
    }
}
