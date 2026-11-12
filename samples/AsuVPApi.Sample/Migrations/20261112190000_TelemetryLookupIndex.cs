using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using AsuVPApi.Sample.Data;

#nullable disable

namespace AsuVPApi.Sample.Migrations;

[DbContext(typeof(TelemetryDbContext))]
[Migration("20261112190000_TelemetryLookupIndex")]
public partial class TelemetryLookupIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "MeterId", table: "Telemetries", type: "character varying(128)",
            maxLength: 128, nullable: false, oldClrType: typeof(string), oldType: "text");
        migrationBuilder.CreateIndex(
            name: "IX_Telemetries_MeterId_Timestamp", table: "Telemetries",
            columns: new[] { "MeterId", "Timestamp" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_Telemetries_MeterId_Timestamp", table: "Telemetries");
        migrationBuilder.AlterColumn<string>(
            name: "MeterId", table: "Telemetries", type: "text", nullable: false,
            oldClrType: typeof(string), oldType: "character varying(128)", oldMaxLength: 128);
    }
}
