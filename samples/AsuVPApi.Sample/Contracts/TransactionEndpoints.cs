using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Contracts;

public record ContractTransaction(int Id, int AgreementId, DateTime OperDate, int OperTypeId,
    string? OperationCode, string? OperationName, bool IsBuhOperation, bool? IsStorno,
    decimal Summa, decimal SummaNds, decimal SummaWithNds, int CurrencyId, string? CurrencyCode,
    decimal OriginalSumma, decimal OriginalSummaNds, decimal OriginalSummaWithNds,
    int OriginalCurrencyId, string? OriginalCurrencyCode, decimal CurrencyRate,
    string SourceObjectName, int SourceObjectId);
public record ContractTransactionPage(Guid ContractId, DateOnly From, DateOnly To,
    int Page, int PageSize, long TotalCount, List<ContractTransaction> Items);

public interface ITransactionStore
{
    Task<string?> ContractTypeAsync(Guid contractId, CancellationToken cancellationToken);
    Task<ContractTransactionPage?> ReadAsync(Guid contractId, DateOnly from, DateOnly to,
        int page, int pageSize, CancellationToken cancellationToken);
}

public sealed class SqlTransactionStore(IConfiguration configuration) : ITransactionStore
{
    public async Task<string?> ContractTypeAsync(Guid contractId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = """
            SELECT ref.CodeS FROM dbo.Document doc
            JOIN dbo.Agreement agr ON agr.DocumentId=doc.Id AND agr.IsDeleted=0
            JOIN dbo.Template tem ON tem.Id=doc.TemplateId AND tem.IsDeleted=0
            JOIN NSI.Reference ref ON ref.Id=tem.TemplateTypeId AND ref.IsDeleted=0
            WHERE doc.Id=@ContractId AND doc.IsDeleted=0
                AND ref.CodeS IN ('AGREEMENT-TEO','AGREEMENT-CARRIER');
            """;
        command.Parameters.Add("@ContractId", SqlDbType.UniqueIdentifier).Value = contractId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<ContractTransactionPage?> ReadAsync(Guid contractId, DateOnly from, DateOnly to,
        int page, int pageSize, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(configuration.GetConnectionString("ASUVP_RAT"));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = """
            SELECT COUNT_BIG(*) FROM dbo.Document WHERE UniqueId=@ContractId AND IsDeleted=0;
            SELECT COUNT_BIG(*) FROM FIN.TransactionHistory th
            JOIN dbo.Document doc ON doc.DocumentId=th.AgreementId AND doc.IsDeleted=0
            WHERE doc.UniqueId=@ContractId AND th.IsDeleted=0 AND th.OperDate>=@From AND th.OperDate<@Until;
            SELECT th.Id,th.AgreementId,th.OperDate,th.OperTypeId,op.CodeS,op.Name,
                th.IsBuhOperation,th.IsStorno,th.Summa,th.SummaNDS,th.SummaWithNDS,
                th.CurrencyId,currency.ABC,th.OriginalSumma,th.OriginalSummaNDS,th.OriginalSummaWithNDS,
                th.OriginalCurrencyId,original.ABC,th.CurrencyRate,th.SourceObjectName,th.SourceObjectID
            FROM FIN.TransactionHistory th
            JOIN dbo.Document doc ON doc.DocumentId=th.AgreementId AND doc.IsDeleted=0
            LEFT JOIN NSI.Reference op ON op.ReferenceId=th.OperTypeId
            LEFT JOIN NSI.Currency currency ON currency.CurrencyId=th.CurrencyId
            LEFT JOIN NSI.Currency original ON original.CurrencyId=th.OriginalCurrencyId
            WHERE doc.UniqueId=@ContractId AND th.IsDeleted=0 AND th.OperDate>=@From AND th.OperDate<@Until
            ORDER BY th.OperDate DESC,th.Id DESC
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;
        command.Parameters.Add("@ContractId", SqlDbType.UniqueIdentifier).Value = contractId;
        command.Parameters.Add("@From", SqlDbType.DateTime2).Value = from.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@Until", SqlDbType.DateTime2).Value = to.AddDays(1).ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@Offset", SqlDbType.BigInt).Value = ((long)page-1)*pageSize;
        command.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if(reader.GetInt64(0)==0)return null;
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var count = reader.GetInt64(0);
        await reader.NextResultAsync(cancellationToken);
        var items = new List<ContractTransaction>();
        while(await reader.ReadAsync(cancellationToken))
        {
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            items.Add(new(reader.GetInt32(0),reader.GetInt32(1),reader.GetDateTime(2),reader.GetInt32(3),
                Text(4),Text(5),reader.GetBoolean(6),reader.IsDBNull(7)?null:reader.GetBoolean(7),
                reader.GetDecimal(8),reader.GetDecimal(9),reader.GetDecimal(10),reader.GetInt32(11),Text(12),
                reader.GetDecimal(13),reader.GetDecimal(14),reader.GetDecimal(15),reader.GetInt32(16),Text(17),
                reader.GetDecimal(18),reader.GetString(19),reader.GetInt32(20)));
        }
        return new(contractId,from,to,page,pageSize,count,items);
    }
}

public static class TransactionEndpoints
{
    public static void MapTransactionEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/agreements/{contractId:guid}/transactions", async (Guid contractId,
            DateOnly from, DateOnly to, int? page, int? pageSize, HttpContext context,
            MemoryAccessStore access, ITransactionStore store, ILogger<SqlTransactionStore> logger,
            CancellationToken cancellationToken) =>
        {
            var user = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if(user is null)return Results.Unauthorized();
            var rules = access.For(user);
            if(!rules["contracts.client"].View && !rules["contracts.partner"].View)return Results.Forbid();
            var currentPage = page ?? 1; var size = pageSize ?? 50;
            if(contractId==Guid.Empty || from>to || to==DateOnly.MaxValue || currentPage<1 || size<1 || size>200)
                return Results.BadRequest(new { error="Укажите корректный договор, период и размер страницы от 1 до 200." });
            try
            {
                var timer = Stopwatch.StartNew();
                var type = await store.ContractTypeAsync(contractId,cancellationToken);
                if(type is null)return Results.NotFound(new { error="Договор не найден в SLP." });
                var resource = type=="AGREEMENT-TEO"?"contracts.client":"contracts.partner";
                if(!rules[resource].View)return Results.Forbid();
                var result = await store.ReadAsync(contractId,from,to,currentPage,size,cancellationToken);
                if(result is null)return Results.NotFound(new { error="Соответствующий договор не найден в ASUVP_RAT." });
                context.Response.Headers["Server-Timing"] = "db;dur="+timer.Elapsed.TotalMilliseconds.ToString("F2",CultureInfo.InvariantCulture);
                return Results.Ok(result);
            }
            catch(Exception exception) when(exception is SqlException or InvalidOperationException or ArgumentException)
            {
                logger.LogError(exception,"Could not load contract transactions");
                return Results.Problem("Не удалось загрузить финансовые операции договора.",statusCode:503);
            }
        }).RequireAuthorization().WithTags("Финансы")
          .WithSummary("Финансовые операции договора из ASUVP_RAT за период включительно")
          .Produces<ContractTransactionPage>().ProducesProblem(400).ProducesProblem(401)
          .ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
    }
}
