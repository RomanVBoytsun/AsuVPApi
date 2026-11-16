using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AsuVPApi.Sample.Contracts;

public sealed class FinanceHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("ASUVP_RAT"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 5;
            command.CommandText = """
                SELECT TOP (0) th.Id FROM FIN.TransactionHistory th
                JOIN dbo.Document doc ON doc.DocumentId=th.AgreementId
                LEFT JOIN NSI.Reference op ON op.ReferenceId=th.OperTypeId
                LEFT JOIN NSI.Currency currency ON currency.CurrencyId=th.CurrencyId;
                SELECT TOP (0) service.SummaWithNDS FROM dbo.ActTEORoute route
                JOIN dbo.ActTEOService service ON service.RouteId=route.Id
                LEFT JOIN dbo.Document actDoc ON actDoc.DocumentId=route.ActId
                LEFT JOIN dbo.Template actTemplate ON actTemplate.TemplateId=actDoc.TemplateId;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch(Exception exception) when(exception is SqlException or InvalidOperationException or ArgumentException)
        { return HealthCheckResult.Unhealthy("ASUVP_RAT недоступна",exception); }
    }
}
