using System.Data.Common;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator;

internal static class Databases
{
    internal static void ValidateDestination(string destination)
    {
        var settings = new SqlConnectionStringBuilder(destination);
        if (string.IsNullOrWhiteSpace(settings.InitialCatalog) || settings.AttachDBFilename.Length > 0)
            throw new ArgumentException("Specify an existing destination Database without AttachDbFilename.", nameof(destination));
    }

    public static Task CheckPostgresAsync(string source, CancellationToken token) =>
        CheckAsync(new NpgsqlConnection(source), token);

    public static Task CheckSqlServerAsync(string destination, CancellationToken token) =>
        CheckAsync(new SqlConnection(destination), token);

    private static async Task CheckAsync(DbConnection connection, CancellationToken token)
    {
        await using var owned = connection;
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(token);
    }

    public static async Task<IReadOnlyList<Table>> DiscoverAsync(
        string source, string? schema, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(source);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(Catalog.Query, connection);
        command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)schema ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await Catalog.ReadAsync(reader, token);
    }
}
