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
    public void DefaultRateApproversAreRestoredInANewStore()
    {
        AccessUser[] users = [.. Users, new("u3", "User3", "user3"), new("u4", "User4", "user4")];
        var defaults = new Dictionary<string, string> { ["user1"] = "reviewer", ["user2"] = "reviewer", ["user3"] = "approver" };
        var store = new MemoryAccessStore(users, [], defaultApproverRoles: defaults);
        Assert.Equal("ok", store.SaveApprovers(1, [new("u4", "approver")]));
        var restarted = new MemoryAccessStore(users, [], defaultApproverRoles: defaults);
        Assert.Equal(new[] { ("user1", "reviewer"), ("user2", "reviewer"), ("user3", "approver") },
            restarted.Approvers().Select(item => (item.User.Username, item.Role)).ToArray());
    }

    [Fact]
    public void CalculationApproversAllowMultipleReviewersAndOnlyOneApprover()
    {
        var store = new MemoryAccessStore([.. Users, new("u3", "User 3", "user3"), new("u4", "User 4", "user4")], []);
        Assert.Equal("invalid", store.SaveApprovers(0, [new("unknown", "reviewer")]));
        Assert.Equal("invalid", store.SaveApprovers(0, [new("u1", "other")]));
        Assert.Equal("invalid", store.SaveApprovers(0, [new("u1", "reviewer"), new("u1", "approver")]));
        Assert.Equal("invalid", store.SaveApprovers(0, [new("u3", "approver"), new("u4", "approver")]));
        Assert.Equal("ok", store.SaveApprovers(0, [new("u1", "reviewer"), new("u2", "reviewer"), new("u3", "approver")]));
        Assert.Equal("conflict", store.SaveApprovers(0, []));
        Assert.Equal("ok", store.SaveApprovers(1, [new("u1", "reviewer"), new("u2", "reviewer"), new("u4", "approver")]));
    }

    [Fact]
    public async Task RateApprovalNotifiesEveryUserListedOnTheCard()
    {
        using var factory = new Factory(DefaultPermissions, [.. Users, new("u3", "User3", "user3"), new("u4", "User4", "user4")]);
        using var author = factory.Client("owner");
        Assert.Equal("ok", factory.Store.SaveApprovers(0, [
            new("u1", "reviewer"), new("u2", "reviewer"), new("u3", "reviewer"), new("u4", "approver")
        ]));
        var id = Guid.NewGuid();
        var card = new { id, weight = "50", discountPercent = "4,0", calculationDate = "2026-11-19", calculation = new { number = 123456, baseTariff = 1000 } };
        using var submitted = await author.PostAsJsonAsync($"/api/v1/rate-approvals/{id}", card);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var review = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        var recipients = review.GetProperty("participants").EnumerateArray()
            .Select(item => item.GetProperty("user").GetProperty("id").GetString()!).ToArray();
        Assert.Equal(new[] { "u1", "u2", "u3" }, recipients);
        const string notices = "/api/v1/rate-approvals/notices";
        using (var first = factory.Client(recipients[0]))
        {
            var notice = Assert.Single((await first.GetFromJsonAsync<JsonElement>(notices)).EnumerateArray());
            Assert.Equal(id, notice.GetProperty("id").GetGuid());
            Assert.False(notice.GetProperty("read").GetBoolean());
            using var marked = await first.PostAsJsonAsync($"{notices}/{id}", new { });
            Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
        }
        foreach (var recipient in recipients.Skip(1))
        {
            using var reviewer = factory.Client(recipient);
            var notice = Assert.Single((await reviewer.GetFromJsonAsync<JsonElement>(notices)).EnumerateArray());
            Assert.Equal(id, notice.GetProperty("id").GetGuid());
            Assert.False(notice.GetProperty("read").GetBoolean());
        }
        using var approver = factory.Client("u4");
        Assert.Empty((await approver.GetFromJsonAsync<JsonElement>(notices)).EnumerateArray());
    }

    [Fact]
    public async Task RateApprovalRegisterExposesTripParametersAndPublicPricesToOtherUsers()
    {
        using var factory = new Factory(DefaultPermissions);
        using var author = factory.Client("owner");
        using var reader = factory.Client("u1");
        using var approver = factory.Client("u2");
        Assert.Equal("ok", factory.Store.SaveApprovers(0, [new("u2", "approver")]));
        var id = Guid.NewGuid();
        var route = $"/api/v1/rate-approvals/{id}";
        const string register = "/api/v1/rate-approvals/register";
        using var draft = await author.PostAsJsonAsync(route + "/draft", new { id, calculation = (object?)null });
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        var own = await author.GetFromJsonAsync<JsonElement>(register);
        Assert.NotEqual(Guid.Empty, own.GetProperty("generation").GetGuid());
        Assert.Equal(id, own.GetProperty("rows")[0].GetProperty("card").GetProperty("id").GetGuid());
        var card = new { id, weight = "50", discountPercent = "5,0", calculationDate = "2026-11-19",
            stationFrom = new { name = "Кавказская", code6 = "520009", internalNote = "private" },
            directPortTransfer = true, calculation = new { number = 123456, baseTariff = 1000 } };
        using var saved = await author.PostAsJsonAsync(route + "/draft", card);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var submitted = await author.PostAsJsonAsync(route, card);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var readRegister = await reader.GetFromJsonAsync<JsonElement>(register);
        Assert.Equal(own.GetProperty("generation").GetGuid(), readRegister.GetProperty("generation").GetGuid());
        var before = readRegister.GetProperty("rows")[0];
        Assert.False(before.TryGetProperty("card", out _));
        var parameters = before.GetProperty("preview").GetProperty("parameters");
        Assert.Equal("520009", parameters.GetProperty("stationFrom").GetProperty("code6").GetString());
        Assert.True(parameters.GetProperty("directPortTransfer").GetBoolean());
        Assert.False(parameters.TryGetProperty("discountPercent", out _));
        Assert.False(parameters.GetProperty("stationFrom").TryGetProperty("internalNote", out _));
        Assert.Equal("100000", before.GetProperty("preview").GetProperty("tariff").GetString());
        Assert.Equal("5000000", before.GetProperty("preview").GetProperty("cost").GetString());
        using var fullCard = await reader.GetAsync(route);
        Assert.Equal(HttpStatusCode.NotFound, fullCard.StatusCode);
        using var attemptedEdit = await reader.PostAsJsonAsync(route + "/draft", card);
        Assert.Equal(HttpStatusCode.Conflict, attemptedEdit.StatusCode);
        using var approved = await approver.PostAsJsonAsync(route + "/decision", new { action = "approve" });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var after = (await reader.GetFromJsonAsync<JsonElement>(register)).GetProperty("rows")[0];
        Assert.Equal("95000", after.GetProperty("preview").GetProperty("tariff").GetString());
        Assert.Equal("4750000", after.GetProperty("preview").GetProperty("cost").GetString());
        using var recalculate = await author.PostAsJsonAsync(route + "/withdraw", new { });
        Assert.Equal(HttpStatusCode.Conflict, recalculate.StatusCode);
    }

    [Fact]
    public async Task FinalApproverReceivesCardOnlyAfterReviewersApprove()
    {
        using var factory = new Factory(DefaultPermissions);
        using var author = factory.Client("owner");
        using var reviewer = factory.Client("u1");
        using var approver = factory.Client("u2");
        Assert.Equal("ok", factory.Store.SaveApprovers(0, [new("u1", "reviewer"), new("u2", "approver")]));
        var id = Guid.NewGuid();
        var route = $"/api/v1/rate-approvals/{id}";
        var card = new { id, weight = "50", discountPercent = "5,0", calculationDate = "2026-11-19", calculation = new { number = 123456, baseTariff = 1000 } };
        using var submitted = await author.PostAsJsonAsync(route, card);
        var initial = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("pending", initial.GetProperty("status").GetString());
        Assert.Single(initial.GetProperty("participants").EnumerateArray());
        var sentAt = initial.GetProperty("participants")[0].GetProperty("sentAt").GetDateTimeOffset();
        Assert.False(initial.GetProperty("participants")[0].TryGetProperty("statusChangedAt", out _));
        Assert.Empty((await approver.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices")).EnumerateArray());
        using var premature = await approver.GetAsync(route);
        Assert.Equal(HttpStatusCode.NotFound, premature.StatusCode);
        using var reviewed = await reviewer.PostAsJsonAsync(route + "/decision", new { action = "approve" });
        Assert.Equal("awaiting-approval", (await reviewed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Single((await approver.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices")).EnumerateArray());
        var approverCard = await approver.GetFromJsonAsync<JsonElement>(route);
        var reviewerRow = Assert.Single(approverCard.GetProperty("participants").EnumerateArray());
        Assert.Equal("reviewer", reviewerRow.GetProperty("role").GetString());
        Assert.Equal(sentAt, reviewerRow.GetProperty("sentAt").GetDateTimeOffset());
        Assert.True(reviewerRow.GetProperty("statusChangedAt").GetDateTimeOffset() >= sentAt);
        using var authorized = await approver.PostAsJsonAsync(route + "/decision", new { action = "approve" });
        Assert.Equal("authorized", (await authorized.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        var reviewerNotice = (await reviewer.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices"))[0];
        Assert.Equal("approved", reviewerNotice.GetProperty("status").GetString());
        Assert.Equal("authorized", reviewerNotice.GetProperty("calculationStatus").GetString());
        using var recalled = await reviewer.PostAsJsonAsync(route + "/decision", new { action = "recall" });
        Assert.Equal("pending", (await recalled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Empty((await approver.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices")).EnumerateArray());
    }

    [Fact]
    public async Task RateApprovalNotifiesAssignedUsersAndRestrictsDecisions()
    {
        using var factory = new Factory(DefaultPermissions);
        using var author = factory.Client("owner");
        using var unreadReviewer = factory.Client("u1");
        using var reviewer = factory.Client("u2");
        using var outsider = factory.Client("other");
        Assert.Equal("ok", factory.Store.SaveApprovers(0, [new("u2", "reviewer"), new("u1", "reviewer")]));
        var id = Guid.NewGuid();
        var route = $"/api/v1/rate-approvals/{id}";
        var card = new { id, weight = "50", discountPercent = "5,0", calculationDate = "2026-11-19", calculation = new { number = 123456, baseTariff = 1000 } };
        using var submitted = await author.PostAsJsonAsync(route, card);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var notices = await reviewer.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices");
        Assert.Equal(id, notices[0].GetProperty("id").GetGuid());
        using var read = await reviewer.PostAsJsonAsync($"/api/v1/rate-approvals/notices/{id}", new { });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var denied = await outsider.GetAsync(route);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var foreignDecision = await outsider.PostAsJsonAsync(route + "/decision", new { action = "approve" });
        Assert.Equal(HttpStatusCode.Conflict, foreignDecision.StatusCode);
        using var approved = await reviewer.PostAsJsonAsync(route + "/decision", new { action = "approve" });
        Assert.Equal("approved", (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("myStatus").GetString());
        const string noticePath = "/api/v1/rate-approvals/notices";
        var decisionNotice = Assert.Single((await author.GetFromJsonAsync<JsonElement>(noticePath)).EnumerateArray());
        Assert.Equal(id, decisionNotice.GetProperty("calculationId").GetGuid());
        Assert.Equal("approved", decisionNotice.GetProperty("status").GetString());
        Assert.False(decisionNotice.GetProperty("read").GetBoolean());
        using var rejectApproved = await reviewer.PostAsJsonAsync(route + "/decision", new { action = "reject" });
        Assert.Equal(HttpStatusCode.Conflict, rejectApproved.StatusCode);
        using var recalled = await reviewer.PostAsJsonAsync(route + "/decision", new { action = "recall" });
        Assert.Equal("pending", (await recalled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("myStatus").GetString());
        var recallNotice = Assert.Single((await author.GetFromJsonAsync<JsonElement>(noticePath)).EnumerateArray());
        Assert.Equal("pending", recallNotice.GetProperty("status").GetString());
        using var markedDecision = await author.PostAsJsonAsync($"{noticePath}/{recallNotice.GetProperty("id").GetGuid()}", new { });
        Assert.Equal(HttpStatusCode.OK, markedDecision.StatusCode);
        Assert.True((await author.GetFromJsonAsync<JsonElement>(noticePath))[0].GetProperty("read").GetBoolean());
        var reviewerNotices = await reviewer.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices");
        Assert.True(reviewerNotices[0].GetProperty("read").GetBoolean());
        Assert.False(reviewerNotices[0].GetProperty("cancelled").GetBoolean());
        var unreadNotices = await unreadReviewer.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices");
        Assert.False(unreadNotices[0].GetProperty("read").GetBoolean());
        Assert.True(unreadNotices[0].GetProperty("cancelled").GetBoolean());
        using var rejected = await reviewer.PostAsJsonAsync(route + "/decision", new { action = "reject" });
        Assert.Equal("rejected", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("myStatus").GetString());
    }

    [Theory]
    [InlineData("reviewer", "approver", "awaiting-approval", "authorized")]
    [InlineData("approver", "reviewer", "pending", "authorized")]
    [InlineData("reviewer", null, "approved", "approved")]
    [InlineData("approver", null, "authorized", "authorized")]
    public async Task RateApprovalCountsAuthorAutomatically(string authorRole, string? otherRole, string initialStatus, string finalStatus)
    {
        using var factory = new Factory(DefaultPermissions);
        using var author = factory.Client("u1");
        using var other = factory.Client("u2");
        ApproverAssignment?[] assignments = otherRole is null
            ? [new("u1", authorRole)]
            : [new("u1", authorRole), new("u2", otherRole)];
        Assert.Equal("ok", factory.Store.SaveApprovers(0, assignments));
        var id = Guid.NewGuid();
        var route = $"/api/v1/rate-approvals/{id}";
        var card = new { id, weight = "50", discountPercent = "5,0", calculationDate = "2026-11-19", calculation = new { number = 123456, baseTariff = 1000 } };
        using var submitted = await author.PostAsJsonAsync(route, card);
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var initial = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(initialStatus, initial.GetProperty("status").GetString());
        Assert.False(initial.TryGetProperty("myStatus", out _));
        Assert.Equal(otherRole is null ? 0 : 1, initial.GetProperty("participants").GetArrayLength());
        Assert.Empty((await author.GetFromJsonAsync<JsonElement>("/api/v1/rate-approvals/notices")).EnumerateArray());
        if (otherRole is null)
        {
            using var recalculated = await author.PostAsJsonAsync(route + "/withdraw", new { });
            Assert.Equal(initialStatus == "authorized" ? HttpStatusCode.Conflict : HttpStatusCode.OK, recalculated.StatusCode);
            return;
        }
        using var approved = await other.PostAsJsonAsync(route + "/decision", new { action = "approve" });
        Assert.Equal(finalStatus, (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }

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
    private sealed class Factory(Dictionary<string, string[]>? defaultPermissions = null, AccessUser[]? knownUsers = null) : WebApplicationFactory<Program>
    {
        public FakeTransactions Transactions { get; } = new();
        public FakePrecalculations Precalculations { get; } = new();
        public FakeOpeningBalances Opening { get; } = new();
        public FakeMonthlyBalances Monthly { get; } = new();
        public MemoryAccessStore Store { get; } = new(knownUsers ?? Users, ["owner"], defaultPermissions);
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
