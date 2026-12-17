using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator;

internal sealed record MigrationContract(string Id, string Fingerprint)
{
    // Increment for changes to conversion, key ordering or null handling, even when DDL is unchanged.
    private const int ConversionVersion = 1;

    public static MigrationContract Create(SchemaTranslation plan, NpgsqlConnection origin, SqlConnection target, string destination) =>
        Create(plan, origin.Host!, origin.Port, origin.Database,
            new SqlConnectionStringBuilder(destination).DataSource, target.Database);

    public static MigrationContract Create(SchemaTranslation plan, string host, int port, string database,
        string targetServer, string targetDatabase)
    {
        if (!plan.Supported) throw new InvalidDataException("Cannot fingerprint an unsupported translation.");

        var id = Hash(writer =>
        {
            writer.Write("MIGRATOR:route:1");
            writer.Write(host);
            writer.Write(port);
            writer.Write(database);
            writer.Write(plan.SourceSchema);
            writer.Write(plan.TableName);
            writer.Write(targetServer);
            writer.Write(targetDatabase);
            writer.Write(plan.Schema);
            writer.Write(plan.TableName);
        });

        var fingerprint = Hash(writer =>
        {
            writer.Write(id);
            writer.Write(ConversionVersion);
            writer.Write(plan.Columns.Count);
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                var source = plan.SourceColumns[i];
                writer.Write(source.Name);
                writer.Write(source.Type.Schema);
                writer.Write(source.Type.Name);
                writer.Write(source.Type.Modifier);
                writer.Write(source.Nullable);
                writer.Write(source.KeyPosition ?? -1);
                var target = plan.Columns[i];
                writer.Write(target.Name);
                writer.Write(target.SqlType);
                writer.Write(target.Nullable);
            }
        });
        return new(id, fingerprint);
    }

    // BinaryWriter uses length-prefixed UTF-8 strings and fixed-width little-endian integers.
    private static string Hash(Action<BinaryWriter> write)
    {
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true)) write(writer);
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}

internal sealed record Checkpoint(int? LastKey, long Rows, long Batches, bool Completed)
{
    public static readonly Checkpoint Initial = new(null, 0, 0, false);

    public Checkpoint Advance(int key, int count)
    {
        if (Completed || count <= 0 || key <= LastKey)
            throw new InvalidDataException("Checkpoint must advance to a strictly greater key in an active migration.");
        return new(key, checked(Rows + count), checked(Batches + 1), false);
    }
}
