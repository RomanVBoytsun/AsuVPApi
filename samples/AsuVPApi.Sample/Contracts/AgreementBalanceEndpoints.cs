using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Contracts;

public record AgreementBalance(Guid AgreementId, DateOnly AsOf, decimal? Balance, DateOnly? DebtSince, decimal? Accrued, decimal? Paid);
public record AgreementBalanceEvent(DateOnly Date, string Code, decimal Amount);
public static class AgreementBalanceCalculator
{
    public static AgreementBalance Calculate(Guid id, DateOnly asOf, IEnumerable<AgreementBalanceEvent> events)
    {
        decimal balance=0,accrued=0,paid=0;
        DateOnly? debtSince=null;
        var month=new DateOnly(asOf.Year,asOf.Month,1);
        foreach(var day in events.Where(e=>e.Date<=asOf).GroupBy(e=>e.Date).OrderBy(g=>g.Key))
        {
            var previous=balance;
            balance+=day.Sum(e=>e.Amount);
            if(balance>=0)debtSince=null;
            else if(previous>=0)debtSince=day.Key;
            if(day.Key>=month){
                paid+=day.Where(e=>e.Code=="Payment").Sum(e=>e.Amount);
                accrued-=day.Where(e=>e.Code is "ActCompletionWork" or "FineToClient").Sum(e=>e.Amount);
            }
        }
        return new(id,asOf,balance,debtSince,accrued,paid);
    }
}
public interface IAgreementBalanceStore
{
    Task<List<AgreementBalance>> ReadAsync(List<Guid> ids,DateOnly asOf,CancellationToken ct);
}
public sealed class SqlAgreementBalanceStore(IConfiguration configuration):IAgreementBalanceStore
{
    public async Task<List<AgreementBalance>> ReadAsync(List<Guid> ids,DateOnly asOf,CancellationToken ct)
    {
        await using var connection=new SqlConnection(configuration.GetConnectionString("ASUVP_RAT"));
        await connection.OpenAsync(ct);
        await using var command=connection.CreateCommand(); command.CommandTimeout=90;
        command.CommandText="""
            SELECT DISTINCT doc.DocumentId,doc.UniqueId INTO #Selected
            FROM dbo.Document doc JOIN OPENJSON(@Ids) selected ON doc.UniqueId=CONVERT(uniqueidentifier,selected.value)
            WHERE doc.IsDeleted=0;
            SELECT DISTINCT UniqueId FROM #Selected;
            SELECT selected.UniqueId,CONVERT(date,th.OperDate) OperDate,ref.CodeS,
                CONVERT(decimal(38,4),th.SummaWithNDS)*CASE WHEN ref.CodeS='Payment' THEN 1 ELSE -1 END Amount,
                CASE WHEN th.SourceObjectName='dbo.CommercialRoute' THEN th.SourceObjectID ELSE th.CommercialRouteId END RouteId
            INTO #Events
            FROM FIN.TransactionHistory th JOIN #Selected selected ON selected.DocumentId=th.AgreementId
            JOIN NSI.Reference ref ON ref.ReferenceId=th.OperTypeId
            JOIN NSI.Currency currency ON currency.CurrencyId=th.CurrencyId
            WHERE th.IsDeleted=0 AND th.OperDate<@Until
                AND ref.CodeS IN ('Payment','ActCompletionWork','FineToClient','CommercialRoute_Setting')
                AND (currency.Code IN (643,810) OR UPPER(LTRIM(RTRIM(currency.ABC))) IN ('RUB','RUR',N'РУБ'));
            SELECT UniqueId,RouteId,MIN(OperDate) FirstWorkDate INTO #WorkRoutes
            FROM #Events WHERE CodeS='CommercialRoute_Setting' AND RouteId IS NOT NULL GROUP BY UniqueId,RouteId;
            ;WITH AllEvents AS (
                SELECT UniqueId,OperDate,CodeS,Amount FROM #Events
                UNION ALL
                SELECT work.UniqueId,CASE WHEN act.DocDate<work.FirstWorkDate THEN work.FirstWorkDate ELSE act.DocDate END,
                    'InvoicedWork',CONVERT(decimal(38,4),service.SummaWithNDS)
                FROM #WorkRoutes work
                JOIN dbo.ActTEORoute route ON route.CommercialRouteId=work.RouteId AND route.IsLast=1 AND route.IsDeleted=0
                JOIN dbo.ActTEOService service ON service.RouteId=route.Id AND service.IsDeleted=0
                JOIN dbo.Document act ON act.DocumentId=route.ActId AND act.IsDeleted=0 AND act.DocDate<@Until
                JOIN NSI.Currency currency ON currency.CurrencyId=service.CurrencyId
                WHERE (currency.Code IN (643,810) OR UPPER(LTRIM(RTRIM(currency.ABC))) IN ('RUB','RUR',N'РУБ'))
                    AND NOT EXISTS(SELECT 1 FROM dbo.Template tem WHERE tem.TemplateId=act.TemplateId AND tem.MnemoCode='ActTEOFromIRS')
            )
            SELECT UniqueId,OperDate,CodeS,SUM(Amount) FROM AllEvents GROUP BY UniqueId,OperDate,CodeS ORDER BY UniqueId,OperDate;
            """;
        command.Parameters.Add("@Ids",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(ids);
        command.Parameters.Add("@Until",SqlDbType.DateTime2).Value=asOf.AddDays(1).ToDateTime(TimeOnly.MinValue);
        await using var reader=await command.ExecuteReaderAsync(ct);
        var events=new Dictionary<Guid,List<AgreementBalanceEvent>>();
        while(await reader.ReadAsync(ct))events[reader.GetGuid(0)]=[];
        await reader.NextResultAsync(ct);
        while(await reader.ReadAsync(ct))events[reader.GetGuid(0)].Add(new(DateOnly.FromDateTime(reader.GetDateTime(1)),reader.GetString(2),reader.GetDecimal(3)));
        return ids.Select(id=>events.TryGetValue(id,out var rows)?AgreementBalanceCalculator.Calculate(id,asOf,rows):new AgreementBalance(id,asOf,null,null,null,null)).ToList();
    }
}
public static class AgreementBalanceEndpoints
{
    public static void MapAgreementBalanceEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/agreements/operational-balances",async(string? type,string? ids,HttpContext context,
            MemoryAccessStore access,IContractStore contracts,IAgreementBalanceStore store,ILogger<SqlAgreementBalanceStore> logger,CancellationToken ct)=>{
            context.Response.Headers.CacheControl="no-store";
            var user=context.User.FindFirstValue("sub")??context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if(user is null)return Results.Unauthorized();
            if(type is not ("client" or "partner"))return Results.BadRequest();
            if(!access.For(user)["contracts."+type].View)return Results.Forbid();
            var values=(ids??"").Split(',',StringSplitOptions.RemoveEmptyEntries);
            if(values.Length is <1 or >100 || values.Any(value=>!Guid.TryParse(value,out var id)||id==Guid.Empty))return Results.BadRequest();
            var selected=values.Select(Guid.Parse).Distinct().ToList();
            try{
                var scope=(await contracts.ReadAsync(type,ct)).Select(row=>row.Id).ToHashSet();
                if(selected.Any(id=>!scope.Contains(id)))return Results.NotFound();
                var today=DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"Europe/Moscow").Date);
                return Results.Ok(await store.ReadAsync(selected,today,ct));
            }catch(SqlException ex){
                logger.LogError(ex,"Could not calculate agreement operational balances");
                return Results.Problem("Не удалось получить оперативное сальдо договоров.",statusCode:503);
            }
        }).RequireAuthorization().WithTags("Договоры").WithSummary("Оперативное сальдо договоров на текущую дату Москвы и начало текущей задолженности")
          .WithDescription("До 100 ID договоров одного типа, через запятую. Рубли с НДС: платежи минус акты, штрафы и наработка плюс наработка в актах (без ActTEOFromIRS). Текущие сутки включены целиком. Дата задолженности определяется по итогам дня; при погашении до нуля сбрасывается. Balance=null означает отсутствие связи с ASUVP_RAT; связанный договор без операций имеет нулевое сальдо. Начислено и оплачено — с начала текущего месяца.")
          .Produces<List<AgreementBalance>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
    }
}
