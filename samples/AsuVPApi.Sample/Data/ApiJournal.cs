using Npgsql;

namespace AsuVPApi.Sample.Data;

internal sealed class ApiJournal(IConfiguration configuration, ILogger<ApiJournal> logger) : IDisposable
{
    private readonly NpgsqlDataSource? dataSource =
        configuration.GetConnectionString("Postgres") is { Length: > 0 } connectionString
            ? NpgsqlDataSource.Create(connectionString)
            : null;

    public async Task WriteAsync(DateTimeOffset startedAt, long durationMs, string method,
        string? route = null, int? statusCode = null, string? requestId = null)
    {
        if (dataSource is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var command = dataSource.CreateCommand("""
                INSERT INTO api_journal.events (started_at, duration_ms, method, route, status_code, request_id)
                VALUES ($1, $2, $3, $4, $5, $6)
                """);
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = startedAt });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = durationMs });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = method });
            command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)route ?? DBNull.Value);
            command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Integer, (object?)statusCode ?? DBNull.Value);
            command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)requestId ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is NpgsqlException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not write API journal entry for request {RequestId}", requestId);
        }
    }

    public void Dispose() => dataSource?.Dispose();
}
