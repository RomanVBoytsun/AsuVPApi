using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Contracts;

public record MonthlyBalancePoint(DateOnly Date,decimal Balance);
public static class MonthlyBalanceSeries
{
    public static DateOnly? StartDate(IEnumerable<BalanceContract> contracts)=>contracts.Min(row=>row.StartDate);
    public static List<DateOnly> Periods(DateOnly today)=>Enumerable.Range(-11,12).Select(offset=>new DateOnly(today.Year,today.Month,1).AddMonths(offset)).ToList();
    public static List<MonthlyBalancePoint> Calculate(DateOnly today,IEnumerable<(DateOnly Month,decimal Amount)> movements,DateOnly? startDate=null)
    {
        var rows=movements.ToList();
        var startMonth=startDate.HasValue?new DateOnly(startDate.Value.Year,startDate.Value.Month,1):(DateOnly?)null;
        return Periods(today).Where(date=>!startMonth.HasValue||date>=startMonth.Value)
            .Select(date=>new MonthlyBalancePoint(date,rows.Where(row=>row.Month<date).Sum(row=>row.Amount))).ToList();
    }
}
public interface IMonthlyBalanceStore
{
    Task<List<MonthlyBalancePoint>> ReadAsync(List<BalanceContract> contracts,DateOnly today,CancellationToken ct);
}
public sealed class SqlMonthlyBalanceStore(IConfiguration configuration):IMonthlyBalanceStore
{
    public async Task<List<MonthlyBalancePoint>> ReadAsync(List<BalanceContract> contracts,DateOnly today,CancellationToken ct)
    {
        if(contracts.Count==0)return MonthlyBalanceSeries.Calculate(today,[]);
        var periods=MonthlyBalanceSeries.Periods(today);
        await using var connection=new SqlConnection(configuration.GetConnectionString("ASUVP_RAT"));
        await connection.OpenAsync(ct);
        await using var command=connection.CreateCommand();command.CommandTimeout=90;
        command.CommandText="""
            DECLARE @Contracts TABLE(Id uniqueidentifier PRIMARY KEY);
            INSERT INTO @Contracts SELECT DISTINCT CONVERT(uniqueidentifier,value) FROM OPENJSON(@Ids);
            SELECT CASE WHEN th.OperDate<@Start THEN DATEADD(month,-1,@Start)
                ELSE DATEFROMPARTS(YEAR(th.OperDate),MONTH(th.OperDate),1) END Month,
                SUM(CONVERT(decimal(38,4),th.SummaWithNDS)*CASE ref.CodeS WHEN 'Payment' THEN 1 ELSE -1 END)
            FROM FIN.TransactionHistory th
            JOIN dbo.Document doc ON doc.DocumentId=th.AgreementId AND doc.IsDeleted=0
            JOIN @Contracts selected ON selected.Id=doc.UniqueId
            JOIN NSI.Reference ref ON ref.ReferenceId=th.OperTypeId AND ref.CodeS IN ('Payment','ActCompletionWork','FineToClient')
            JOIN NSI.Currency currency ON currency.CurrencyId=th.CurrencyId
            WHERE th.IsDeleted=0 AND th.OperDate<@End
                AND (currency.Code IN (643,810) OR UPPER(LTRIM(RTRIM(currency.ABC))) IN ('RUB','RUR',N'РУБ'))
            GROUP BY CASE WHEN th.OperDate<@Start THEN DATEADD(month,-1,@Start)
                ELSE DATEFROMPARTS(YEAR(th.OperDate),MONTH(th.OperDate),1) END;
            """;
        command.Parameters.Add("@Ids",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(contracts.Select(row=>row.Id).Distinct());
        command.Parameters.Add("@Start",SqlDbType.Date).Value=periods[0].ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("@End",SqlDbType.Date).Value=periods[^1].ToDateTime(TimeOnly.MinValue);
        var movements=new List<(DateOnly,decimal)>();
        await using var reader=await command.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))movements.Add((DateOnly.FromDateTime(reader.GetDateTime(0)),reader.GetDecimal(1)));
        var startDate=MonthlyBalanceSeries.StartDate(contracts);
        return MonthlyBalanceSeries.Calculate(today,movements,startDate);
    }
}
public static class MonthlyBalanceEndpoints
{
    public static void MapMonthlyBalanceEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/settlements/monthly-balances",async(Guid companyId,Guid? contractId,string? type,
            HttpContext context,MemoryAccessStore access,IOpeningBalanceStore scopeStore,IMonthlyBalanceStore store,
            ILogger<SqlMonthlyBalanceStore> logger,CancellationToken ct)=>{
            context.Response.Headers.CacheControl="no-store";
            var user=context.User.FindFirstValue("sub")??context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if(user is null)return Results.Unauthorized();
            var rules=access.For(user);
            if(!rules["counterparties"].View||(!rules["contracts.client"].View&&!rules["contracts.partner"].View))return Results.Forbid();
            if(companyId==Guid.Empty||contractId==Guid.Empty||type is not(null or "client" or "partner"))return Results.BadRequest();
            try{
                var scope=await scopeStore.ScopeAsync(companyId,contractId,ct);
                if(type is not null){
                    if(!rules["contracts."+type].View)return Results.Forbid();
                    scope=scope.Where(row=>row.Type==(type=="client"?"AGREEMENT-TEO":"AGREEMENT-CARRIER")).ToList();
                }
                if(contractId.HasValue&&scope.Count==0)return Results.NotFound();
                if(scope.Any(row=>!rules[row.Type=="AGREEMENT-TEO"?"contracts.client":"contracts.partner"].View))return Results.Forbid();
                var today=DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"Europe/Moscow").Date);
                return Results.Ok(await store.ReadAsync(scope,today,ct));
            }catch(SqlException ex){
                logger.LogError(ex,"Could not calculate monthly opening balances");
                return Results.Problem("Не удалось получить динамику сальдо.",statusCode:503);
            }
        }).RequireAuthorization().WithTags("Финансы").WithSummary("Сальдо на первое число последних 12 месяцев, включая текущий месяц Москвы")
          .WithDescription("Рубли с НДС: платежи минус акты и штрафы строго до 00:00 первого числа каждого месяца, включая всю предшествующую историю. Пустые данные равны нулю. Последние 12 месяцев ограничены снизу месяцем начала действия договора: для начала 25 сентября первая точка — 1 сентября. Для группы используется минимальная заполненная дата начала действия всех договоров; если все даты неизвестны, сохраняется полный диапазон. Даты выбранного отчётного периода не меняют диапазон графика.")
          .Produces<List<MonthlyBalancePoint>>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
    }
}
