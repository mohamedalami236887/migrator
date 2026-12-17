using System.Data.Common;

namespace Migrator;

public sealed record PostgresType(uint Oid, string Schema, string Name, int Modifier, string DisplayName);

public sealed record Column(string Name, PostgresType Type, bool Nullable, int? KeyPosition,
    string UnsupportedFeatures = "");

public sealed record Table(string Schema, string Name, IReadOnlyList<Column> Columns,
    bool IsPartitioned, bool IsPartition, bool HasSchemaUsage, bool HasTableSelect,
    string UnsupportedFeatures = "")
{
    public bool CanRead => HasSchemaUsage && HasTableSelect;

    public string RelationKind => (IsPartitioned, IsPartition) switch
    {
        (true, true) => "partitioned child",
        (true, false) => "partitioned parent",
        (false, true) => "partition child",
        _ => "ordinary"
    };

    public static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    public string QualifiedName => $"{Quote(Schema)}.{Quote(Name)}";

    public string KeyDiagnostic()
    {
        var keys = Columns.Where(c => c.KeyPosition.HasValue).ToArray();
        return keys switch
        {
            [] => "Unsupported: no primary key.",
            [{ Type: { Schema: "pg_catalog", Name: "int4" } }] => "Single integer primary key.",
            [var key] => $"Unsupported: primary key type {key.Type.DisplayName}. Expected integer.",
            _ => "Unsupported: composite primary key."
        };
    }
}

public static class Catalog
{
    // LEFT JOIN preserves zero-column tables. Key order can differ from column order.
    internal const string Query = """
        SELECT n.nspname::text, t.relname::text, a.attname::text,
               pg_catalog.format_type(a.atttypid, a.atttypmod),
               NOT (a.attnotnull OR ty.typnotnull),
               pg_catalog.array_position(pk.conkey, a.attnum),
               ty.oid, tn.nspname::text, ty.typname::text, a.atttypmod,
               t.relkind = 'p', t.relispartition,
               pg_catalog.has_schema_privilege(n.oid, 'USAGE'),
               pg_catalog.has_table_privilege(t.oid, 'SELECT'),
               pg_catalog.concat_ws(', ',
                   CASE WHEN t.relrowsecurity THEN 'row-level security' END,
                   CASE WHEN t.relpersistence <> 'p' THEN 'non-permanent table' END,
                   CASE WHEN t.relhasrules THEN 'rules' END,
                   CASE WHEN pk.condeferrable THEN 'deferrable primary key' END,
                   CASE WHEN EXISTS (SELECT FROM pg_catalog.pg_inherits i
                       WHERE i.inhrelid = t.oid OR i.inhparent = t.oid) THEN 'inheritance or partitioning' END,
                   CASE WHEN EXISTS (SELECT FROM pg_catalog.pg_constraint c
                       WHERE c.conrelid = t.oid AND c.contype NOT IN ('p','n'))
                       THEN 'additional constraints (check, unique, foreign key or exclusion)' END,
                   CASE WHEN EXISTS (SELECT FROM pg_catalog.pg_index x
                       WHERE x.indrelid = t.oid AND (NOT x.indisprimary OR x.indnatts <> x.indnkeyatts))
                       THEN 'secondary index or included columns' END,
                   CASE WHEN EXISTS (SELECT FROM pg_catalog.pg_trigger g
                       WHERE g.tgrelid = t.oid AND NOT g.tgisinternal) THEN 'user triggers' END),
               pg_catalog.concat_ws(', ',
                   CASE WHEN a.attidentity <> '' THEN 'identity'
                        WHEN a.attgenerated <> '' THEN 'generated expression'
                        WHEN a.atthasdef THEN 'default expression' END,
                   CASE WHEN a.attcollation <> ty.typcollation THEN 'custom collation' END)
        FROM pg_catalog.pg_class AS t
        JOIN pg_catalog.pg_namespace AS n ON n.oid = t.relnamespace
        LEFT JOIN pg_catalog.pg_attribute AS a
          ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
        LEFT JOIN pg_catalog.pg_type AS ty ON ty.oid = a.atttypid
        LEFT JOIN pg_catalog.pg_namespace AS tn ON tn.oid = ty.typnamespace
        LEFT JOIN pg_catalog.pg_constraint AS pk
          ON pk.conrelid = t.oid AND pk.contype = 'p'
        WHERE t.relkind IN ('r', 'p')
          AND n.nspname !~ '^pg_' AND n.nspname NOT IN ('information_schema', 'migrator_meta')
          AND ($1::text IS NULL OR n.nspname::text = $1)
        ORDER BY n.nspname, t.relname, a.attnum
        """;

    public static async Task<IReadOnlyList<Table>> ReadAsync(DbDataReader reader, CancellationToken token)
    {
        var tables = new List<Table>();
        List<Column>? columns = null;
        while (await reader.ReadAsync(token))
        {
            var schema = reader.GetString(0);
            var name = reader.GetString(1);
            if (columns is null || tables[^1].Schema != schema || tables[^1].Name != name)
            {
                columns = [];
                tables.Add(new Table(schema, name, columns, reader.GetBoolean(10), reader.GetBoolean(11),
                    reader.GetBoolean(12), reader.GetBoolean(13), reader.GetString(14)));
            }

            if (!reader.IsDBNull(2))
            {
                var type = new PostgresType(reader.GetFieldValue<uint>(6), reader.GetString(7),
                    reader.GetString(8), reader.GetInt32(9), reader.GetString(3));
                columns.Add(new Column(reader.GetString(2), type, reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.GetString(15)));
            }
        }
        return tables;
    }
}
