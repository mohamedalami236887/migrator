using System.Data;
using Microsoft.Data.SqlClient;

namespace Migrator;

internal sealed class CheckpointStore(SqlConnection connection, SchemaTranslation plan, MigrationContract contract)
{
    private const int Version = 1;
    private const string Definition = """
        CREATE TABLE [migrator_meta].[schema_version] (
            singleton bit NOT NULL PRIMARY KEY CHECK (singleton = 1),
            version_number int NOT NULL
        );
        INSERT INTO [migrator_meta].[schema_version] VALUES (1, @version);
        CREATE TABLE [migrator_meta].[checkpoints] (
            migration_id char(64) NOT NULL PRIMARY KEY,
            source_schema nvarchar(128) NOT NULL,
            source_table nvarchar(128) NOT NULL,
            destination_schema nvarchar(128) NOT NULL,
            destination_table nvarchar(128) NOT NULL,
            destination_object_id int NOT NULL,
            fingerprint char(64) NOT NULL,
            last_key int NULL,
            committed_rows bigint NOT NULL,
            committed_batches bigint NOT NULL,
            [state] varchar(9) NOT NULL CHECK ([state] IN ('active', 'completed')),
            updated_utc datetime2(7) NOT NULL,
            UNIQUE (destination_schema, destination_table),
            CHECK ((last_key IS NULL AND committed_rows = 0 AND committed_batches = 0)
                OR (last_key IS NOT NULL AND committed_batches > 0 AND committed_rows >= committed_batches))
        );
        """;

    public async Task InitializeAsync(CancellationToken token)
    {
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await CheckVersionAsync(tx, token);
        await using var insert = new SqlCommand("""
            IF EXISTS (SELECT 1 FROM [migrator_meta].[checkpoints]
                WHERE migration_id = @id OR (destination_schema = @schema AND destination_table = @table))
                THROW 50101, 'Checkpoint already exists for this destination. Use resume.', 1;
            INSERT INTO [migrator_meta].[checkpoints]
                (migration_id, source_schema, source_table, destination_schema, destination_table,
                 destination_object_id, fingerprint, last_key, committed_rows, committed_batches, [state], updated_utc)
            VALUES (@id, @sourceSchema, @table, @schema, @table, OBJECT_ID(@qualified, 'U'),
                    @fingerprint, NULL, 0, 0, 'active', SYSUTCDATETIME());
            IF @@ROWCOUNT <> 1 THROW 50101, 'Checkpoint registration failed.', 1;
            """, connection, tx);
        BindIdentity(insert);
        insert.Parameters.Add("@sourceSchema", SqlDbType.NVarChar, 128).Value = plan.SourceSchema;
        insert.Parameters.Add("@fingerprint", SqlDbType.Char, 64).Value = contract.Fingerprint;
        try
        {
            await insert.ExecuteNonQueryAsync(token);
        }
        catch (SqlException ex) when (ex.Number is 50101 or 2601 or 2627)
        {
            throw new InvalidDataException("Checkpoint already exists for this destination. Use resume.", ex);
        }
        token.ThrowIfCancellationRequested();
        try
        {
            await tx.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            throw new CheckpointCommitUnknownException("Initialization", ex);
        }
    }

    // Only initialization supplies a transaction and may install the schema.
    private async Task CheckVersionAsync(SqlTransaction? initialization, CancellationToken token)
    {
        await using var inspect = new SqlCommand("""
            SELECT SCHEMA_ID(N'migrator_meta'), OBJECT_ID(N'migrator_meta.schema_version', 'U'),
                   OBJECT_ID(N'migrator_meta.checkpoints', 'U'), CAST(delayed_durability AS int)
            FROM sys.databases WHERE database_id = DB_ID()
            """, connection, initialization);
        bool absent;
        await using (var reader = await inspect.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token) || reader.IsDBNull(3) || reader.GetInt32(3) == 2)
                throw new InvalidDataException("Cannot guarantee durable checkpoints. Check SQL Server forced delayed durability.");
            absent = reader.IsDBNull(0);
            if (!absent && (reader.IsDBNull(1) || reader.IsDBNull(2)))
                throw new InvalidDataException("Incomplete or inaccessible migrator_meta definition. No changes made.");
        }
        if (absent)
        {
            if (initialization is null)
                throw new InvalidDataException("Missing or inaccessible migrator_meta schema. Resume cannot initialize it.");
            await using var schema = new SqlCommand("CREATE SCHEMA [migrator_meta]", connection, initialization);
            await schema.ExecuteNonQueryAsync(token);
            await using var create = new SqlCommand(Definition, connection, initialization);
            create.Parameters.Add("@version", SqlDbType.Int).Value = Version;
            await create.ExecuteNonQueryAsync(token);
            return;
        }

        await using var version = new SqlCommand(
            "SELECT version_number FROM [migrator_meta].[schema_version]", connection, initialization);
        await using var versions = await version.ExecuteReaderAsync(token);
        if (!await versions.ReadAsync(token) || versions.GetValue(0) is not int current ||
            current != Version || await versions.ReadAsync(token))
            throw new InvalidDataException($"Unsupported migrator_meta version. Expected exactly one version {Version} record.");
    }

    public async Task<Checkpoint> LoadAsync(CancellationToken token)
    {
        await CheckVersionAsync(null, token);
        await using var read = new SqlCommand("""
            SELECT migration_id, fingerprint, last_key, committed_rows, committed_batches, [state],
                   destination_object_id, OBJECT_ID(@qualified, 'U'), source_schema, source_table
            FROM [migrator_meta].[checkpoints] WITH (READCOMMITTEDLOCK)
            WHERE destination_schema = @schema AND destination_table = @table
            """, connection);
        BindIdentity(read);
        await using var reader = await read.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidDataException("Missing checkpoint for this destination. Resume never creates one.");
        if (reader.GetString(0) != contract.Id || reader.GetString(8) != plan.SourceSchema ||
            reader.GetString(9) != plan.TableName || reader.IsDBNull(7) || reader.GetInt32(6) != reader.GetInt32(7))
            throw new InvalidDataException("Migration identity mismatch. Check the source, destination and original table.");
        if (reader.GetString(1) != contract.Fingerprint)
            throw new InvalidDataException("Fingerprint mismatch. Source schema or conversion contract changed.");
        var completed = reader.GetString(5) switch
        {
            "active" => false,
            "completed" => true,
            _ => throw new InvalidDataException("Invalid checkpoint state.")
        };
        var checkpoint = new Checkpoint(reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.GetInt64(3), reader.GetInt64(4), completed);
        if (checkpoint.Rows < 0 || checkpoint.Batches < 0 || checkpoint.Batches > checkpoint.Rows ||
            (checkpoint.Rows == 0) != (checkpoint.LastKey is null) ||
            (checkpoint.Batches == 0) != (checkpoint.Rows == 0) || await reader.ReadAsync(token))
            throw new InvalidDataException("Invalid or ambiguous checkpoint boundary.");
        return checkpoint;
    }

    // The caller owns this transaction. A stale or missing boundary must abort the bulk insert too.
    public async Task SaveAsync(SqlTransaction tx, Checkpoint previous, Checkpoint next, CancellationToken token)
    {
        await using var update = new SqlCommand("""
            UPDATE [migrator_meta].[checkpoints]
               SET last_key = @nextKey, committed_rows = @rows, committed_batches = @batches,
                   [state] = @state, updated_utc = SYSUTCDATETIME()
             WHERE migration_id = @id AND fingerprint = @fingerprint AND [state] = 'active'
               AND destination_schema = @schema AND destination_table = @table
               AND destination_object_id = OBJECT_ID(@qualified, 'U')
               AND committed_rows = @oldRows AND committed_batches = @oldBatches
               AND (last_key = @oldKey OR (last_key IS NULL AND @oldKey IS NULL));
            IF @@ROWCOUNT <> 1 THROW 50102, 'Missing or changed checkpoint.', 1;
            """, connection, tx);
        BindIdentity(update);
        update.Parameters.Add("@fingerprint", SqlDbType.Char, 64).Value = contract.Fingerprint;
        update.Parameters.Add("@oldKey", SqlDbType.Int).Value = (object?)previous.LastKey ?? DBNull.Value;
        update.Parameters.Add("@nextKey", SqlDbType.Int).Value = (object?)next.LastKey ?? DBNull.Value;
        update.Parameters.Add("@oldRows", SqlDbType.BigInt).Value = previous.Rows;
        update.Parameters.Add("@oldBatches", SqlDbType.BigInt).Value = previous.Batches;
        update.Parameters.Add("@rows", SqlDbType.BigInt).Value = next.Rows;
        update.Parameters.Add("@batches", SqlDbType.BigInt).Value = next.Batches;
        update.Parameters.Add("@state", SqlDbType.VarChar, 9).Value = next.Completed ? "completed" : "active";
        await update.ExecuteNonQueryAsync(token);
    }

    private void BindIdentity(SqlCommand command)
    {
        command.Parameters.Add("@id", SqlDbType.Char, 64).Value = contract.Id;
        command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = plan.Schema;
        command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = plan.TableName;
        command.Parameters.Add("@qualified", SqlDbType.NVarChar, 517).Value = plan.QualifiedName;
    }
}

internal sealed class CheckpointCommitUnknownException(string phase, Exception cause)
    : Exception($"{phase} commit outcome unknown. Use resume to read the durable checkpoint.", cause);
