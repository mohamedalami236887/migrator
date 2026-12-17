using System.Data;
using Microsoft.Data.SqlClient;

namespace Migrator;

internal sealed class SchemaCommitUnknownException(SchemaTranslation plan, Exception cause)
    : Exception($"CREATE TABLE commit outcome unknown for {plan.QualifiedName} " +
        $"({cause.GetType().Name}). The table may exist. Check the destination table and its definition before retrying.", cause);

internal static class SchemaCreation
{
    public static async Task ApplyAsync(string destination, SchemaTranslation plan, CancellationToken token)
    {
        if (plan.Ddl is null)
            throw new InvalidOperationException("Cannot apply an unsupported schema.");

        Databases.ValidateDestination(destination);
        await using var connection = new SqlConnection(destination);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        // Disposing an uncommitted transaction rolls it back. CREATE itself also rejects racing creators.
        await using var guard = new SqlCommand("""
            IF DB_ID() <= 4 THROW 50001, 'Refusing to create a table in a system database.', 1;
            IF SCHEMA_ID(@schema) IS NULL THROW 50002, 'Destination schema is missing or inaccessible.', 1;
            IF EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(@schema) AND name = @table)
                THROW 50003, 'A destination object already exists. No changes made.', 1;
            """, connection, transaction);
        guard.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = plan.Schema;
        guard.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = plan.TableName;
        await guard.ExecuteNonQueryAsync(token);

        await using var create = new SqlCommand(plan.Ddl, connection, transaction);
        await create.ExecuteNonQueryAsync(token);
        token.ThrowIfCancellationRequested();
        // Once commit starts, cancellation cannot safely imply rollback.
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // SQL Server may have committed before the acknowledgement was lost.
            throw new SchemaCommitUnknownException(plan, ex);
        }
    }
}

