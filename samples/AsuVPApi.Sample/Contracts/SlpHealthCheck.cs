using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AsuVPApi.Sample.Contracts;

public sealed class SlpHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 5;
            command.CommandText = """
                SELECT TOP (0) doc.Id, country.Id AS CountryId
                FROM dbo.Document doc
                JOIN dbo.Agreement agr ON agr.DocumentId = doc.Id
                JOIN dbo.Template tem ON tem.Id = doc.TemplateId
                JOIN NSI.Reference ref ON ref.Id = tem.TemplateTypeId
                LEFT JOIN dbo.Company company ON company.Id = doc.CustomerCompanyId
                LEFT JOIN NSI.Country country ON country.Id = company.CountryId;
                SELECT TOP (0) p.Id, sf.Name, st.Name, ck.Name, fr.FreightName
                FROM dbo.Precalculation p
                LEFT JOIN NSI.Station sf ON sf.Id = p.StationFromId
                LEFT JOIN NSI.Station st ON st.Id = p.StationToId
                LEFT JOIN NSI.CarKind ck ON ck.Id = p.CarKindId
                LEFT JOIN NSI.FrCustom fr ON fr.Id = p.FrCustomId
                LEFT JOIN dbo.Document2Document link ON link.ChildId=p.Id;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or ArgumentException)
        { return HealthCheckResult.Unhealthy("SLP недоступна", exception); }
    }
}
