using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Contracts;

public record BalanceContract(Guid Id,string Type,DateOnly? StartDate=null);
public record CurrencyBalance(int CurrencyId,string? CurrencyCode,string? CurrencyName,
    decimal Summa,decimal SummaNds,decimal SummaWithNds,long OperationCount,int? CurrencyNumericCode=null);
public record OpeningBalanceOperation(int OperTypeId,string? Code,string? Name,long OperationCount,decimal SummaWithNds);
public record PeriodMovementOperation(string Code,string? Name,long OperationCount,decimal SourceAmount,decimal SignedAmount);
public record PeriodMovement(DateOnly Through,List<PeriodMovementOperation> Operations)
{
    public decimal Paid => Operations.Where(row=>row.Code=="Payment").Sum(row=>row.SourceAmount);
    public decimal Accrued => Operations.Where(row=>row.Code=="ActCompletionWork").Sum(row=>row.SourceAmount);
    public decimal Fines => Operations.Where(row=>row.Code=="FineToClient").Sum(row=>row.SourceAmount);
    public decimal Net => Operations.Sum(row=>row.SignedAmount);
}
public record OpeningBalanceResult(DateOnly Before,int ContractCount,int LinkedContractCount,List<CurrencyBalance> Balances,
    List<OpeningBalanceOperation>? Operations=null,PeriodMovement? Movement=null,
    decimal? UnbilledWork=null,long? UnbilledOperationCount=null,
    decimal? InvoicedWork=null,long? InvoicedWorkRouteCount=null)
{
    public decimal RublesWithNds => Balances.Where(row=>row.CurrencyNumericCode is 643 or 810 ||
        row.CurrencyCode?.Trim().ToUpperInvariant() is "RUB" or "RUR" or "РУБ").Sum(row=>row.SummaWithNds);
}
public interface IOpeningBalanceStore
{
    Task<List<BalanceContract>> ScopeAsync(Guid companyId,Guid? contractId,CancellationToken ct);
    Task<OpeningBalanceResult> ReadAsync(List<BalanceContract> contracts,DateOnly before,CancellationToken ct,DateOnly? through=null);
}
public sealed class SqlOpeningBalanceStore(IConfiguration configuration) : IOpeningBalanceStore
{
    public async Task<List<BalanceContract>> ScopeAsync(Guid companyId,Guid? contractId,CancellationToken ct)
    {
        await using var connection=new SqlConnection(configuration.GetConnectionString("SLP"));
        await connection.OpenAsync(ct);
        await using var command=connection.CreateCommand();command.CommandTimeout=30;
        command.CommandText="""
            SELECT DISTINCT doc.Id,ref.CodeS,agr.DateBeg FROM dbo.Document doc
            JOIN dbo.Agreement agr ON agr.DocumentId=doc.Id AND agr.IsDeleted=0
            JOIN dbo.Template tem ON tem.Id=doc.TemplateId AND tem.IsDeleted=0
            JOIN NSI.Reference ref ON ref.Id=tem.TemplateTypeId AND ref.IsDeleted=0
            WHERE doc.IsDeleted=0 AND ref.CodeS IN ('AGREEMENT-TEO','AGREEMENT-CARRIER')
              AND (doc.CustomerCompanyId=@CompanyId OR doc.PerformerCompanyId=@CompanyId)
              AND (@ContractId IS NULL OR doc.Id=@ContractId);
            """;
        command.Parameters.Add("@CompanyId",SqlDbType.UniqueIdentifier).Value=companyId;
        command.Parameters.Add("@ContractId",SqlDbType.UniqueIdentifier).Value=(object?)contractId ?? DBNull.Value;
        await using var reader=await command.ExecuteReaderAsync(ct);
        var result=new List<BalanceContract>();
        while(await reader.ReadAsync(ct))result.Add(new(reader.GetGuid(0),reader.GetString(1),reader.IsDBNull(2)?null:DateOnly.FromDateTime(reader.GetDateTime(2))));
        return result;
    }
    public async Task<OpeningBalanceResult> ReadAsync(List<BalanceContract> contracts,DateOnly before,CancellationToken ct,DateOnly? through=null)
    {
        if(contracts.Count==0)return new(before,0,0,[],[],through.HasValue?new(through.Value,[]):null,
            through.HasValue?0m:null,through.HasValue?0L:null,through.HasValue?0m:null,through.HasValue?0L:null);
        await using var connection=new SqlConnection(configuration.GetConnectionString("ASUVP_RAT"));
        await connection.OpenAsync(ct);
        await using var command=connection.CreateCommand();command.CommandTimeout=60;
        command.CommandText="""
            DECLARE @Contracts TABLE(Id uniqueidentifier PRIMARY KEY);
            INSERT INTO @Contracts SELECT DISTINCT CONVERT(uniqueidentifier,value) FROM OPENJSON(@Ids);
            SELECT COUNT(DISTINCT doc.UniqueId) FROM dbo.Document doc
            JOIN @Contracts selected ON selected.Id=doc.UniqueId WHERE doc.IsDeleted=0;
            DECLARE @Operations TABLE(CurrencyId int,OperTypeId int,Summa money,SummaNds money,SummaWithNds money,OperDate datetime,CommercialRouteId int);
            INSERT INTO @Operations
            SELECT th.CurrencyId,th.OperTypeId,th.Summa,th.SummaNDS,th.SummaWithNDS,th.OperDate,
                CASE WHEN th.SourceObjectName='dbo.CommercialRoute' THEN th.SourceObjectID ELSE th.CommercialRouteId END
            FROM FIN.TransactionHistory th
            JOIN dbo.Document doc ON doc.DocumentId=th.AgreementId AND doc.IsDeleted=0
            JOIN @Contracts selected ON selected.Id=doc.UniqueId
            LEFT JOIN NSI.Currency currency ON currency.CurrencyId=th.CurrencyId
            WHERE th.IsDeleted=0 AND th.OperDate<COALESCE(@Until,@Before)
              AND (currency.Code IN (643,810) OR UPPER(LTRIM(RTRIM(currency.ABC))) IN ('RUB','RUR',N'РУБ'))
            ;
            SELECT operation.CurrencyId,currency.ABC,currency.Name,
                SUM(CASE ref.CodeS WHEN 'Payment' THEN CONVERT(decimal(38,4),operation.Summa) ELSE -CONVERT(decimal(38,4),operation.Summa) END),
                SUM(CASE ref.CodeS WHEN 'Payment' THEN CONVERT(decimal(38,4),operation.SummaNds) ELSE -CONVERT(decimal(38,4),operation.SummaNds) END),
                SUM(CASE ref.CodeS WHEN 'Payment' THEN CONVERT(decimal(38,4),operation.SummaWithNds) ELSE -CONVERT(decimal(38,4),operation.SummaWithNds) END),COUNT_BIG(*),currency.Code
            FROM @Operations operation LEFT JOIN NSI.Currency currency ON currency.CurrencyId=operation.CurrencyId
            JOIN NSI.Reference ref ON ref.ReferenceId=operation.OperTypeId
            WHERE operation.OperDate<@Before AND ref.CodeS IN ('Payment','ActCompletionWork','FineToClient')
            GROUP BY operation.CurrencyId,currency.ABC,currency.Name,currency.Code ORDER BY operation.CurrencyId;
            SELECT operation.OperTypeId,ref.CodeS,ref.Name,COUNT_BIG(*),
                SUM(CASE ref.CodeS WHEN 'Payment' THEN CONVERT(decimal(38,4),operation.SummaWithNds) ELSE -CONVERT(decimal(38,4),operation.SummaWithNds) END)
            FROM @Operations operation LEFT JOIN NSI.Reference ref ON ref.ReferenceId=operation.OperTypeId
            WHERE operation.OperDate<@Before AND ref.CodeS IN ('Payment','ActCompletionWork','FineToClient')
            GROUP BY operation.OperTypeId,ref.CodeS,ref.Name
            ORDER BY CASE ref.CodeS WHEN 'Payment' THEN 0 WHEN 'ActCompletionWork' THEN 1 WHEN 'FineToClient' THEN 2 ELSE 3 END,operation.OperTypeId;
            SELECT ref.CodeS,ref.Name,COUNT_BIG(*),SUM(CONVERT(decimal(38,4),operation.SummaWithNds)),
                SUM(CASE ref.CodeS WHEN 'Payment' THEN CONVERT(decimal(38,4),operation.SummaWithNds)
                    ELSE -CONVERT(decimal(38,4),operation.SummaWithNds) END)
            FROM @Operations operation JOIN NSI.Reference ref ON ref.ReferenceId=operation.OperTypeId
            WHERE operation.OperDate>=@Before AND operation.OperDate<@Until
                AND ref.CodeS IN ('Payment','ActCompletionWork','FineToClient')
            GROUP BY ref.CodeS,ref.Name
            ORDER BY CASE ref.CodeS WHEN 'Payment' THEN 0 WHEN 'ActCompletionWork' THEN 1 WHEN 'FineToClient' THEN 2 ELSE 3 END;
            SELECT COALESCE(SUM(CONVERT(decimal(38,4),operation.SummaWithNds)),0),COUNT_BIG(*)
            FROM @Operations operation JOIN NSI.Reference ref ON ref.ReferenceId=operation.OperTypeId
            WHERE ref.CodeS='CommercialRoute_Setting' AND operation.OperDate<@Until;
            DECLARE @WorkRoutes TABLE(Id int PRIMARY KEY);
            INSERT INTO @WorkRoutes SELECT DISTINCT operation.CommercialRouteId
            FROM @Operations operation JOIN NSI.Reference ref ON ref.ReferenceId=operation.OperTypeId
            WHERE ref.CodeS='CommercialRoute_Setting' AND operation.OperDate<@Until
                AND operation.CommercialRouteId IS NOT NULL;
            SELECT COALESCE(SUM(CONVERT(decimal(38,4),service.SummaWithNDS)),0),COUNT(DISTINCT route.CommercialRouteId)
            FROM @WorkRoutes work
            JOIN dbo.ActTEORoute route ON route.CommercialRouteId=work.Id AND route.IsLast=1 AND route.IsDeleted=0
            JOIN dbo.ActTEOService service ON service.RouteId=route.Id AND service.IsDeleted=0
            JOIN NSI.Currency currency ON currency.CurrencyId=service.CurrencyId
            WHERE (currency.Code IN (643,810) OR UPPER(LTRIM(RTRIM(currency.ABC))) IN ('RUB','RUR',N'РУБ'))
              AND NOT EXISTS(SELECT 1 FROM dbo.Document actDoc
                JOIN dbo.Template actTemplate ON actTemplate.TemplateId=actDoc.TemplateId
                WHERE actDoc.DocumentId=route.ActId AND actTemplate.MnemoCode=@ExcludedActTemplate);
            """;
        command.Parameters.Add("@Ids",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(contracts.Select(row=>row.Id).Distinct());
        command.Parameters.Add("@Before",SqlDbType.DateTime2).Value=before.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@Until",SqlDbType.DateTime2).Value=through.HasValue?(object)through.Value.AddDays(1).ToDateTime(TimeOnly.MinValue):DBNull.Value;
        command.Parameters.Add("@ExcludedActTemplate",SqlDbType.NVarChar,100).Value="ActTEOFromIRS";
        await using var reader=await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);var linked=reader.GetInt32(0);
        await reader.NextResultAsync(ct);
        var balances=new List<CurrencyBalance>();
        while(await reader.ReadAsync(ct))balances.Add(new(reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.GetDecimal(3),reader.GetDecimal(4),reader.GetDecimal(5),reader.GetInt64(6),reader.IsDBNull(7)?null:reader.GetInt32(7)));
        await reader.NextResultAsync(ct);
        var operations=new List<OpeningBalanceOperation>();
        while(await reader.ReadAsync(ct))operations.Add(new(reader.GetInt32(0),reader.IsDBNull(1)?null:reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.GetInt64(3),reader.GetDecimal(4)));
        await reader.NextResultAsync(ct);
        var movements=new List<PeriodMovementOperation>();
        while(await reader.ReadAsync(ct))movements.Add(new(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetString(1),reader.GetInt64(2),reader.GetDecimal(3),reader.GetDecimal(4)));
        await reader.NextResultAsync(ct);
        await reader.ReadAsync(ct);
        var unbilledWork=reader.GetDecimal(0);var unbilledCount=reader.GetInt64(1);
        await reader.NextResultAsync(ct);
        await reader.ReadAsync(ct);
        var invoicedWork=reader.GetDecimal(0);var invoicedCount=reader.GetInt32(1);
        return new(before,contracts.Select(row=>row.Id).Distinct().Count(),linked,balances,operations,
            through.HasValue?new(through.Value,movements):null,
            through.HasValue?unbilledWork:null,through.HasValue?unbilledCount:null,
            through.HasValue?invoicedWork:null,through.HasValue?(long)invoicedCount:null);
    }
}
public static class OpeningBalanceEndpoints
{
    public static void MapOpeningBalanceEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/settlements/opening-balance",async(Guid companyId,Guid? contractId,DateOnly before,DateOnly? through,string? type,
            HttpContext context,MemoryAccessStore access,IOpeningBalanceStore store,ILogger<SqlOpeningBalanceStore> logger,CancellationToken ct)=>
        {
            context.Response.Headers.CacheControl="no-store";
            var user=context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if(user is null)return Results.Unauthorized();
            var rules=access.For(user);
            if(!rules["counterparties"].View || (!rules["contracts.client"].View && !rules["contracts.partner"].View))return Results.Forbid();
            if(companyId==Guid.Empty || contractId==Guid.Empty || through<before || through==DateOnly.MaxValue || type is not (null or "client" or "partner"))return Results.BadRequest();
            try
            {
                var scope=await store.ScopeAsync(companyId,contractId,ct);
                if(type is not null)
                {
                    if(!rules["contracts."+type].View)return Results.Forbid();
                    var code=type=="client"?"AGREEMENT-TEO":"AGREEMENT-CARRIER";
                    scope=scope.Where(row=>row.Type==code).ToList();
                }
                if(contractId.HasValue && scope.Count==0)return Results.NotFound();
                if(scope.Any(row=>!rules[row.Type=="AGREEMENT-TEO"?"contracts.client":"contracts.partner"].View))return Results.Forbid();
                return Results.Ok(await store.ReadAsync(scope,before,ct,through));
            }
            catch(Exception ex) when(ex is SqlException or InvalidOperationException or ArgumentException)
            {
                logger.LogError(ex,"Could not calculate opening balance");
                return Results.Problem("Не удалось рассчитать сальдо на начало периода.",statusCode:503);
            }
        }).RequireAuthorization().WithTags("Финансы").WithSummary("Рублёвое сальдо с НДС строго до начала периода")
          .Produces<OpeningBalanceResult>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
    }
}
