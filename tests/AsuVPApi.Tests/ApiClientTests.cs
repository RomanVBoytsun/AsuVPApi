using AsuVPApi.Sample.Contracts;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AsuVPApi.Tests;

// Real JWT middleware and policies, isolated signing key and controlled dependency checks.
// No local Keycloak, database or real secrets are required.
public class ApiIntegrationTests
{
    private const string Issuer = "https://keycloak.test/realms/asuvp";
    private const string Audience = "asu-upper-api";
    private static readonly SymmetricSecurityKey SigningKey = new(
        Encoding.UTF8.GetBytes("integration-tests-only-signing-key-0123456789abcdef"));

    [Fact]
    public async Task Liveness_DoesNotDependOnDatabaseOrKeycloak()
    {
        using var factory = CreateFactory(false, false);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("alive", body.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(true, true, HttpStatusCode.OK, "Healthy")]
    [InlineData(false, true, HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    [InlineData(true, false, HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    [InlineData(false, false, HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    public async Task Readiness_ReportsDependencyFailures(
        bool databaseHealthy, bool keycloakHealthy, HttpStatusCode expectedCode, string expectedStatus)
    {
        using var factory = CreateFactory(databaseHealthy, keycloakHealthy);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(expectedCode, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expectedStatus, json.GetProperty("status").GetString());
        var checks = json.GetProperty("checks");
        Assert.Equal(databaseHealthy ? "Healthy" : "Unhealthy", checks.GetProperty("Postgres_DB").GetString());
        Assert.Equal(keycloakHealthy ? "Healthy" : "Unhealthy", checks.GetProperty("Keycloak_Availability").GetString());
        Assert.DoesNotContain("sensitive-diagnostic", json.ToString());
    }

    [Theory]
    [InlineData("/api/v1/hello", null, HttpStatusCode.Unauthorized)]
    [InlineData("/api/v1/hello", "asu_telemetry_reader", HttpStatusCode.OK)]
    [InlineData("/api/v1/hello", "api_user", HttpStatusCode.Forbidden)]
    [InlineData("/api/v1/hello", "asu_telemetry_writer", HttpStatusCode.Forbidden)]
    [InlineData("/api/v1/hello", "asu_system_client", HttpStatusCode.Forbidden)]
    [InlineData("/api/v1/system-check", null, HttpStatusCode.Unauthorized)]
    [InlineData("/api/v1/system-check", "asu_system_client", HttpStatusCode.OK)]
    [InlineData("/api/v1/system-check", "asu_telemetry_reader", HttpStatusCode.Forbidden)]
    [InlineData("/api/v1/telemetry", null, HttpStatusCode.Unauthorized)]
    [InlineData("/api/v1/telemetry", "asu_system_client", HttpStatusCode.Forbidden)]
    public async Task CurrentEndpoints_EnforceJwtRoles(string path, string? role, HttpStatusCode expected)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        if (role is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(role));
        using var response = await client.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(path.EndsWith("hello") ? "Привет, пользователь !!!" : "Система авторизована",
                json.GetProperty("message").GetString());
            Assert.True(json.GetProperty("timestamp").TryGetDateTimeOffset(out _));
        }
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("signature")]
    [InlineData("malformed-roles")]
    public async Task InvalidJwt_IsRejected(string failure)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("asu_telemetry_reader", failure));
        using var response = await client.GetAsync("/api/v1/hello");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/agreements?type=client")]
    [InlineData("/api/v1/agreements?type=partner")]
    [InlineData("/api/v1/access/me")]
    [InlineData("/api/v1/admin/access/")]
    public async Task ContractEndpointsRequireJwt(string path)
    {
        using var factory = CreateFactory(); using var client = factory.CreateClient();
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ContractPermissionsUseVerifiedJwtSubjectIncludingMappedClaims()
    {
        var store = new MemoryAccessStore([new("test-client", "Пользователь", "test")], ["administrator"]);
        var rules = MemoryAccessStore.Empty(); rules["contracts.client"] = new(true, false, false);
        store.Save("test-client", 0, rules);
        using var factory = CreateFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services => {
            services.AddSingleton(store); services.AddSingleton<IContractStore, JwtTestContracts>();
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken("asu_telemetry_reader"));
        using var allowed = await client.GetAsync("/api/v1/agreements?type=client");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True(allowed.Headers.CacheControl?.NoStore);
        using var denied = await client.GetAsync("/api/v1/agreements?type=partner");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var admin = await client.GetAsync("/api/v1/admin/access/");
        Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
    }

    private sealed class JwtTestContracts : IContractStore
    {
        public Task<List<ContractRow>> ReadAsync(string type, CancellationToken cancellationToken) =>
            Task.FromResult(new List<ContractRow>());
    }
    private static WebApplicationFactory<Program> CreateFactory(bool databaseHealthy = true, bool keycloakHealthy = true)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole());
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Authority = Issuer;
                    options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(options.Configuration);
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidIssuer = Issuer,
                        ValidAudience = Audience,
                        IssuerSigningKey = SigningKey,
                        ValidateIssuer = true,
                        ValidateAudience = true,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        ClockSkew = TimeSpan.Zero
                    };
                });
                services.PostConfigure<HealthCheckServiceOptions>(options =>
                {
                    options.Registrations.Clear();
                    options.Registrations.Add(new HealthCheckRegistration("Postgres_DB",
                        new StubHealthCheck(databaseHealthy), HealthStatus.Unhealthy, null));
                    options.Registrations.Add(new HealthCheckRegistration("Keycloak_Availability",
                        new StubHealthCheck(keycloakHealthy), HealthStatus.Unhealthy, null));
                });
            });
        });

    private static string CreateToken(string role, string? failure = null)
    {
        var now = DateTime.UtcNow;
        var key = failure == "signature"
            ? new SymmetricSecurityKey(Encoding.UTF8.GetBytes("wrong-signature-test-key-0123456789abcdef0123456789")) : SigningKey;
        var token = new JwtSecurityToken(
            issuer: failure == "issuer" ? "https://wrong.test" : Issuer,
            audience: failure == "audience" ? "wrong-audience" : Audience,
            claims: new[]
            {
                new Claim("sub", "test-client"),
                new Claim("realm_access", failure == "malformed-roles" ? "{" : JsonSerializer.Serialize(new { roles = new[] { role } }))
            },
            notBefore: now.AddMinutes(-10),
            expires: failure == "expired" ? now.AddMinutes(-1) : now.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class StubHealthCheck(bool healthy) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(healthy ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("sensitive-diagnostic", new Exception("sensitive-diagnostic")));
    }
}
