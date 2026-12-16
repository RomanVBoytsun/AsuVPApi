using AsuVPApi.Sample.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AsuVPApi.Sample.Migrations;

[DbContext(typeof(TelemetryDbContext))]
[Migration("20261214130000_AddApiJournal")]
public sealed class AddApiJournal : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var stream = typeof(AddApiJournal).Assembly.GetManifestResourceStream("Migrations.ApiJournal.sql")
            ?? throw new InvalidOperationException("The API journal migration script is missing.");
        using var reader = new StreamReader(stream);
        migrationBuilder.Sql(reader.ReadToEnd());
        migrationBuilder.Sql(ApiDatabaseMigration.VerifyJournalSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Rolling back this migration would delete the API journal.");
}
