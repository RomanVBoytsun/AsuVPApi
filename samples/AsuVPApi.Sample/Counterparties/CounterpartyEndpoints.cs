using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using AsuVPApi.Sample.Contracts;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Counterparties;

public record CounterpartyRow(Guid Id, string? ShortName, string? FullName, string? Inn, string? Kpp,
    string? Okpo, string? Ogrn, bool IsDeleted, int ContractCount, int CustomerContractCount, int PerformerContractCount,
    int ActiveContractCount = 0, string? EntityType = null, string? CountryName = null, string? CountryCode = null, string? Address = null, int ActiveClientContractCount = 0, int ActivePartnerContractCount = 0);

public interface ICounterpartyStore
{
    Task<List<CounterpartyRow>> ReadAsync(CancellationToken cancellationToken);
}

public sealed class SqlCounterpartyStore(IConfiguration configuration) : ICounterpartyStore
{
    public async Task<List<CounterpartyRow>> ReadAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = """
            DECLARE @Today date = CONVERT(date, GETDATE());
            WITH Agreements AS (
                SELECT doc.Id, doc.CustomerCompanyId, doc.PerformerCompanyId, ref.CodeS AS ContractType,
                    CASE WHEN (agr.DateBeg IS NULL OR agr.DateBeg <= @Today)
                        AND (agr.DateEnd IS NULL OR agr.DateEnd >= @Today)
                        AND (agr.DateStop IS NULL OR agr.DateStop > @Today) THEN 1 ELSE 0 END AS IsActive
                FROM dbo.Document doc
                JOIN dbo.Agreement agr ON agr.DocumentId = doc.Id AND agr.IsDeleted = 0
                JOIN dbo.Template tem ON tem.Id = doc.TemplateId AND tem.IsDeleted = 0
                JOIN NSI.Reference ref ON ref.Id = tem.TemplateTypeId AND ref.IsDeleted = 0
                    AND ref.CodeS IN ('AGREEMENT-TEO', 'AGREEMENT-CARRIER')
                WHERE doc.IsDeleted = 0
            ), Sides AS (
                SELECT Id AS DocumentId, CustomerCompanyId AS CompanyId, 0 AS Side, IsActive, ContractType FROM Agreements WHERE CustomerCompanyId IS NOT NULL
                UNION ALL
                SELECT Id, PerformerCompanyId, 1, IsActive, ContractType FROM Agreements WHERE PerformerCompanyId IS NOT NULL
            ), Companies AS (
                SELECT CompanyId, COUNT(DISTINCT DocumentId) AS ContractCount,
                    COUNT(DISTINCT CASE WHEN Side = 0 THEN DocumentId END) AS CustomerContractCount,
                    COUNT(DISTINCT CASE WHEN Side = 1 THEN DocumentId END) AS PerformerContractCount,
                    COUNT(DISTINCT CASE WHEN IsActive = 1 THEN DocumentId END) AS ActiveContractCount,
                    COUNT(DISTINCT CASE WHEN IsActive = 1 AND ContractType = 'AGREEMENT-TEO' THEN DocumentId END) AS ActiveClientContractCount,
                    COUNT(DISTINCT CASE WHEN IsActive = 1 AND ContractType = 'AGREEMENT-CARRIER' THEN DocumentId END) AS ActivePartnerContractCount
                FROM Sides GROUP BY CompanyId
            )
            SELECT c.Id, c.ShortName, c.FullName, c.CodeINN, c.CodeKPP, c.CodeOKPO, c.CodeOGRN,
                c.IsDeleted, s.ContractCount, s.CustomerContractCount, s.PerformerContractCount,
                s.ActiveContractCount, ct.Name, COALESCE(country.ShortName, country.Name), country.ABC2, c.PrintAdress, s.ActiveClientContractCount, s.ActivePartnerContractCount
            FROM Companies s JOIN dbo.Company c ON c.Id = s.CompanyId
            LEFT JOIN dbo.Template ct ON ct.Id = c.TemplateId
            LEFT JOIN NSI.Country country ON country.Id = c.CountryId
            ORDER BY COALESCE(NULLIF(c.ShortName, N''), c.FullName), c.Id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<CounterpartyRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            rows.Add(new(reader.GetGuid(0), Text(1), Text(2), Text(3), Text(4), Text(5), Text(6),
                !reader.IsDBNull(7) && reader.GetBoolean(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10),
                reader.GetInt32(11), Text(12), Text(13), Text(14)?.Trim(), Text(15), reader.GetInt32(16), reader.GetInt32(17)));
        }
        return rows;
    }
}

public static class CounterpartyEndpoints
{
    public static void MapCounterpartyEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/counterparties", async (HttpContext context, MemoryAccessStore access,
            ICounterpartyStore store, ILogger<SqlCounterpartyStore> logger, CancellationToken cancellationToken) =>
        {
            var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId is null) return Results.Unauthorized();
            if (!access.For(userId)["counterparties"].View) return Results.Forbid();
            try
            {
                var timer = Stopwatch.StartNew();
                var rows = await store.ReadAsync(cancellationToken);
                context.Response.Headers["Server-Timing"] = "db;dur=" + timer.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);
                return Results.Ok(rows);
            }
            catch (SqlException exception)
            {
                logger.LogError(exception, "Could not load SLP counterparties");
                return Results.Problem("Не удалось загрузить контрагентов из базы SLP.", statusCode: 503);
            }
        }).RequireAuthorization().WithTags("Контрагенты")
          .WithSummary("Уникальные организации с обеих сторон всех договоров SLP")
          .Produces<List<CounterpartyRow>>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(503);
    }
}
