namespace EventDrive.Worker.Host.Persistence;

using DTOs;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// COPY is the fastest way to get rows into Postgres, but it cannot skip conflicts: one existing item_id fails the
/// whole COPY. So it loads into a temp staging table, and a normal INSERT ... ON CONFLICT DO NOTHING moves the rows
/// across. That final insert costs the same as the unnest version; COPY only speeds up getting the data to the server,
/// which starts to matter for very large batches (tens of thousands of rows or more) or large rows.
/// </summary>
public sealed class PostgresCopyItemsPersistenceStrategy : IItemsPersistenceStrategy
{
        private const string CreateStagingTableSql = """
        CREATE TEMP TABLE items_staging
        (
            item_id   varchar(450) NOT NULL,
            item_name text         NOT NULL
        ) ON COMMIT DROP;
        """;

    private const string CopySql = "COPY items_staging (item_id, item_name) FROM STDIN (FORMAT BINARY)";

    private const string InsertFromStagingSql = """
        INSERT INTO items (item_id, item_name)
        SELECT item_id, item_name FROM items_staging
        ON CONFLICT (item_id) DO NOTHING;
        """;

    private const int TimeoutSeconds = 20;

    private readonly NpgsqlDataSource _dataSource;

    public PostgresCopyItemsPersistenceStrategy(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<int> InsertIgnoringExistingAsync(IReadOnlyCollection<MyDto> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
            return 0;

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, transaction, CreateStagingTableSql, cancellationToken);
        await CopyToStagingAsync(connection, items, cancellationToken);

        var inserted = await ExecuteAsync(connection, transaction, InsertFromStagingSql, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return inserted;
    }

    private static async Task CopyToStagingAsync(NpgsqlConnection connection, IEnumerable<MyDto> items, CancellationToken cancellationToken)
    {
        // The importer joins the connection's open transaction by itself; there is no transaction argument.
        await using var importer = await connection.BeginBinaryImportAsync(CopySql, cancellationToken);

        importer.Timeout = TimeSpan.FromSeconds(TimeoutSeconds);

        foreach (var item in items)
        {
            // Binary COPY sends values in the column's own wire format, so each value is written with an explicit type
            // matching the staging table, and in the same order as the column list in CopySql.
            await importer.StartRowAsync(cancellationToken);
            await importer.WriteAsync(item.Id, NpgsqlDbType.Varchar, cancellationToken);
            await importer.WriteAsync(item.Name, NpgsqlDbType.Text, cancellationToken);
        }

        // Without CompleteAsync, disposing the importer cancels the COPY and nothing is written.
        await importer.CompleteAsync(cancellationToken);
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = TimeoutSeconds };

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}