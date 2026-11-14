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
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or ArgumentException)
        { return HealthCheckResult.Unhealthy("SLP недоступна", exception); }
    }
}
