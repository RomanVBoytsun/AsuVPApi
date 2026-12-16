using AsuVPApi.Sample.Counterparties;
using AsuVPApi.Sample.Contracts;
using AsuVPApi.Configuration;
using AsuVPApi.Extensions;
using AsuVPApi.Http;
using AsuVPApi.Sample.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using System.Reflection;
using System.Diagnostics;
using Npgsql;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using System.Threading.RateLimiting;

var startupBeganAt = DateTimeOffset.UtcNow;
var startupTimer = Stopwatch.StartNew();
const string migrateDatabase = "--migrate-database";
var builder = WebApplication.CreateBuilder(args.Where(argument => argument != migrateDatabase).ToArray());
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false).AddEnvironmentVariables();
if (args.Contains(migrateDatabase, StringComparer.Ordinal))
{
    var connectionString = builder.Configuration.GetConnectionString("PostgresMigration")
        ?? builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("A PostgreSQL migration connection is required.");
    await ApiDatabaseMigration.ApplyAsync(connectionString);
    return;
}
builder.Services.AddScoped<IContractStore, SqlContractStore>();
builder.Services.AddScoped<IPrecalculationStore, SqlPrecalculationStore>();
builder.Services.AddScoped<ICounterpartyStore, SqlCounterpartyStore>();
builder.Services.AddScoped<ITransactionStore, SqlTransactionStore>();
builder.Services.AddScoped<IOpeningBalanceStore, SqlOpeningBalanceStore>();
builder.Services.AddScoped<IAgreementBalanceStore, SqlAgreementBalanceStore>();
builder.Services.AddScoped<IMonthlyBalanceStore, SqlMonthlyBalanceStore>();
builder.Services.AddSingleton(_ => new MemoryAccessStore(
    builder.Configuration.GetSection("AccessControl:Users").Get<AccessUser[]>() ?? [],
    builder.Configuration.GetSection("AccessControl:AdministratorUserIds").Get<string[]>() ?? [],
    builder.Configuration.GetSection("AccessControl:DefaultPermissions").Get<Dictionary<string, string[]>>(),
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["user1"] = "reviewer",
        ["user2"] = "reviewer",
        ["user3"] = "approver"
    }));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions { AutoReplenishment = true, PermitLimit = 100, QueueLimit = 0, Window = TimeSpan.FromMinutes(1) }));
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

builder.Services.AddDbContext<TelemetryDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

builder.Services.AddHttpClient();
builder.Services.AddHealthChecks()
    .AddCheck<KeycloakHealthCheck>("Keycloak_Availability")
    .AddCheck<SlpHealthCheck>("SLP_DB")
    .AddCheck<FinanceHealthCheck>("ASUVP_RAT_DB")
    .AddDbContextCheck<TelemetryDbContext>("Postgres_DB");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Keycloak:Authority"];
        options.Audience = builder.Configuration["Keycloak:Audience"];
        // HTTPS is the default; local installations can explicitly allow HTTP metadata.
        options.RequireHttpsMetadata = builder.Configuration.GetValue<bool?>("Keycloak:RequireHttpsMetadata")
            ?? !builder.Environment.IsDevelopment();

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var claimsIdentity = context.Principal?.Identity as ClaimsIdentity;
                var realmAccess = context.Principal?.FindFirst("realm_access")?.Value;

                if (claimsIdentity != null && realmAccess != null)
                {
                    try
                    {
                        using var jsonDoc = JsonDocument.Parse(realmAccess);
                        if (jsonDoc.RootElement.TryGetProperty("roles", out var roles) &&
                            roles.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var role in roles.EnumerateArray())
                            {
                                if (role.ValueKind == JsonValueKind.String && role.GetString() is { } roleStr)
                                    claimsIdentity.AddClaim(new Claim(ClaimTypes.Role, roleStr));
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        context.Fail("Invalid realm roles claim.");
                    }
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AccessAdministration", policy => policy.RequireAuthenticatedUser().RequireAssertion(context =>
        context.Resource is HttpContext http && http.RequestServices.GetRequiredService<MemoryAccessStore>().IsAdministrator(context.User)));
    options.AddPolicy("RequireUserAccess", policy => policy.RequireRole("asu_telemetry_reader"));
    options.AddPolicy("TelemetryWrite", policy => policy.RequireAuthenticatedUser().RequireRole("asu_telemetry_writer"));
    options.AddPolicy("SystemClient", policy => policy.RequireAuthenticatedUser().RequireRole("asu_system_client"));
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "АСУ ВП API", Version = "v1", Description = "API обмена телеметрией и проверки авторизации. Для защищённых методов получите JWT в Keycloak и введите его через кнопку Authorize без префикса Bearer. Лимит: 100 запросов в минуту с одного IP-адреса." });
    c.OperationFilter<RussianResponseDescriptions>();
    c.OperationFilter<PrecalculationOperationDescriptions>();
    c.SchemaFilter<PrecalculationSchemaDescriptions>();
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Введите JWT-токен Keycloak (без 'Bearer')",
        Name = "Authorization", In = ParameterLocation.Header, Type = SecuritySchemeType.Http, Scheme = "Bearer"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        { new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }, Array.Empty<string>() }
    });

    // --- ПОДКЛЮЧАЕМ XML-КОММЕНТАРИИ ---
    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath);
    }
});

builder.Services.AddAsuVPApi<DefaultApiClient>(opts =>
{
    opts.BaseAddress = new Uri(builder.Configuration["Asu:Upper:BaseAddress"]!);
    opts.Keycloak = builder.Configuration.GetSection("Asu:Upper:Keycloak").Get<KeycloakOptions>()!;
});

builder.Services.AddSingleton<RateApprovals>();
builder.Services.AddSingleton<ApiJournal>();
var app = builder.Build();

var journal = app.Services.GetRequiredService<ApiJournal>();
app.Use(async (context, next) =>
{
    var startedAt = DateTimeOffset.UtcNow;
    var stopwatch = Stopwatch.StartNew();
    var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
    int? statusCode = null;
    try
    {
        await next(context);
        if (context.Response.StatusCode is >= 500 and <= 599)
            statusCode = context.Response.StatusCode;
    }
    catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
    {
        statusCode = 500;
        throw;
    }
    finally
    {
        if (statusCode.HasValue)
        {
            var requestId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
            await journal.WriteAsync(startedAt, stopwatch.ElapsedMilliseconds, context.Request.Method, route, statusCode, requestId);
        }
    }
});
app.UseExceptionHandler();
app.UseRateLimiter();
if (app.Configuration.GetValue<bool>("Swagger:Enabled") && app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => { c.SwaggerEndpoint("/swagger/v1/swagger.json", "АСУ ВП API v1"); c.RoutePrefix = "swagger"; });
}

app.Use(async (context, next) => {
    if (context.Request.Path.StartsWithSegments("/api/v1/agreements") || context.Request.Path.StartsWithSegments("/api/v1/counterparties") || context.Request.Path.StartsWithSegments("/api/v1/access") || context.Request.Path.StartsWithSegments("/api/v1/admin"))
        context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseAuthentication();
app.UseAuthorization();
app.MapAccessEndpoints();
app.MapRateApprovalEndpoints();
app.MapContractEndpoints();
app.MapPrecalculationEndpoints();
app.MapCounterpartyEndpoints();
app.MapTransactionEndpoints();
app.MapOpeningBalanceEndpoints();
app.MapAgreementBalanceEndpoints();
app.MapMonthlyBalanceEndpoints();

var apiVersion = typeof(Program).Assembly
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
app.MapGet("/health/live", () => Results.Ok(new { status = "alive", version = apiVersion }))
   .WithName("LivenessCheck")
   .WithSummary("Проверка запуска приложения")
   .WithDescription("Возвращает 200 и объект со значением status=alive, если приложение принимает запросы. Не проверяет PostgreSQL и Keycloak. JWT не требуется.")
   .WithTags("Состояние системы")
   .Produces(StatusCodes.Status200OK);

app.MapGet("/health/ready", async (HealthCheckService healthChecks, HttpContext context, CancellationToken ct) =>
   {
       var report = await healthChecks.CheckHealthAsync(ct);
       context.Response.Headers.CacheControl = "no-store, no-cache";
       return Results.Json(new
       {
           status = report.Status.ToString(),
           checks = report.Entries.ToDictionary(entry => entry.Key, entry => entry.Value.Status.ToString())
       }, statusCode: report.Status == HealthStatus.Unhealthy
           ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
   })
   .WithName("HealthCheck")
   .WithSummary("Глубокая проверка работоспособности (Health Check)")
   .WithDescription("Проверяет подключение к PostgreSQL, чтение таблиц SLP и доступность конфигурации Keycloak. Возвращает JSON с общим состоянием status и состояниями зависимостей checks. При отказе зависимости возвращает 503. JWT не требуется. Тексты исключений и параметры подключения в ответ не включаются.")
   .WithTags("Состояние системы")
   .Produces(StatusCodes.Status200OK)
   .Produces(StatusCodes.Status503ServiceUnavailable);

// Password Grant proxy intentionally removed. Operators authenticate directly with the IdP using Authorization Code + PKCE.

app.MapPost("/api/v1/telemetry", async Task<IResult> (TelemetryRecord record, TelemetryDbContext db, CancellationToken ct) =>
{
    // Id is a stable message identifier generated by the sending system before the first attempt.
    if (record.Id == Guid.Empty || string.IsNullOrWhiteSpace(record.MeterId) ||
        record.MeterId.Length > 128 || record.Timestamp == default ||
        !double.IsFinite(record.Value))
        return Results.BadRequest(new { error = "Invalid Id, MeterId, Timestamp or Value." });

    record.MeterId = record.MeterId.Trim();
    record.Timestamp = record.Timestamp.ToUniversalTime();

    var existing = await db.Telemetries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == record.Id, ct);
    if (existing is not null)
        return SameReading(existing, record)
            ? Results.Ok(existing)
            : Results.Conflict(new { error = "Message Id already exists with different data." });

    record.ReceivedAt = DateTimeOffset.UtcNow;
    db.Telemetries.Add(record);
    try
    {
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/telemetry/{record.Id}", record);
    }
    catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
                                      pg.SqlState == PostgresErrorCodes.UniqueViolation)
    {
        // Concurrent identical deliveries may race; DB primary key settles the race.
        db.Entry(record).State = EntityState.Detached;
        existing = await db.Telemetries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == record.Id, ct);
        return existing is not null && SameReading(existing, record)
            ? Results.Ok(existing)
            : Results.Conflict(new { error = "Message Id already exists with different data." });
    }
})
.WithName("SaveTelemetry")
.WithSummary("Сохранение показания телеметрии")
.WithDescription("Принимает JSON с полями id, meterId, timestamp и value. Отправитель формирует непустой id (UUID) один раз и сохраняет его при повторных отправках. meterId — непустой идентификатор прибора длиной до 128 символов; timestamp — время измерения с часовым поясом; value — конечное число. Время приводится к UTC, receivedAt задаётся сервером. Новая запись возвращает 201, повтор с теми же данными — 200, тот же id с другими данными — 409, некорректные данные — 400. Требуется JWT с ролью asu_telemetry_writer.")
.WithTags("Телеметрия")
.Accepts<TelemetryRecord>("application/json")
.Produces<TelemetryRecord>(StatusCodes.Status201Created)
.Produces<TelemetryRecord>(StatusCodes.Status200OK)
.ProducesProblem(StatusCodes.Status409Conflict)
.ProducesProblem(StatusCodes.Status400BadRequest)
.ProducesProblem(StatusCodes.Status401Unauthorized)
.ProducesProblem(StatusCodes.Status403Forbidden)
.RequireAuthorization("TelemetryWrite");

app.MapGet("/api/v1/telemetry", async (TelemetryDbContext db) =>
{
    var items = await db.Telemetries.OrderByDescending(x => x.ReceivedAt).Take(10).ToListAsync();
    return Results.Ok(items);
})
.WithName("GetTelemetry")
.WithSummary("Получение последних 10 записей")
.WithDescription("Возвращает массив из не более чем 10 записей, отсортированных по времени получения сервером (receivedAt) от новых к старым. Если записей нет, возвращает пустой массив. Параметры не требуются. Нужен JWT с ролью asu_telemetry_reader.")
.WithTags("Телеметрия")
.Produces<List<TelemetryRecord>>(StatusCodes.Status200OK)
.ProducesProblem(StatusCodes.Status401Unauthorized)
.ProducesProblem(StatusCodes.Status403Forbidden)
.RequireAuthorization("RequireUserAccess");

app.MapGet("/api/v1/hello", () => Results.Ok(new { Message = "Привет, пользователь !!!", Timestamp = DateTimeOffset.UtcNow }))
   .WithName("HelloUser")
   .WithSummary("Проверка пользовательского доступа")
   .WithDescription("Возвращает приветствие и текущее время сервера в UTC. Параметры не требуются. Нужен JWT с ролью asu_telemetry_reader: без действительного токена возвращает 401, без требуемой роли — 403.")
   .WithTags("Авторизация")
   .Produces(StatusCodes.Status200OK)
   .ProducesProblem(StatusCodes.Status401Unauthorized)
   .ProducesProblem(StatusCodes.Status403Forbidden)
   .RequireAuthorization("RequireUserAccess");

app.MapGet("/api/v1/system-check", () => Results.Ok(new { Message = "Система авторизована", Timestamp = DateTimeOffset.UtcNow }))
   .WithName("SystemCheck")
   .WithSummary("Проверка авторизации M2M")
   .WithDescription("Проверяет доступ сервисного клиента (межсистемный обмен). Возвращает сообщение об успешной авторизации и текущее время сервера в UTC. Параметры не требуются. Нужен JWT с ролью asu_system_client: без действительного токена возвращает 401, без требуемой роли — 403.")
   .WithTags("Авторизация")
   .Produces(StatusCodes.Status200OK)
   .ProducesProblem(StatusCodes.Status401Unauthorized)
   .ProducesProblem(StatusCodes.Status403Forbidden)
   .RequireAuthorization("SystemClient");

static bool SameReading(TelemetryRecord a, TelemetryRecord b) => Program.SameReading(a, b);

app.Lifetime.ApplicationStarted.Register(() =>
{
    var durationMs = startupTimer.ElapsedMilliseconds;
    app.Logger.LogInformation(new EventId(7100, "ApiStartupCompleted"),
        "AsuVPApi startup: {Method};{StartedAt};{DurationMs}",
        "WebApplication.Run", startupBeganAt.ToString("O"), durationMs);
    _ = journal.WriteAsync(startupBeganAt, durationMs, "WebApplication.Run");
});
app.Run();

public partial class Program
{
    public static bool SameReading(TelemetryRecord a, TelemetryRecord b) =>
        a.Id == b.Id && a.MeterId == b.MeterId &&
        a.Timestamp.ToUniversalTime() == b.Timestamp.ToUniversalTime() && a.Value == b.Value;
}

/// <summary>
/// Модель запроса для авторизации.
/// </summary>
/// <param name="Username">Логин пользователя (например, test_user)</param>
/// <param name="Password">Пароль пользователя</param>
public record LoginRequest(
    string Username,
    string Password
);

public class GlobalExceptionHandler : IExceptionHandler
{
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<GlobalExceptionHandler> _logger;
    public GlobalExceptionHandler(IOptions<JsonOptions> jsonOptions, ILogger<GlobalExceptionHandler> logger)
    {
        _jsonOptions = jsonOptions.Value.SerializerOptions;
        _logger = logger;
    }
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (statusCode, title) = exception switch {
            HttpRequestException => (StatusCodes.Status502BadGateway, "Ошибка шлюза"),
            TaskCanceledException => (StatusCodes.Status504GatewayTimeout, "Таймаут"),
            _ => (StatusCodes.Status500InternalServerError, "Ошибка сервера") };
        _logger.LogError(exception, "Unhandled error {TraceId}", httpContext.TraceIdentifier);
        httpContext.Response.StatusCode = statusCode;
        await httpContext.Response.WriteAsJsonAsync(
            new { status = statusCode, title, traceId = httpContext.TraceIdentifier },
            _jsonOptions, cancellationToken);
        return true;
    }
}

public class RussianResponseDescriptions : Swashbuckle.AspNetCore.SwaggerGen.IOperationFilter
{
    public void Apply(OpenApiOperation operation, Swashbuckle.AspNetCore.SwaggerGen.OperationFilterContext context)
    {
        foreach (var response in operation.Responses)
        {
            response.Value.Description = response.Key switch
            {
                "200" => "Запрос выполнен успешно.",
                "201" => "Показание телеметрии сохранено. В заголовке Location указан адрес записи.",
                "400" => "Некорректный JSON или недопустимые значения полей запроса.",
                "401" => "JWT отсутствует, истёк или не прошёл проверку.",
                "403" => "В JWT отсутствует роль, необходимая для вызова метода.",
                "409" => "Запись с указанным id уже существует и содержит другие данные.",
                "503" => "PostgreSQL или Keycloak недоступны.",
                _ => response.Value.Description
            };
        }
    }
}

public class KeycloakHealthCheck : IHealthCheck
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    public KeycloakHealthCheck(IHttpClientFactory httpClientFactory, IConfiguration config) { _httpClientFactory = httpClientFactory; _config = config; }
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var url = $"{_config["Keycloak:Authority"]?.TrimEnd('/')}/.well-known/openid-configuration";
        try { using var res = await _httpClientFactory.CreateClient().GetAsync(url, cancellationToken); return res.IsSuccessStatusCode ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy(); }
        catch (Exception ex) { return HealthCheckResult.Unhealthy("Keycloak недоступен", ex); }
    }
}
