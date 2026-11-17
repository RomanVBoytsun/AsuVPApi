using AsuVPApi.Sample.Counterparties;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AsuVPApi.Sample.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AsuVPApi.Tests;

public class AccessControlTests
{
    private const string BalancePath="/api/v1/settlements/opening-balance?companyId=22222222-2222-2222-2222-222222222222&before=2026-11-01";
    private static Dictionary<string, string[]> DefaultPermissions => new()
    {
        ["user1"] = ["counterparties", "contracts.client", "precalculations"],
        ["user2"] = ["counterparties", "contracts.partner"]
    };

    [Fact]
    public void ConfiguredDefaultsGrantOnlySpecifiedResourcesAndReturnAfterRestart()
    {
        var store = new MemoryAccessStore(Users, ["owner"], DefaultPermissions);
        foreach (var user in Users)
            foreach (var resource in MemoryAccessStore.Resources)
                Assert.Equal(DefaultPermissions[user.Username].Contains(resource.Id)
                    ? new ResourcePermission(true, true, true) : new(false, false, false), store.For(user.Id)[resource.Id]);
        Assert.All(store.For("unknown").Values, rule => Assert.Equal(new(false, false, false), rule));
        Assert.False(store.IsAdministrator(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u1")]))));
        Assert.Equal("ok", store.Save("u1", 0, MemoryAccessStore.Empty()));
        Assert.False(store.For("u1")["precalculations"].View);
        Assert.True(new MemoryAccessStore(Users, ["owner"], DefaultPermissions).For("u1")["precalculations"].Delete);
    }

    [Fact]
    public async Task DefaultPermissionsAreEnforcedByApiForBothUsers()
    {
        using var factory = new Factory(DefaultPermissions);
        using var user1 = factory.Client("u1");
        using var user2 = factory.Client("u2");
        foreach (var client in new[] { user1, user2 })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/counterparties")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await user1.GetAsync("/api/v1/agreements?type=client")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user1.GetAsync("/api/v1/agreements?type=partner")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await user1.GetAsync("/api/v1/precalculations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user2.GetAsync("/api/v1/agreements?type=client")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await user2.GetAsync("/api/v1/agreements?type=partner")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user2.GetAsync("/api/v1/precalculations")).StatusCode);
    }

    [Fact]
    public void InvalidDefaultResourceFailsInsteadOfGrantingUnexpectedAccess()
    {
        Assert.Throws<ArgumentException>(() => new MemoryAccessStore(Users, [], new() { ["user1"] = ["unknown"] }));
    }
    [Fact]
    public async Task BalanceGroupsCalculateOnlySelectedContractType()
    {
        using var factory=new Factory();using var client=factory.Client("u1");
        factory.Opening.Contracts.Add(new(Guid.NewGuid(),"AGREEMENT-CARRIER"));
        var rules=MemoryAccessStore.Empty();rules["counterparties"]=new(true,false,false);rules["contracts.client"]=new(true,false,false);
        factory.Store.Save("u1",0,rules);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync(BalancePath+"&type=client")).StatusCode);
        Assert.Equal("AGREEMENT-TEO",Assert.Single(factory.Opening.LastContracts).Type);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(BalancePath+"&type=partner")).StatusCode);
        Assert.Equal(1,factory.Opening.ReadCalls);
        rules["contracts.partner"]=new(true,false,false);factory.Store.Save("u1",1,rules);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync(BalancePath+"&type=partner")).StatusCode);
        Assert.Equal("AGREEMENT-CARRIER",Assert.Single(factory.Opening.LastContracts).Type);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync(BalancePath+"&type=other")).StatusCode);
    }
    [Fact]
    public async Task PeriodMovementUsesPaymentsMinusActsAndFines()
    {
        using var factory=new Factory();using var client=factory.Client("u1");
        var rules=MemoryAccessStore.Empty();rules["counterparties"]=new(true,false,false);rules["contracts.client"]=new(true,false,false);
        factory.Store.Save("u1",0,rules);
        var data=await client.GetFromJsonAsync<OpeningBalanceResult>(BalancePath+"&through=2026-11-30");
        Assert.Equal(new DateOnly(2026,11,30),data!.Movement!.Through);
        Assert.Equal(1000m,data.Movement.Paid);Assert.Equal(200m,data.Movement.Accrued);Assert.Equal(50m,data.Movement.Fines);Assert.Equal(750m,data.Movement.Net);
        Assert.Equal(65432m,data.UnbilledWork);Assert.Equal(4L,data.UnbilledOperationCount);
        Assert.Equal(20000m,data.InvoicedWork);Assert.Equal(1L,data.InvoicedWorkRouteCount);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync(BalancePath+"&through=2026-10-31")).StatusCode);
    }
    [Fact]
    public async Task OpeningBalanceRequiresPermissionsForEveryContractInScope()
    {
        using var factory=new Factory();using var anonymous=factory.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.GetAsync(BalancePath)).StatusCode);
        using var client=factory.Client("u1");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(BalancePath)).StatusCode);
        var rules=MemoryAccessStore.Empty();rules["counterparties"]=new(true,false,false);rules["contracts.client"]=new(true,false,false);
        factory.Store.Save("u1",0,rules);
        factory.Opening.Contracts.Add(new(Guid.NewGuid(),"AGREEMENT-CARRIER"));
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(BalancePath)).StatusCode);
        Assert.Equal(0,factory.Opening.ReadCalls);
    }
    [Fact]
    public async Task OpeningBalanceReturnsIndependentCurrenciesAndMappingCoverage()
    {
        using var factory=new Factory();using var client=factory.Client("u1");
        var rules=MemoryAccessStore.Empty();rules["counterparties"]=new(true,false,false);rules["contracts.client"]=new(true,false,false);
        factory.Store.Save("u1",0,rules);
        using var response=await client.GetAsync(BalancePath);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var data=await response.Content.ReadFromJsonAsync<OpeningBalanceResult>();
        Assert.Equal(new DateOnly(2026,11,1),data!.Before);
        Assert.Equal(1,data.ContractCount);Assert.Equal(1,data.LinkedContractCount);
        Assert.Equal(2,data.Balances.Count);
        Assert.Equal(-123.4567m,data.Balances[0].SummaWithNds);
        Assert.Equal(-123.4567m,data.RublesWithNds);
        var operation=Assert.Single(data.Operations!);
        Assert.Equal("Payment",operation.Code);
        Assert.Equal(data.RublesWithNds,operation.SummaWithNds);
        Assert.Equal("USD",data.Balances[1].CurrencyCode);
    }
    [Fact]
    public async Task OpeningBalanceDoesNotTreatAnotherCompanyContractAsZero()
    {
        using var factory=new Factory();using var client=factory.Client("u1");
        var rules=MemoryAccessStore.Empty();rules["counterparties"]=new(true,false,false);rules["contracts.client"]=new(true,false,false);
        factory.Store.Save("u1",0,rules);factory.Opening.Contracts.Clear();
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(BalancePath+"&contractId=11111111-1111-1111-1111-111111111111")).StatusCode);
        Assert.Equal(0,factory.Opening.ReadCalls);
        var empty=await client.GetFromJsonAsync<OpeningBalanceResult>(BalancePath);
        Assert.Equal(0,empty!.ContractCount);
    }
    [Fact]
    public async Task MonthlyBalancesRequireAccessAndFilterContractTypes()
    {
        var path="/api/v1/settlements/monthly-balances?companyId=11111111-1111-1111-1111-111111111111";
        using var factory=new Factory();using var anonymous=factory.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.GetAsync(path)).StatusCode);
        using var client=factory.Client("u1");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(path)).StatusCode);
        var rules=MemoryAccessStore.Empty();rules["counterparties"]=new(true,false,false);rules["contracts.client"]=new(true,false,false);
        factory.Store.Save("u1",0,rules);factory.Opening.Contracts.Add(new(Guid.NewGuid(),"AGREEMENT-CARRIER"));
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(path)).StatusCode);
        using var response=await client.GetAsync(path+"&type=client");
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.True(response.Headers.CacheControl?.NoStore);
        var values=await response.Content.ReadFromJsonAsync<List<MonthlyBalancePoint>>();
        Assert.Equal(12,values!.Count);Assert.Single(factory.Monthly.LastContracts);
        Assert.Equal("AGREEMENT-TEO",factory.Monthly.LastContracts[0].Type);
        factory.Opening.Contracts.Clear();
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(path+"&contractId=11111111-1111-1111-1111-111111111111")).StatusCode);
    }
    private sealed class FakeMonthlyBalances:IMonthlyBalanceStore
    {
        public List<BalanceContract> LastContracts {get;private set;}=[];
        public Task<List<MonthlyBalancePoint>> ReadAsync(List<BalanceContract> contracts,DateOnly today,CancellationToken ct){
            LastContracts=contracts;return Task.FromResult(MonthlyBalanceSeries.Calculate(today,[]));
        }
    }
    private sealed class FakeOpeningBalances : IOpeningBalanceStore
    {
        public List<BalanceContract> Contracts { get; }=[new(Guid.Parse("11111111-1111-1111-1111-111111111111"),"AGREEMENT-TEO")];
        public int ReadCalls {get;private set;}
        public BalanceContract[] LastContracts {get;private set;}=[];
        public Task<List<BalanceContract>> ScopeAsync(Guid companyId,Guid? contractId,CancellationToken ct)=>Task.FromResult(Contracts);
        public Task<OpeningBalanceResult> ReadAsync(List<BalanceContract> contracts,DateOnly before,CancellationToken ct,DateOnly? through=null)
        {
            ReadCalls++;
            LastContracts=contracts.ToArray();
            return Task.FromResult(new OpeningBalanceResult(before,contracts.Count,contracts.Count,
                [new(1,"руб","Рубль",-100m,-23.4567m,-123.4567m,3),new(2,"USD","Доллар",10m,0m,10m,1)],
                [new(1,"Payment","Платёж",3,-123.4567m)],through.HasValue?new PeriodMovement(through.Value,
                    [new("Payment","Платёж",1,1000m,1000m),new("ActCompletionWork","Акт",1,200m,-200m),new("FineToClient","Штраф",1,50m,-50m)]):null,
                    through.HasValue?65432m:null,through.HasValue?4L:null,through.HasValue?20000m:null,through.HasValue?1L:null));
        }
    }
    private const string TransactionPath = "/api/v1/agreements/11111111-1111-1111-1111-111111111111/transactions?from=2026-11-01&to=2026-11-30";
    [Fact]
    public async Task TransactionsRequireAuthenticationAndContractPermission()
    {
        using var factory = new Factory();
        using var anonymous = factory.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.GetAsync(TransactionPath)).StatusCode);
        using var client = factory.Client("u1");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(TransactionPath)).StatusCode);
        var rules = MemoryAccessStore.Empty(); rules["contracts.partner"] = new(true,false,false);
        factory.Store.Save("u1",0,rules);
        Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync(TransactionPath)).StatusCode);
        Assert.Equal(0,factory.Transactions.ReadCalls);
    }
    [Fact]
    public async Task TransactionsPreserveAmountsStornoCurrencyAndPaging()
    {
        using var factory = new Factory(); using var client = factory.Client("u1");
        var rules = MemoryAccessStore.Empty(); rules["contracts.client"] = new(true,false,false);
        factory.Store.Save("u1",0,rules);
        using var response = await client.GetAsync(TransactionPath+"&page=2&pageSize=10");
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("db;dur=",response.Headers.GetValues("Server-Timing").Single());
        var data = await response.Content.ReadFromJsonAsync<ContractTransactionPage>();
        Assert.Equal(2,data!.Page); Assert.Equal(10,data.PageSize);
        Assert.Equal(new DateOnly(2026,11,30),data.To);
        var item = Assert.Single(data.Items);
        Assert.Equal(-123.4567m,item.SummaWithNds);
        Assert.True(item.IsStorno); Assert.Equal("RUB",item.CurrencyCode);
    }
    [Theory]
    [InlineData("&page=0")]
    [InlineData("&pageSize=201")]
    [InlineData("&pageSize=0")]
    [InlineData("&page=-1")]
    public async Task TransactionsRejectInvalidPaging(string query)
    {
        using var factory = new Factory(); using var client = factory.Client("u1");
        var rules = MemoryAccessStore.Empty(); rules["contracts.client"] = new(true,false,false);
        factory.Store.Save("u1",0,rules);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync(TransactionPath+query)).StatusCode);
        Assert.Equal(0,factory.Transactions.ReadCalls);
    }
    [Theory]
    [InlineData("2026-12-01","2026-11-01")]
    [InlineData("2026-11-01","9999-12-31")]
    [InlineData("bad","2026-11-01")]
    public async Task TransactionsRejectInvalidDates(string from,string to)
    {
        using var factory = new Factory(); using var client = factory.Client("u1");
        var rules = MemoryAccessStore.Empty(); rules["contracts.client"] = new(true,false,false);
        factory.Store.Save("u1",0,rules);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync(TransactionPath.Split('?')[0]+$"?from={from}&to={to}")).StatusCode);
        Assert.Equal(0,factory.Transactions.ReadCalls);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TransactionsReportMissingSlpOrRatContract(bool slpMissing)
    {
        using var factory = new Factory(); using var client = factory.Client("u1");
        var rules = MemoryAccessStore.Empty(); rules["contracts.client"] = new(true,false,false);
        factory.Store.Save("u1",0,rules);
        factory.Transactions.Type = slpMissing?null:"AGREEMENT-TEO";
        factory.Transactions.Missing = true;
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync(TransactionPath)).StatusCode);
        Assert.Equal(slpMissing?0:1,factory.Transactions.ReadCalls);
    }
    private sealed class FakeTransactions : ITransactionStore
    {
        public string? Type { get; set; } = "AGREEMENT-TEO";
        public bool Missing { get; set; }
        public int ReadCalls { get; private set; }
        public Task<string?> ContractTypeAsync(Guid id,CancellationToken cancellationToken) => Task.FromResult(Type);
        public Task<ContractTransactionPage?> ReadAsync(Guid id,DateOnly from,DateOnly to,int page,int pageSize,CancellationToken cancellationToken)
        {
            ReadCalls++;
            return Task.FromResult<ContractTransactionPage?>(Missing?null:new(id,from,to,page,pageSize,100,
                [new(1,2,new DateTime(2026,11,1),3,"Payment","Платёж",true,true,-100m,-23.4567m,-123.4567m,
                    4,"RUB",-100m,-23.4567m,-123.4567m,4,"RUB",1m,"Payment",5)]));
        }
    }
    private static AccessUser[] Users => [new("u1", "Пользователь 1", "user1"), new("u2", "Пользователь 2", "user2")];
    [Fact]
    public async Task ContractsAreFilteredByPermissionAndRequireKnownType()
    {
        using var factory = new Factory();
        using var anonymous = factory.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/agreements?type=client")).StatusCode);
        using var client = factory.Client("u1");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/agreements?type=client")).StatusCode);
        var permissions = MemoryAccessStore.Empty();
        permissions["contracts.client"] = new(true, false, false);
        factory.Store.Save("u1", 0, permissions);
        var rows = await client.GetFromJsonAsync<ContractRow[]>("/api/v1/agreements?type=client");
        Assert.Equal("client", Assert.Single(rows!).Type);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/agreements?type=partner")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/agreements?type=other")).StatusCode);
    }

    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111", 1)]
    [InlineData("22222222-2222-2222-2222-222222222222", 1)]
    [InlineData("33333333-3333-3333-3333-333333333333", 0)]
    public async Task ContractsMatchEitherCompanySide(string companyId, int expected)
    {
        using var factory = new Factory();
        using var client = factory.Client("u1");
        var permissions = MemoryAccessStore.Empty();
        permissions["contracts.client"] = new(true, false, false);
        factory.Store.Save("u1", 0, permissions);
        var rows = await client.GetFromJsonAsync<ContractRow[]>("/api/v1/agreements?type=client&companyId=" + companyId);
        Assert.Equal(expected, rows!.Length);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/agreements?type=partner&companyId=" + companyId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/agreements?type=client&companyId=invalid")).StatusCode);
    }

    [Fact]
    public async Task CounterpartiesRequireTheirOwnViewPermission()
    {
        using var factory = new Factory(); using var anonymous = factory.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/counterparties")).StatusCode);
        using var client = factory.Client("u1");
        var permissions = MemoryAccessStore.Empty(); permissions["contracts.client"] = new(true, false, false);
        factory.Store.Save("u1", 0, permissions);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/counterparties")).StatusCode);
        permissions["counterparties"] = new(true, false, false);
        factory.Store.Save("u1", 1, permissions);
        using var response = await client.GetAsync("/api/v1/counterparties");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("db;dur=", response.Headers.GetValues("Server-Timing").Single());
        var rows = await response.Content.ReadFromJsonAsync<CounterpartyRow[]>();
        Assert.Equal(2, Assert.Single(rows!).ContractCount);
        using var other = factory.Client("u2");
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("/api/v1/counterparties")).StatusCode);
    }
    private sealed class FakeCounterparties : ICounterpartyStore
    {
        public Task<List<CounterpartyRow>> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(
            new List<CounterpartyRow> { new(Guid.NewGuid(), "Организация", "Организация", "123", null, "456", null, false, 2, 2, 1) });
    }
    [Fact]
    public async Task AgreementResponseUsesRenamedJsonFields()
    {
        using var factory = new Factory(); using var client = factory.Client("owner");
        var response = await client.GetFromJsonAsync<JsonElement>("/api/v1/agreements?type=client");
        var row = response[0];
        Assert.Equal("123", row.GetProperty("agreementNumber").GetString());
        Assert.Equal(new DateTime(2026, 11, 16), row.GetProperty("agreementDate").GetDateTime());
        Assert.Equal("Договор", row.GetProperty("agreementName").GetString());
        Assert.Equal("Заказчик", row.GetProperty("customerName").GetString());
        Assert.Equal("Исполнитель", row.GetProperty("performerName").GetString());
        foreach (var oldName in new[] { "number", "date", "name", "customer", "performer" })
            Assert.False(row.TryGetProperty(oldName, out _));
    }
    private sealed class FakeContracts : IContractStore
    {
        public static readonly Guid Id=Guid.NewGuid();
        public Task<List<ContractRow>> ReadAsync(string type, CancellationToken cancellationToken) =>
            Task.FromResult(new List<ContractRow> { new(Id, "123", new DateTime(2026, 11, 16), "Договор", "Заказчик",
                "1234567890", "12345678", "Исполнитель", null, null, true, "Шаблон", type,
                CustomerId: Guid.Parse("11111111-1111-1111-1111-111111111111"), PerformerId: Guid.Parse("22222222-2222-2222-2222-222222222222")) });
    }
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void EditAndDeleteIndependentlyIncludeView(bool view, bool edit, bool delete)
    {
        var normalized = new ResourcePermission(view, edit, delete).Normalize();
        Assert.Equal(view || edit || delete, normalized.View);
        Assert.Equal(edit, normalized.Edit);
        Assert.Equal(delete, normalized.Delete);
    }
    [Fact]
    public void UsersHaveIndependentRulesAndNewStoreResetsToDeny()
    {
        var store = new MemoryAccessStore(Users, ["owner"]);
        var permissions = MemoryAccessStore.Empty(); permissions["contracts.client"] = new(false, false, true);
        Assert.Equal("ok", store.Save("u1", 0, permissions));
        Assert.True(store.For("u1")["contracts.client"].View);
        Assert.True(store.For("u1")["contracts.client"].Delete);
        Assert.False(store.For("u1")["contracts.client"].Edit);
        Assert.False(store.For("u2")["contracts.client"].View);
        Assert.False(new MemoryAccessStore(Users, ["owner"]).For("u1")["contracts.client"].View);
        var copy = store.For("u1"); copy["contracts.client"] = new(false, false, false);
        Assert.True(store.For("u1")["contracts.client"].Delete);
    }
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("u1", HttpStatusCode.Forbidden)]
    [InlineData("u2", HttpStatusCode.Forbidden)]
    [InlineData("owner", HttpStatusCode.OK)]
    public async Task OnlyConfiguredAdministratorCanManageRights(string? user, HttpStatusCode expected)
    {
        using var factory = new Factory(); using var client = factory.Client(user);
        using var response = await client.GetAsync("/api/v1/admin/access/");
        Assert.Equal(expected, response.StatusCode);
    }
    [Fact]
    public async Task SavesRequireAdministratorAndNormalizeRightsOnServer()
    {
        using var factory = new Factory(); using var owner = factory.Client("owner");
        var permissions = MemoryAccessStore.Empty(); permissions["contracts.partner"] = new(false, false, true);
        using var saved = await owner.PostAsJsonAsync("/api/v1/admin/access/u1", new { version = 0, permissions });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var u1 = factory.Client("u1");
        var mine = await u1.GetFromJsonAsync<JsonElement>("/api/v1/access/me");
        var rule = mine.GetProperty("permissions").GetProperty("contracts.partner");
        Assert.True(rule.GetProperty("view").GetBoolean());
        Assert.True(rule.GetProperty("delete").GetBoolean());
        Assert.False(rule.GetProperty("edit").GetBoolean());
        Assert.False(mine.GetProperty("isAdministrator").GetBoolean());
        using var stale = await owner.PostAsJsonAsync("/api/v1/admin/access/u1", new { version = 0, permissions });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var denied = await u1.PostAsJsonAsync("/api/v1/admin/access/u2", new { version = 0, permissions });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.All(factory.Store.For("u2").Values, r => Assert.False(r.View));
    }
    [Fact]
    public void InvalidResourcesAndUnknownUsersAreRejected()
    {
        var store = new MemoryAccessStore(Users, ["owner"]);
        Assert.Equal("invalid", store.Save("u1", 0, new()));
        Assert.Equal("missing", store.Save("other", 0, MemoryAccessStore.Empty()));
        Assert.False(store.For("other")["contracts.client"].View);
        Assert.False(store.For("owner")["contracts.client"].Edit);
    }
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("u1", HttpStatusCode.Forbidden)]
    [InlineData("owner", HttpStatusCode.OK)]
    public async Task PrecalculationsRequireTheirOwnViewPermission(string? user, HttpStatusCode expected)
    {
        using var factory = new Factory(); using var client = factory.Client(user);
        using var response = await client.GetAsync("/api/v1/precalculations");
        Assert.Equal(expected, response.StatusCode);
    }
    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=101")]
    [InlineData("sort=Summa%3BDELETE")]
    [InlineData("from=2026-11-16&to=2026-11-01")]
    [InlineData("to=9999-12-31")]
    [InlineData("agreementStatus=unknown")]
    [InlineData("agreementStatus=without&agreement=test")]
    public async Task PrecalculationsRejectInvalidQuery(string query)
    {
        using var factory = new Factory(); using var client = factory.Client("owner");
        using var response = await client.GetAsync("/api/v1/precalculations?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
    [Fact]
    public async Task PrecalculationGrantDoesNotRequireContractAccessAndForwardsQuery()
    {
        using var factory = new Factory(); using var client = factory.Client("u1");
        var permissions = MemoryAccessStore.Empty(); permissions["precalculations"] = new(true, false, false);
        Assert.Equal("ok", factory.Store.Save("u1", 0, permissions));
        using var response = await client.GetAsync("/api/v1/precalculations?page=2&pageSize=10&sort=amountDesc&search=%D0%93%D1%80%D1%83%D0%B7&from=2026-11-01&to=2026-11-16&stationFrom=%20A%26B%20&stationTo=C%2BD&agreement=D%26E&agreementStatus=with");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<PrecalculationPage>();
        Assert.Equal(2, body!.Page); Assert.Equal(10, body.PageSize);
        Assert.Equal(new(2, 10, "Груз", "amountDesc", new(2026, 11, 1), new(2026, 11, 16), "A&B", "C+D", "D&E", "with"), factory.Precalculations.LastQuery);
        Assert.True(response.Headers.Contains("Server-Timing"));
    }
    [Fact]
    public async Task CounterpartyPrecalculationsForwardExactCompanyAndRequireClientAccess()
    {
        using var factory = new Factory(); using var client = factory.Client("u1");
        var companyId = Guid.NewGuid();
        var permissions = MemoryAccessStore.Empty(); permissions["precalculations"] = new(true, false, false);
        Assert.Equal("ok", factory.Store.Save("u1", 0, permissions));
        using var denied = await client.GetAsync($"/api/v1/precalculations?companyId={companyId}");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Null(factory.Precalculations.LastQuery);
        permissions["contracts.client"] = new(true, false, false);
        Assert.Equal("ok", factory.Store.Save("u1", 1, permissions));
        using var response = await client.GetAsync($"/api/v1/precalculations?companyId={companyId}&page=2");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(companyId, factory.Precalculations.LastQuery!.CompanyId);
        Assert.Equal(2, factory.Precalculations.LastQuery.Page);
    }
    [Theory]
    [InlineData(null, "client", HttpStatusCode.Unauthorized)]
    [InlineData("u1", "client", HttpStatusCode.Forbidden)]
    [InlineData("owner", "unknown", HttpStatusCode.BadRequest)]
    public async Task AgreementBalancesEnforceAccess(string? user,string type,HttpStatusCode expected)
    {
        using var factory=new Factory();using var client=factory.Client(user);
        using var response=await client.GetAsync($"/api/v1/agreements/operational-balances?type={type}&ids={FakeContracts.Id}");
        Assert.Equal(expected,response.StatusCode);
    }
    [Fact]
    public async Task AgreementBalancesValidateScopeAndReturnRealStoreValues()
    {
        using var factory=new Factory();using var client=factory.Client("owner");
        using var invalid=await client.GetAsync("/api/v1/agreements/operational-balances?type=client&ids=invalid");
        Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        using var missing=await client.GetAsync($"/api/v1/agreements/operational-balances?type=client&ids={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
        var values=await client.GetFromJsonAsync<List<AgreementBalance>>($"/api/v1/agreements/operational-balances?type=client&ids={FakeContracts.Id},{FakeContracts.Id}");
        var value=Assert.Single(values!);Assert.Equal(-123.45m,value.Balance);Assert.Equal(FakeContracts.Id,value.AgreementId);
        Assert.Equal(value.AsOf.AddDays(-1),value.DebtSince);
    }
    private sealed class FakeAgreementBalances:IAgreementBalanceStore
    {
        public Task<List<AgreementBalance>> ReadAsync(List<Guid> ids,DateOnly asOf,CancellationToken ct)=>
            Task.FromResult(ids.Select(id=>new AgreementBalance(id,asOf,-123.45m,asOf.AddDays(-1),200m,100m)).ToList());
    }
    private sealed class FakePrecalculations : IPrecalculationStore
    {
        public PrecalculationQuery? LastQuery { get; private set; }
        public Task<PrecalculationPage> ReadAsync(PrecalculationQuery query, CancellationToken cancellationToken)
        {
            LastQuery = query;
            return Task.FromResult(new PrecalculationPage([], 0, query.Page, query.PageSize));
        }
    }
    private sealed class Factory(Dictionary<string, string[]>? defaultPermissions = null) : WebApplicationFactory<Program>
    {
        public FakeTransactions Transactions { get; } = new();
        public FakePrecalculations Precalculations { get; } = new();
        public FakeOpeningBalances Opening { get; } = new();
        public FakeMonthlyBalances Monthly { get; } = new();
        public MemoryAccessStore Store { get; } = new(Users, ["owner"], defaultPermissions);
        public HttpClient Client(string? user)
        {
            var client = CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            if (user is not null) client.DefaultRequestHeaders.Add("X-Access-User", user);
            return client;
        }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing"); builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(Store);
                services.AddSingleton<IContractStore, FakeContracts>();
                services.AddSingleton<IPrecalculationStore>(Precalculations);
                services.AddSingleton<ICounterpartyStore, FakeCounterparties>();
                services.AddSingleton<ITransactionStore>(Transactions);
                services.AddSingleton<IOpeningBalanceStore>(Opening);
                services.AddSingleton<IMonthlyBalanceStore>(Monthly);
                services.AddSingleton<IAgreementBalanceStore,FakeAgreementBalances>();
                services.AddAuthentication(o => { o.DefaultAuthenticateScheme = "AccessTest"; o.DefaultChallengeScheme = "AccessTest"; })
                    .AddScheme<AuthenticationSchemeOptions, UserHandler>("AccessTest", _ => { });
            });
        }
    }
    private sealed class UserHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers["X-Access-User"].ToString();
            if (string.IsNullOrEmpty(user)) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user), new Claim("name", user), new Claim(ClaimTypes.NameIdentifier, user)], "AccessTest"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "AccessTest")));
        }
    }
}
