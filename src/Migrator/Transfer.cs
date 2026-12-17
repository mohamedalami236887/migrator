using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Migrator;

internal sealed class BatchCommitUnknownException(long batch, int rows, Exception cause)
    : Exception($"Batch {batch} ({rows} rows) commit outcome unknown ({cause.GetType().Name}). " +
        "The batch may have committed. Use resume to read the durable checkpoint.", cause);

internal sealed class Transfer
{
    public const int DefaultSize = 1000;
    public const int MaxSize = 100_000;
    public Checkpoint? Starting { get; private set; }
    public Checkpoint Current { get; private set; } = Checkpoint.Initial;
    public long CommittedRows => Current.Rows - (Starting?.Rows ?? 0);
    public long CommittedBatches => Current.Batches - (Starting?.Batches ?? 0);
    public string Stage { get; private set; } = "Transfer";
    public string? MigrationId { get; private set; }
    internal Action<Checkpoint>? BeforeAcknowledgement { get; init; }

    private readonly SchemaTranslation plan;
    private readonly TransferColumn[] columns;
    private readonly int size;

    public static bool TryParseSize(string value, out int size) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size) && size is >= 1 and <= MaxSize;

    public Transfer(SchemaTranslation plan, int size)
    {
        if (!plan.Supported) throw new InvalidDataException("Cannot transfer an unsupported table.");
        if (size is < 1 or > MaxSize) throw new ArgumentOutOfRangeException(nameof(size));
        this.plan = plan;
        this.size = size;
        columns = TransferColumn.ForPlan(plan);
    }

    // NUMERIC may have 38 digits, beyond System.Decimal. Request exact fixed-point text only for it.
    internal string Query => OrderedQuery(plan, columns, false);

    internal static string OrderedQuery(SchemaTranslation plan, TransferColumn[] columns, bool resume)
    {
        var fields = columns.Select(c => c.Shape.Type == "DECIMAL"
            ? $"{Table.Quote(c.Name)}::pg_catalog.text AS {Table.Quote(c.Name)}"
            : Table.Quote(c.Name));
        var key = Table.Quote(plan.PrimaryKey.Single());
        var filter = resume ? $" WHERE {key} > $1" : "";
        return $"SELECT {string.Join(", ", fields)} FROM {plan.SourceName}{filter} ORDER BY {key} ASC";
    }

    internal NpgsqlCommand Select(NpgsqlConnection origin, int? lastKey)
    {
        var command = new NpgsqlCommand(OrderedQuery(plan, columns, lastKey.HasValue), origin);
        if (lastKey is int key) command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Integer, key);
        return command;
    }

    internal DataTable CreateBatch()
    {
        var batch = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var column in columns)
        {
            var field = batch.Columns.Add(column.Name, column.ClrType);
            if (column.ClrType == typeof(DateTime)) field.DateTimeMode = DataSetDateTime.Unspecified;
        }
        return batch;
    }

    internal async Task<int> ReadBatchAsync(DbDataReader reader, DataTable batch, CancellationToken token)
    {
        batch.Clear();
        while (batch.Rows.Count < size && await reader.ReadAsync(token))
        {
            token.ThrowIfCancellationRequested();
            var row = batch.NewRow();
            for (int i = 0; i < columns.Length; i++)
                row[i] = columns[i].ReadSource(reader, i, Current.Rows + batch.Rows.Count + 1);
            batch.Rows.Add(row);
        }
        return batch.Rows.Count;
    }

    public async Task RunAsync(string source, string destination, CancellationToken token,
        bool resume = false, Action<string, Checkpoint>? started = null)
    {
        Starting = null;
        Current = Checkpoint.Initial;
        MigrationId = null;
        Stage = "Destination connection";
        Databases.ValidateDestination(destination);
        await using var target = new SqlConnection(destination);
        await target.OpenAsync(token);
        Stage = "PostgreSQL connection";
        await using var origin = new NpgsqlConnection(source);
        await origin.OpenAsync(token);
        var contract = MigrationContract.Create(plan, origin, target, destination);
        MigrationId = contract.Id;
        var store = new CheckpointStore(target, plan, contract);

        Stage = "Checkpoint lookup";
        var boundary = resume ? await store.LoadAsync(token) : Checkpoint.Initial;
        Stage = "Destination validation";
        var mapping = await TransferDestination.ValidateAsync(target, plan, columns, !resume, token);
        if (!resume)
        {
            Stage = "Checkpoint initialization";
            await store.InitializeAsync(token);
        }

        Starting = Current = boundary;
        started?.Invoke(contract.Id, boundary);
        if (boundary.Completed) return;

        Stage = "PostgreSQL source read";
        await using var select = Select(origin, boundary.LastKey);
        await using var reader = await select.ExecuteReaderAsync(token);
        using var batch = CreateBatch();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Stage = "PostgreSQL source read";
            if (await ReadBatchAsync(reader, batch, token) == 0) break;
            int key = (int)batch.Rows[^1][plan.PrimaryKey.Single()];
            var next = Current.Advance(key, batch.Rows.Count);
            await CommitAsync(target, store, next, mapping, batch, token);
        }

        // EOF is not a durable state. A crash here resumes after the last key and reaches EOF again.
        await CommitAsync(target, store, Current with { Completed = true }, mapping, null, token);
    }

    private async Task CommitAsync(SqlConnection target, CheckpointStore store, Checkpoint next,
        int[] mapping, DataTable? batch, CancellationToken token)
    {
        Stage = "SQL Server transaction start";
        token.ThrowIfCancellationRequested();
        await using var transaction = (SqlTransaction)await target.BeginTransactionAsync(token);
        if (batch is not null)
        {
            Stage = $"Bulk copy of batch {next.Batches}";
            using var copy = new SqlBulkCopy(target, SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.CheckConstraints, transaction)
            {
                DestinationTableName = plan.QualifiedName,
                BatchSize = batch.Rows.Count
            };
            for (int i = 0; i < mapping.Length; i++) copy.ColumnMappings.Add(i, mapping[i]);
            await copy.WriteToServerAsync(batch, token);
        }

        // Any error before commit disposes the uncommitted transaction, including its bulk copy.
        Stage = next.Completed ? "Checkpoint completion" : $"Checkpoint update for batch {next.Batches}";
        await store.SaveAsync(transaction, Current, next, token);
        token.ThrowIfCancellationRequested();
        Stage = "SQL Server commit";
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
            // Tests can simulate loss of the acknowledgement after the real database commit.
            BeforeAcknowledgement?.Invoke(next);
        }
        catch (Exception ex)
        {
            if (batch is null) throw new CheckpointCommitUnknownException("Completion", ex);
            throw new BatchCommitUnknownException(next.Batches, batch.Rows.Count, ex);
        }
        Current = next;
    }
}
