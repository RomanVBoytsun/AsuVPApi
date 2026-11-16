using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Contracts;

public record ContractRow(Guid Id,
    [property: JsonPropertyName("agreementNumber")] string? Number,
    [property: JsonPropertyName("agreementDate")] DateTime? Date,
    [property: JsonPropertyName("agreementName")] string? Name,
    [property: JsonPropertyName("customerName")] string? Customer, string? CustomerInn, string? CustomerOkpo,
    [property: JsonPropertyName("performerName")] string? Performer, string? PerformerInn, string? PerformerOkpo,
    bool IsActive, string? Template, string Type, DateTime? DateBeg = null, DateTime? DateEnd = null, DateTime? DateStop = null, Guid? CustomerId = null, Guid? PerformerId = null);

public interface IContractStore
{
    Task<List<ContractRow>> ReadAsync(string type, CancellationToken cancellationToken);
}

public sealed class SqlContractStore(IConfiguration configuration) : IContractStore
{
    public async Task<List<ContractRow>> ReadAsync(string type, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = """
            DECLARE @Today date = CONVERT(date, GETDATE());
            SELECT doc.Id, doc.DocNumber, doc.DocDate,
                CASE ref.CodeS WHEN 'AGREEMENT-TEO' THEN doc.CustomerName
                    WHEN 'AGREEMENT-CARRIER' THEN doc.PerformerName END,
                COALESCE(NULLIF(customer.ShortName, N''), customer.FullName),
                customer.CodeINN, customer.CodeOKPO,
                COALESCE(NULLIF(performer.ShortName, N''), performer.FullName),
                performer.CodeINN, performer.CodeOKPO,
                CAST(CASE WHEN (agr.DateBeg IS NULL OR agr.DateBeg <= @Today)
                    AND (agr.DateEnd IS NULL OR agr.DateEnd >= @Today)
                    AND (agr.DateStop IS NULL OR agr.DateStop > @Today)
                    THEN 1 ELSE 0 END AS bit),
                tem.Name, agr.DateBeg, agr.DateEnd, agr.DateStop, doc.CustomerCompanyId, doc.PerformerCompanyId
            FROM dbo.Document AS doc
            INNER JOIN dbo.Agreement AS agr ON agr.DocumentId = doc.Id AND agr.IsDeleted = 0
            INNER JOIN dbo.Template AS tem ON tem.Id = doc.TemplateId AND tem.IsDeleted = 0
            INNER JOIN NSI.Reference AS ref ON ref.Id = tem.TemplateTypeId AND ref.IsDeleted = 0
                AND ref.CodeS = @TemplateType
            LEFT JOIN dbo.Company AS customer ON customer.Id = doc.CustomerCompanyId
            LEFT JOIN dbo.Company AS performer ON performer.Id = doc.PerformerCompanyId
            WHERE doc.IsDeleted = 0
            ORDER BY doc.DocDate DESC, doc.DocNumber, doc.Id;
            """;
        command.Parameters.Add("@TemplateType", System.Data.SqlDbType.VarChar, 50).Value =
            type == "client" ? "AGREEMENT-TEO" : "AGREEMENT-CARRIER";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<ContractRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            rows.Add(new(reader.GetGuid(0), Text(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                Text(3), Text(4), Text(5), Text(6), Text(7), Text(8), Text(9),
                reader.GetBoolean(10), Text(11), type,
                reader.IsDBNull(12) ? null : reader.GetDateTime(12),
                reader.IsDBNull(13) ? null : reader.GetDateTime(13),
                reader.IsDBNull(14) ? null : reader.GetDateTime(14),
                reader.IsDBNull(15) ? null : reader.GetGuid(15),
                reader.IsDBNull(16) ? null : reader.GetGuid(16)));
        }
        return rows;
    }
}

public static class ContractEndpoints
{
    public static void MapContractEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/agreements", async (string? type, Guid? companyId, HttpContext context,
            MemoryAccessStore access, IContractStore store, ILogger<SqlContractStore> logger,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId is null) return Results.Unauthorized();
            if (type is not ("client" or "partner")) return Results.BadRequest();
            if (!access.For(userId)["contracts." + type].View) return Results.Forbid();
            try
            {
                var timer = Stopwatch.StartNew();
                var rows = await store.ReadAsync(type, cancellationToken);
                if (companyId.HasValue) rows = rows.Where(row => row.CustomerId == companyId || row.PerformerId == companyId).ToList();
                timer.Stop();
                context.Response.Headers["Server-Timing"] = "db;dur=" + timer.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);
                return Results.Ok(rows);
            }
            catch (SqlException exception)
            {
                logger.LogError(exception, "Could not load SLP contracts");
                return Results.Problem("Не удалось загрузить договоры из базы SLP.", statusCode: 503);
            }
        }).RequireAuthorization().WithTags("Договоры").WithSummary("Получение договоров SLP выбранного типа").Produces<List<ContractRow>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(503);
    }
}
