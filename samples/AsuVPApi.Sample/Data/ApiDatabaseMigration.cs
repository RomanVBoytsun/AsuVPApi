using Microsoft.EntityFrameworkCore;

namespace AsuVPApi.Sample.Data;

internal static class ApiDatabaseMigration
{
    internal const string VerifyJournalSql = """
        DO $verify$
        BEGIN
            IF NOT EXISTS (
                SELECT FROM pg_catalog.pg_class i
                JOIN pg_catalog.pg_index ix ON ix.indexrelid = i.oid
                WHERE i.relname = 'api_journal_events_lookup'
                  AND ix.indrelid = to_regclass('api_journal.events') AND ix.indisvalid
            ) OR EXISTS (
                SELECT * FROM (VALUES
                    ('id', 'bigint', 'NO', 'YES'),
                    ('started_at', 'timestamp with time zone', 'NO', 'NO'),
                    ('duration_ms', 'bigint', 'NO', 'NO'),
                    ('method', 'text', 'NO', 'NO'),
                    ('route', 'text', 'YES', 'NO'),
                    ('status_code', 'integer', 'YES', 'NO'),
                    ('request_id', 'text', 'YES', 'NO')
                ) AS expected(column_name, data_type, is_nullable, is_identity)
                EXCEPT
                SELECT column_name::text, data_type::text, is_nullable::text, is_identity::text
                FROM information_schema.columns
                WHERE table_schema = 'api_journal' AND table_name = 'events'
            ) THEN
                RAISE EXCEPTION 'api_journal.events does not match the migration';
            END IF;
        END
        $verify$;
        """;

    internal static async Task ApplyAsync(string connectionString)
    {
        var options = new DbContextOptionsBuilder<TelemetryDbContext>().UseNpgsql(connectionString).Options;
        await using var database = new TelemetryDbContext(options);
        var pending = (await database.Database.GetPendingMigrationsAsync()).ToArray();
        await database.Database.MigrateAsync();
        await database.Database.ExecuteSqlRawAsync(VerifyJournalSql);
        Console.WriteLine(pending.Length == 0
            ? "PostgreSQL schema verified; no pending migrations."
            : $"PostgreSQL schema verified. Applied migrations: {string.Join(", ", pending)}");
    }
}
