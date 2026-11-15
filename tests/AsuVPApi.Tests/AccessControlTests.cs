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
    private static AccessUser[] Users => [new("u1", "Пользователь 1", "user1"), new("u2", "Пользователь 2", "user2")];
    [Fact]
    public async Task ContractsAreFilteredByPermissionAndRequireKnownType()
    {
        using var factory = new Factory();
        using var anonymous = factory.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/contracts?type=client")).StatusCode);
        using var client = factory.Client("u1");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/contracts?type=client")).StatusCode);
        var permissions = MemoryAccessStore.Empty();
        permissions["contracts.client"] = new(true, false, false);
        factory.Store.Save("u1", 0, permissions);
        var rows = await client.GetFromJsonAsync<ContractRow[]>("/api/v1/contracts?type=client");
        Assert.Equal("client", Assert.Single(rows!).Type);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/contracts?type=partner")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/contracts?type=other")).StatusCode);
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
        var rows = await client.GetFromJsonAsync<ContractRow[]>("/api/v1/contracts?type=client&companyId=" + companyId);
        Assert.Equal(expected, rows!.Length);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/contracts?type=partner&companyId=" + companyId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/contracts?type=client&companyId=invalid")).StatusCode);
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
    private sealed class FakeContracts : IContractStore
    {
        public Task<List<ContractRow>> ReadAsync(string type, CancellationToken cancellationToken) =>
            Task.FromResult(new List<ContractRow> { new(Guid.NewGuid(), "123", null, "Договор", "Заказчик",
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
    private sealed class Factory : WebApplicationFactory<Program>
    {
        public MemoryAccessStore Store { get; } = new(Users, ["owner"]);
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
                services.AddSingleton<ICounterpartyStore, FakeCounterparties>();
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
