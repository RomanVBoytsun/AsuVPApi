using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.Data.SqlClient;

namespace AsuVPApi.Sample.Contracts;

public record PrecalculationQuery(int Page = 1, int PageSize = 20, string Search = "", string Sort = "newest",
    DateOnly? From = null, DateOnly? To = null, string StationFrom = "", string StationTo = "",
    string Agreement = "", string AgreementStatus = "all", Guid? CompanyId = null);
public record PrecalculationAgreement(Guid AgreementId, string? AgreementNumber, DateTime? AgreementDate, string? AgreementName);
public record PrecalculationRow(Guid Id, DateTime? Date, DateTime CreatedOn, string? StationFrom,
    string? StationTo, string? CountryFrom, string? CountryTo, string? CarKind, string? Freight,
    string? GroupType, string? TransferType, decimal Weight, int Distance, decimal Amount,
    string? Note, int? Status, string? MatrixNumber)
{
    public List<PrecalculationAgreement> Agreements { get; init; } = [];
}
public record PrecalculationPage(List<PrecalculationRow> Items, long TotalCount, int Page, int PageSize);
public interface IPrecalculationStore
{
    Task<PrecalculationPage> ReadAsync(PrecalculationQuery query, CancellationToken cancellationToken);
}

public sealed class SqlPrecalculationStore(IConfiguration configuration) : IPrecalculationStore
{
    public async Task<PrecalculationPage> ReadAsync(PrecalculationQuery query, CancellationToken cancellationToken)
    {
        // The only interpolated SQL fragment is selected from this fixed whitelist.
        var order = query.Sort switch
        {
            "oldest" => "p.CalcDate ASC, p.Id",
            "amountAsc" => "p.Summa ASC, p.Id",
            "amountDesc" => "p.Summa DESC, p.Id",
            _ => "p.CalcDate DESC, p.Id"
        };
        await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        // Resolve matching lookup IDs once; join display names only for the requested page.
        // Temporary tables belong to this connection; SLP tables remain read-only.
        command.CommandText = """
            SELECT p.Id INTO #Matches FROM dbo.Precalculation p
            WHERE p.IsDeleted = 0
                AND (@CompanyId IS NULL OR EXISTS (
                    SELECT 1 FROM dbo.Document2Document link
                    INNER JOIN dbo.Document doc ON doc.Id=link.ParentId AND doc.IsDeleted=0
                    INNER JOIN dbo.Agreement agr ON agr.DocumentId=doc.Id AND agr.IsDeleted=0
                    INNER JOIN dbo.Template tem ON tem.Id=doc.TemplateId AND tem.IsDeleted=0
                    INNER JOIN NSI.Reference ref ON ref.Id=tem.TemplateTypeId AND ref.IsDeleted=0
                        AND ref.CodeS='AGREEMENT-TEO'
                    WHERE link.ChildId=p.Id AND link.IsDeleted=0
                        AND link.ParentType=N'Agreement' AND link.ChildType=N'Precalculation'
                        AND (doc.CustomerCompanyId=@CompanyId OR doc.PerformerCompanyId=@CompanyId)))
                AND (@From IS NULL OR p.CalcDate >= @From)
                AND (@To IS NULL OR p.CalcDate < @To)
                AND (@StationFrom = N'' OR p.StationFromId IN
                    (SELECT Id FROM NSI.Station WHERE Name LIKE @StationFromPattern ESCAPE N'~'))
                AND (@StationTo = N'' OR p.StationToId IN
                    (SELECT Id FROM NSI.Station WHERE Name LIKE @StationToPattern ESCAPE N'~'))
                AND (@Search = N'' OR p.Note LIKE @Pattern ESCAPE N'~'
                    OR p.StationFromId IN (SELECT Id FROM NSI.Station WHERE Name LIKE @Pattern ESCAPE N'~')
                    OR p.StationToId IN (SELECT Id FROM NSI.Station WHERE Name LIKE @Pattern ESCAPE N'~')
                    OR p.FrCustomId IN (SELECT Id FROM NSI.FrCustom WHERE FreightName LIKE @Pattern ESCAPE N'~')
                    OR p.CarKindId IN (SELECT Id FROM NSI.CarKind WHERE Name LIKE @Pattern ESCAPE N'~'))
            OPTION (RECOMPILE);
            IF @AgreementStatus <> 'all' OR @Agreement <> N''
            BEGIN
                SELECT DISTINCT m.Id CalculationId INTO #AgreementMatches
                FROM #Matches m
                INNER JOIN dbo.Document2Document link ON link.ChildId=m.Id AND link.IsDeleted=0
                    AND link.ParentType=N'Agreement' AND link.ChildType=N'Precalculation'
                INNER JOIN dbo.Document doc ON doc.Id=link.ParentId AND doc.IsDeleted=0
                INNER JOIN dbo.Agreement agr ON agr.DocumentId=doc.Id AND agr.IsDeleted=0
                INNER JOIN dbo.Template tem ON tem.Id=doc.TemplateId AND tem.IsDeleted=0
                INNER JOIN NSI.Reference ref ON ref.Id=tem.TemplateTypeId AND ref.IsDeleted=0
                    AND ref.CodeS IN ('AGREEMENT-TEO','AGREEMENT-CARRIER')
                WHERE @Agreement=N'' OR doc.DocNumber LIKE @AgreementPattern ESCAPE N'~'
                    OR (CASE ref.CodeS WHEN 'AGREEMENT-TEO' THEN doc.CustomerName
                        WHEN 'AGREEMENT-CARRIER' THEN doc.PerformerName END) LIKE @AgreementPattern ESCAPE N'~'
                OPTION (RECOMPILE);
                IF @AgreementStatus = 'without'
                    DELETE m FROM #Matches m INNER JOIN #AgreementMatches a ON a.CalculationId=m.Id;
                ELSE
                    DELETE m FROM #Matches m WHERE NOT EXISTS (SELECT 1 FROM #AgreementMatches a WHERE a.CalculationId=m.Id);
            END;
            SELECT COUNT_BIG(*) FROM #Matches;
            SELECT p.* INTO #SelectedPage FROM dbo.Precalculation p INNER JOIN #Matches m ON m.Id=p.Id
            """ + $" ORDER BY {order} OFFSET @Offset ROWS FETCH NEXT @Size ROWS ONLY OPTION (RECOMPILE); " + """
            SELECT p.Id, p.CalcDate, p.CreatedOn, sf.Name, st.Name, cf.Name, ct.Name, ck.Name,
                fr.FreightName, gr.Name, tr.Name, p.CalcWeight, p.Distance, p.Summa, p.Note, p.CalcStatus, matrix.DocNumber
            FROM #SelectedPage p
            LEFT JOIN NSI.Station sf ON sf.Id = p.StationFromId
            LEFT JOIN NSI.Station st ON st.Id = p.StationToId
            LEFT JOIN NSI.Country cf ON cf.Id = p.CountryFromId
            LEFT JOIN NSI.Country ct ON ct.Id = p.CountryToId
            LEFT JOIN NSI.CarKind ck ON ck.Id = p.CarKindId
            LEFT JOIN NSI.FrCustom fr ON fr.Id = p.FrCustomId
            LEFT JOIN NSI.Reference gr ON gr.Id = p.GroupTypeId
            LEFT JOIN NSI.Reference tr ON tr.Id = p.TransferTypeId
            LEFT JOIN dbo.Document matrix ON matrix.Id = p.MatrixId
            """ + $" ORDER BY {order} OPTION (RECOMPILE);" + """
                SELECT DISTINCT p.Id CalculationId, link.ParentId AgreementId INTO #LinkedAgreements
                FROM #SelectedPage p
                INNER JOIN dbo.Document2Document link ON link.ChildId=p.Id AND link.IsDeleted=0
                    AND link.ParentType=N'Agreement' AND link.ChildType=N'Precalculation';
            SELECT link.CalculationId, doc.Id, doc.DocNumber, doc.DocDate,
                CASE ref.CodeS WHEN 'AGREEMENT-TEO' THEN doc.CustomerName
                    WHEN 'AGREEMENT-CARRIER' THEN doc.PerformerName END
            FROM #LinkedAgreements link
            INNER JOIN dbo.Document doc ON doc.Id=link.AgreementId AND doc.IsDeleted=0
            INNER JOIN dbo.Agreement agr ON agr.DocumentId=doc.Id AND agr.IsDeleted=0
            INNER JOIN dbo.Template tem ON tem.Id=doc.TemplateId AND tem.IsDeleted=0
            INNER JOIN NSI.Reference ref ON ref.Id=tem.TemplateTypeId AND ref.IsDeleted=0
                AND ref.CodeS IN ('AGREEMENT-TEO','AGREEMENT-CARRIER')
            ORDER BY link.CalculationId,doc.DocDate DESC,doc.DocNumber,doc.Id;
            """;
        command.Parameters.Add("@CompanyId", SqlDbType.UniqueIdentifier).Value = query.CompanyId is { } companyId ? companyId : DBNull.Value;
        command.Parameters.Add("@From", SqlDbType.Date).Value = query.From is { } from ? from.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        command.Parameters.Add("@To", SqlDbType.DateTime2).Value = query.To is { } to ? to.AddDays(1).ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        command.Parameters.Add("@Search", SqlDbType.NVarChar, 200).Value = query.Search;
        static string Pattern(string value) => "%" + value.Replace("~", "~~").Replace("%", "~%").Replace("_", "~_").Replace("[", "~[") + "%";
        command.Parameters.Add("@Pattern", SqlDbType.NVarChar, 402).Value = Pattern(query.Search);
        command.Parameters.Add("@StationFrom", SqlDbType.NVarChar, 200).Value = query.StationFrom;
        command.Parameters.Add("@StationTo", SqlDbType.NVarChar, 200).Value = query.StationTo;
        command.Parameters.Add("@StationFromPattern", SqlDbType.NVarChar, 402).Value = Pattern(query.StationFrom);
        command.Parameters.Add("@StationToPattern", SqlDbType.NVarChar, 402).Value = Pattern(query.StationTo);
        command.Parameters.Add("@Agreement", SqlDbType.NVarChar, 200).Value = query.Agreement;
        command.Parameters.Add("@AgreementPattern", SqlDbType.NVarChar, 402).Value = Pattern(query.Agreement);
        command.Parameters.Add("@AgreementStatus", SqlDbType.VarChar, 10).Value = query.AgreementStatus;
        command.Parameters.Add("@Offset", SqlDbType.BigInt).Value = (long)(query.Page - 1) * query.PageSize;
        command.Parameters.Add("@Size", SqlDbType.Int).Value = query.PageSize;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var total = reader.GetInt64(0);
        await reader.NextResultAsync(cancellationToken);
        var rows = new List<PrecalculationRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            rows.Add(new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetDateTime(1), reader.GetDateTime(2),
                Text(3), Text(4), Text(5), Text(6), Text(7), Text(8), Text(9), Text(10),
                reader.GetDecimal(11), reader.GetInt32(12), reader.GetDecimal(13), Text(14),
                reader.IsDBNull(15) ? null : reader.GetInt32(15), Text(16)));
        }
        await reader.NextResultAsync(cancellationToken);
        var rowsById = rows.ToDictionary(row => row.Id);
        while (await reader.ReadAsync(cancellationToken))
        {
            rowsById[reader.GetGuid(0)].Agreements.Add(new(reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return new(rows, total, query.Page, query.PageSize);
    }
}

public record StationLookupRow(Guid Id, string? Code6, string Name, string? RailwayShortName, string? CountryName);
public record EtsngLookupRow(Guid Id, string Code6, string Name);
public record GngLookupRow(Guid Id, string Code, string Name);
public record CarKindLookupRow(Guid Id, string Code, string Name);

public static class PrecalculationEndpoints
{
    public static void MapPrecalculationEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/countries", ReadCountriesAsync).RequireAuthorization()
            .WithTags("Тарифный калькулятор").WithSummary("Сокращённые наименования стран SLP")
            .Produces<string[]>().ProducesProblem(503);
        app.MapGet("/api/v1/stations", ReadStationsAsync).RequireAuthorization()
            .WithTags("Тарифный калькулятор").WithSummary("Станции SLP и сокращённые наименования дорог")
            .Produces<StationLookupRow[]>().ProducesProblem(503);
        app.MapGet("/api/v1/etsng", ReadEtsngAsync).RequireAuthorization()
            .WithTags("Тарифный калькулятор").WithSummary("Коды и наименования грузов ЕТСНГ из SLP")
            .Produces<EtsngLookupRow[]>().ProducesProblem(503);
        app.MapGet("/api/v1/gng", ReadGngAsync).RequireAuthorization()
            .WithTags("Тарифный калькулятор").WithSummary("Коды и наименования грузов ГНГ из SLP")
            .Produces<GngLookupRow[]>().ProducesProblem(503);
        app.MapGet("/api/v1/car-kinds", (HttpContext context, MemoryAccessStore access, IConfiguration configuration,
            ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken) =>
            ReadReferenceAsync(context, access, configuration, logger, """
                SELECT Id, Code1, Name FROM NSI.CarKind
                WHERE IsDeleted = 0 AND Code1 = N'95' AND NULLIF(LTRIM(RTRIM(Name)), N'') IS NOT NULL
                ORDER BY Name, Id;
                """, reader => new CarKindLookupRow(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2).Trim()), cancellationToken))
            .RequireAuthorization().WithTags("Тарифный калькулятор").Produces<CarKindLookupRow[]>().ProducesProblem(503);
        app.MapGet("/api/v1/shipment-types", (HttpContext context, MemoryAccessStore access, IConfiguration configuration,
            ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken) =>
            ReadReferenceAsync(context, access, configuration, logger, """
                SELECT LTRIM(RTRIM(Name)) AS Name FROM NSI.vReference
                WHERE MnemoCode = N'SendGroupType' AND IsDeleted = 0 AND NULLIF(LTRIM(RTRIM(Name)), N'') IS NOT NULL
                GROUP BY LTRIM(RTRIM(Name))
                ORDER BY MIN(CodeI), Name;
                """, reader => reader.GetString(0), cancellationToken))
            .RequireAuthorization().WithTags("Тарифный калькулятор").Produces<string[]>().ProducesProblem(503);
        app.MapGet("/api/v1/precalculations", async (int? page, int? pageSize, string? search, string? sort,
            DateOnly? from, DateOnly? to, string? stationFrom, string? stationTo, string? agreement, string? agreementStatus,
            Guid? companyId, HttpContext context, MemoryAccessStore access,
            IPrecalculationStore store, ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken) =>
        {
            var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId is null) return Results.Unauthorized();
            if (!access.For(userId)["precalculations"].View) return Results.Forbid();
            if (companyId.HasValue && !access.For(userId)["contracts.client"].View) return Results.Forbid();
            var query = new PrecalculationQuery(page ?? 1, pageSize ?? 20, search?.Trim() ?? "", sort ?? "newest", from, to,
                stationFrom?.Trim() ?? "", stationTo?.Trim() ?? "", agreement?.Trim() ?? "", agreementStatus ?? "all", companyId);
            if (query.Page < 1 || query.PageSize is < 1 or > 100 || query.Search.Length > 200 || query.StationFrom.Length > 200 || query.StationTo.Length > 200 || query.Agreement.Length > 200 ||
                query.AgreementStatus is not ("all" or "with" or "without") || (query.AgreementStatus == "without" && query.Agreement.Length > 0) ||
                query.Sort is not ("newest" or "oldest" or "amountAsc" or "amountDesc") ||
                (from.HasValue && to.HasValue && from > to) || to == DateOnly.MaxValue)
                return Results.BadRequest(new { message = "Проверьте параметры поиска, страницы и периода." });
            try
            {
                var timer = Stopwatch.StartNew();
                var result = await store.ReadAsync(query, cancellationToken);
                context.Response.Headers["Server-Timing"] = "db;dur=" + timer.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture);
                return Results.Ok(result);
            }
            catch (SqlException exception)
            {
                logger.LogError(exception, "Could not load SLP precalculations");
                return Results.Problem("Не удалось загрузить расчёты из базы SLP.", statusCode: 503);
            }
        }).RequireAuthorization().WithTags("Тарифный калькулятор").WithSummary("Расчёты SLP: поиск, период, сортировка и страницы")
            .Produces<PrecalculationPage>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(503);
    }

    private static async Task<IResult> ReadCountriesAsync(HttpContext context, MemoryAccessStore access,
        IConfiguration configuration, ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken)
    {
        var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Results.Unauthorized();
        if (!access.For(userId)["precalculations"].View) return Results.Forbid();

        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT LTRIM(RTRIM(ShortName)) AS ShortName
                FROM NSI.Country
                WHERE NULLIF(LTRIM(RTRIM(ShortName)), N'') IS NOT NULL
                ORDER BY ShortName;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var names = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
                names.Add(reader.GetString(0));
            return Results.Ok(names);
        }
        catch (SqlException exception)
        {
            logger.LogError(exception, "Could not load SLP countries");
            return Results.Problem("Не удалось загрузить страны из базы SLP.", statusCode: 503);
        }
    }

    private static async Task<IResult> ReadStationsAsync(HttpContext context, MemoryAccessStore access,
        IConfiguration configuration, ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken)
    {
        var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Results.Unauthorized();
        if (!access.For(userId)["precalculations"].View) return Results.Forbid();

        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.Id, s.Code6, s.Name, r.ShortName, COALESCE(NULLIF(LTRIM(RTRIM(c.ShortName)), N''), NULLIF(LTRIM(RTRIM(c.Name)), N''))
                FROM NSI.Station s
                LEFT JOIN NSI.RailWay r ON r.Id = s.RailWayId AND r.IsDeleted = 0
                LEFT JOIN NSI.Country c ON c.Id = s.CountryId
                WHERE s.IsDeleted = 0 AND NULLIF(LTRIM(RTRIM(s.Name)), N'') IS NOT NULL
                ORDER BY s.Name, s.Code6, s.Id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var stations = new List<StationLookupRow>();
            while (await reader.ReadAsync(cancellationToken))
                stations.Add(new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1).Trim(),
                    reader.GetString(2).Trim(), reader.IsDBNull(3) ? null : reader.GetString(3).Trim(),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            return Results.Ok(stations);
        }
        catch (SqlException exception)
        {
            logger.LogError(exception, "Could not load SLP stations");
            return Results.Problem("Не удалось загрузить станции из базы SLP.", statusCode: 503);
        }
    }

    private static async Task<IResult> ReadEtsngAsync(HttpContext context, MemoryAccessStore access,
        IConfiguration configuration, ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken)
    {
        var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Results.Unauthorized();
        if (!access.For(userId)["precalculations"].View) return Results.Forbid();

        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id, Code6, Name
                FROM NSI.FrETSNG
                WHERE IsDeleted = 0
                    AND NULLIF(LTRIM(RTRIM(Code6)), N'') IS NOT NULL
                    AND NULLIF(LTRIM(RTRIM(Name)), N'') IS NOT NULL
                ORDER BY Code6, Name, Id;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var cargo = new List<EtsngLookupRow>();
            while (await reader.ReadAsync(cancellationToken))
                cargo.Add(new(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2).Trim()));
            return Results.Ok(cargo);
        }
        catch (SqlException exception)
        {
            logger.LogError(exception, "Could not load SLP ETSNG cargo");
            return Results.Problem("Не удалось загрузить грузы ЕТСНГ из базы SLP.", statusCode: 503);
        }
    }

    private static async Task<IResult> ReadGngAsync(string? etsngPrefix, HttpContext context, MemoryAccessStore access,
        IConfiguration configuration, ILogger<SqlPrecalculationStore> logger, CancellationToken cancellationToken)
    {
        var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Results.Unauthorized();
        if (!access.For(userId)["precalculations"].View) return Results.Forbid();
        if (etsngPrefix is null || etsngPrefix.Length != 3 || !etsngPrefix.All(char.IsAsciiDigit))
            return Results.BadRequest(new { message = "Укажите первые три цифры кода ЕТСНГ." });

        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id, Code, Name
                FROM NSI.FrGNG
                WHERE IsDeleted = 0
                    AND CHARINDEX(@EtsngPrefix, ETSNG) > 0
                    AND NULLIF(LTRIM(RTRIM(Code)), N'') IS NOT NULL
                    AND NULLIF(LTRIM(RTRIM(Name)), N'') IS NOT NULL
                ORDER BY Code, Name, Id;
                """;
            command.Parameters.Add("@EtsngPrefix", System.Data.SqlDbType.NVarChar, 3).Value = etsngPrefix;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var cargo = new List<GngLookupRow>();
            while (await reader.ReadAsync(cancellationToken))
                cargo.Add(new(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2).Trim()));
            return Results.Ok(cargo);
        }
        catch (SqlException exception)
        {
            logger.LogError(exception, "Could not load SLP GNG cargo");
            return Results.Problem("Не удалось загрузить грузы ГНГ из базы SLP.", statusCode: 503);
        }
    }

    private static async Task<IResult> ReadReferenceAsync<T>(HttpContext context, MemoryAccessStore access,
        IConfiguration configuration, ILogger<SqlPrecalculationStore> logger, string sql,
        Func<SqlDataReader, T> readRow, CancellationToken cancellationToken)
    {
        var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Results.Unauthorized();
        if (!access.For(userId)["precalculations"].View) return Results.Forbid();

        try
        {
            await using var connection = new SqlConnection(configuration.GetConnectionString("SLP"));
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<T>();
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(readRow(reader));
            return Results.Ok(rows);
        }
        catch (SqlException exception)
        {
            logger.LogError(exception, "Could not load SLP reference for {Path}", context.Request.Path);
            return Results.Problem("Не удалось загрузить справочник из базы SLP.", statusCode: 503);
        }
    }
}
