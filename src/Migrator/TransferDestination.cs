using System.Data;
using Microsoft.Data.SqlClient;

namespace Migrator;

internal static class TransferDestination
{
    public static async Task<int[]> ValidateAsync(SqlConnection connection, SchemaTranslation plan,
        IReadOnlyList<TransferColumn> columns, bool requireEmpty, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT s.name, t.name, c.name, TYPE_NAME(c.user_type_id), c.max_length, c.precision,
                   c.scale, c.is_nullable, ISNULL(k.key_ordinal, 0),
                   CASE WHEN c.is_identity = 1 OR c.is_computed = 1 OR c.is_hidden = 1
                       OR c.generated_always_type <> 0 OR c.encryption_type IS NOT NULL
                       OR c.user_type_id <> c.system_type_id OR c.is_column_set = 1
                       OR c.is_filestream = 1 OR t.temporal_type <> 0
                       OR EXISTS (SELECT 1 FROM sys.indexes x WHERE x.object_id = t.object_id
                                  AND (x.ignore_dup_key = 1 OR x.is_disabled = 1))
                       OR EXISTS (SELECT 1 FROM sys.triggers tr WHERE tr.parent_id = t.object_id AND tr.is_disabled = 0)
                       OR EXISTS (SELECT 1 FROM sys.security_predicates p WHERE p.target_object_id = t.object_id)
                       THEN 1 ELSE 0 END
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = t.object_id
            LEFT JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
            LEFT JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
                AND k.column_id = c.column_id
            WHERE s.name = @schema AND t.name = @table AND DB_ID() > 4
            ORDER BY c.column_id
            """, connection);
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = plan.Schema;
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = plan.TableName;

        var actual = new List<(string Name, ColumnShape Shape)>();
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (reader.GetString(0) != plan.Schema || reader.GetString(1) != plan.TableName)
                    throw new InvalidDataException("Destination schema and table names must match exactly.");
                if (reader.GetInt32(9) != 0)
                    throw new InvalidDataException($"Unsupported destination metadata at {reader.GetString(2)}. " +
                        "Check generated columns, indexes, triggers and security policies.");
                var shape = new ColumnShape(reader.GetString(3).ToUpperInvariant(), reader.GetInt16(4),
                    reader.GetByte(5), reader.GetByte(6), reader.GetBoolean(7), reader.GetByte(8));
                actual.Add((reader.GetString(2), shape));
            }
        }
        var mapping = Match(columns, actual);
        if (!requireEmpty) return mapping;
        await using var check = new SqlCommand($"SELECT TOP (1) 1 FROM {plan.QualifiedName}", connection);
        if (await check.ExecuteScalarAsync(token) is not null)
            throw new InvalidDataException($"{plan.QualifiedName} is not empty. Transfer will not append or overwrite.");
        return mapping;
    }

    public static int[] Match(IReadOnlyList<TransferColumn> expected, IReadOnlyList<(string Name, ColumnShape Shape)> actual)
    {
        if (actual.Count == 0)
            throw new InvalidDataException("Destination table missing, inaccessible or in a system database.");
        if (expected.Count != actual.Count)
            throw new InvalidDataException($"Expected {expected.Count} destination columns, found {actual.Count}.");

        var ordinals = actual.Select((c, i) => (c.Name, i)).ToDictionary(pair => pair.Name, pair => pair.i);
        var mapping = new int[expected.Count];
        for (int i = 0; i < expected.Count; i++)
        {
            var column = expected[i];
            if (!ordinals.TryGetValue(column.Name, out var index))
                throw new InvalidDataException($"Missing destination column {column.Name}.");
            if (actual[index].Shape != column.Shape)
                throw new InvalidDataException($"Incompatible column {column.Name}. Expected {column.Shape}, found {actual[index].Shape}.");
            mapping[i] = index;
        }
        return mapping;
    }
}
