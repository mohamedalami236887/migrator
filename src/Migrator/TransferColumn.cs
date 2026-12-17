using System.Data.SqlTypes;
using System.Globalization;
using System.Data.Common;

namespace Migrator;

// SQL Server catalog units: max_length is bytes (-1 for MAX), precision and scale are digits.
internal sealed record ColumnShape(string Type, int Length, int Precision, int Scale, bool Nullable, int KeyOrdinal);

internal sealed record TransferColumn(string Name, ColumnShape Shape, Type ClrType)
{
    internal static TransferColumn[] ForPlan(SchemaTranslation plan) =>
        plan.Columns.Select(c => From(c, plan.PrimaryKey.Single())).ToArray();

    internal object ReadSource(DbDataReader reader, int index, long rowNumber)
    {
        try
        {
            object value = reader.IsDBNull(index) ? DBNull.Value : Shape.Type switch
            {
                "DATE" => reader.GetFieldValue<int>(index),
                "DATETIME2" or "DATETIMEOFFSET" => reader.GetFieldValue<long>(index),
                _ => reader.GetValue(index)
            };
            return ConvertValue(value);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidCastException or OverflowException
            or ArgumentException or FormatException or SqlTypeException)
        {
            var reason = ex is InvalidDataException ? ex.Message :
                ClrType == typeof(DateTime) || ClrType == typeof(DateTimeOffset)
                ? "Expected a finite date/time in years 0001 through 9999."
                : $"Cannot represent value as {Shape.Type} ({ex.GetType().Name}).";
            throw new InvalidDataException($"Value conversion failed at source row {rowNumber}, " +
                $"column {Table.Quote(Name)}: {reason}", ex);
        }
    }

    public static TransferColumn From(SqlColumn column, string key)
    {
        // Only parse our own validated, canonical SQL type declarations, never provider display names.
        var parts = column.SqlType.Split('(', ',', ')');
        int Number(int index) => int.Parse(parts[index], CultureInfo.InvariantCulture);
        TransferColumn Define(Type clr, int length, int precision = 0, int scale = 0) =>
            new(column.Name, new(parts[0], length, precision, scale, column.Nullable, column.Name == key ? 1 : 0), clr);

        return parts[0] switch
        {
            "SMALLINT" => Define(typeof(short), 2, 5),
            "INT" => Define(typeof(int), 4, 10),
            "BIGINT" => Define(typeof(long), 8, 19),
            "BIT" => Define(typeof(bool), 1, 1),
            "UNIQUEIDENTIFIER" => Define(typeof(Guid), 16),
            "NVARCHAR" => Define(typeof(string), parts[1] == "MAX" ? -1 : 2 * Number(1)),
            "DATE" => Define(typeof(DateTime), 3, 10),
            "DATETIME2" => Define(typeof(DateTime), 8, 26, 6),
            "DATETIMEOFFSET" => Define(typeof(DateTimeOffset), 10, 33, 6),
            "DECIMAL" => Define(typeof(SqlDecimal),
                Number(1) switch { <= 9 => 5, <= 19 => 9, <= 28 => 13, _ => 17 }, Number(1), Number(2)),
            _ => throw new InvalidDataException($"Unsupported transfer type {column.SqlType}.")
        };
    }

    // Read raw PostgreSQL days/microseconds to distinguish infinity from valid .NET extrema.
    private static readonly DateTime Epoch = new(2000, 1, 1);

    public object ConvertValue(object value)
    {
        if (value is DBNull)
            return Shape.Nullable ? DBNull.Value : throw new InvalidDataException("Unexpected NULL.");

        switch (Shape.Type)
        {
            case "NVARCHAR":
                if (Shape.Length != -1 && ((string)value).Length > Shape.Length / 2)
                    throw new InvalidDataException($"Value exceeds {Shape.Length / 2} UTF-16 code units.");
                return value;
            case "DATE":
                return Epoch.AddDays((int)value);
            case "DATETIME2":
            case "DATETIMEOFFSET":
                var time = Epoch.AddTicks(checked((long)value * TimeSpan.TicksPerMicrosecond));
                if (Shape.Type == "DATETIME2") return time;
                return new DateTimeOffset(time, TimeSpan.Zero);
            case "DECIMAL":
                var text = (string)value;
                if (text is "NaN" or "Infinity" or "-Infinity")
                    throw new InvalidDataException("NUMERIC NaN and infinity cannot be stored in DECIMAL.");
                // PostgreSQL numeric output is fixed-point. Check before parsing so no scale is discarded.
                var digits = text.AsSpan().TrimStart('-');
                int point = digits.IndexOf('.');
                int fraction = point < 0 ? 0 : digits.Length - point - 1;
                var whole = point < 0 ? digits : digits[..point];
                if (fraction > Shape.Scale || whole.TrimStart('0').Length > Shape.Precision - Shape.Scale)
                    throw new InvalidDataException($"Value does not fit DECIMAL({Shape.Precision},{Shape.Scale}) exactly.");
                return SqlDecimal.Parse(text);
            default:
                return value;
        }
    }
}
