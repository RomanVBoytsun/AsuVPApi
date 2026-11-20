using System.Security.Claims;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AsuVPApi.Sample.Contracts;

public sealed class RateApprovals
{
    public Guid Generation { get; } = Guid.NewGuid();
    private readonly object gate = new();
    private readonly Dictionary<Guid, Review> reviews = new();
    private readonly Dictionary<Guid, RegisterCard> register = new();
    private readonly HashSet<(Guid Id, string User)> readNotices = new();
    private readonly HashSet<(Guid Id, string User)> cancelledNotices = new();
    private readonly Dictionary<Guid, DecisionNotice> decisionNotices = new();
    private record DecisionNotice(Guid Id, Guid CalculationId, string Owner, string Actor, string Role,
        string Status, DateTimeOffset CreatedAt, bool Read = false);

    public record Participant(AccessUser User, string Role, string Status, DateTimeOffset? SentAt, DateTimeOffset? StatusChangedAt = null);
    public record RegisterCard(Guid Id, string Owner, Guid? CompanyId, JsonElement Card);
    public record Review(Guid Id, string Owner, JsonElement Card, DateTimeOffset CreatedAt, Participant[] Participants, bool AuthorIsApprover)
    {
        public IEnumerable<Participant> ActiveParticipants => Participants.Where(item => item.Status != "waiting");

        public string Status => Participants.Any(item => item.Status == "rejected") ? "rejected"
            : Participants.Any(item => item.Role == "reviewer" && item.Status != "approved") ? "pending"
            : Participants.FirstOrDefault(item => item.Role == "approver")?.Status switch
            {
                "pending" => "awaiting-approval",
                "approved" => "authorized",
                _ => AuthorIsApprover ? "authorized" : "approved"
            };
    }

    private static Participant? ActiveParticipant(Review review, string user) =>
        review.ActiveParticipants.FirstOrDefault(item => item.User.Id == user);

    public bool SaveCard(Guid id, string owner, Guid? companyId, JsonElement card)
    {
        lock (gate)
        {
            if (reviews.ContainsKey(id) || (register.TryGetValue(id, out var existing) && existing.Owner != owner))
                return false;
            register[id] = new(id, owner, companyId, card.Clone());
            return true;
        }
    }

    public object[] Register(string user, Guid? companyId)
    {
        lock (gate)
        {
            return register.Values.Where(item => item.CompanyId == companyId).Reverse().Select(item =>
            {
                reviews.TryGetValue(item.Id, out var review);
                var status = review?.Status ?? "unsubmitted";
                if (item.Owner == user) return (object)new { item.Id, status, card = item.Card };
                return new { item.Id, status, preview = Preview(item.Card, status == "authorized") };
            }).ToArray();
        }
    }

    private static string? Text(JsonElement data, string property) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Station(JsonElement card, string name) =>
        card.TryGetProperty(name, out var station) ? Text(station, "name") : null;

    private static Dictionary<string, string?>? Lookup(JsonElement card, string name, params string[] fields) =>
        card.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? fields.ToDictionary(field => field, field => Text(value, field))
            : null;

    private static bool Flag(JsonElement card, string name) =>
        card.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static object Preview(JsonElement card, bool authorized)
    {
        int? number = null;
        string? tariff = null;
        string? cost = null;
        if (card.TryGetProperty("calculation", out var calculation) && calculation.ValueKind == JsonValueKind.Object &&
            calculation.TryGetProperty("number", out var numberValue) && numberValue.TryGetInt32(out var calculationNumber) &&
            calculation.TryGetProperty("baseTariff", out var baseValue) && baseValue.TryGetInt32(out var baseTariff))
        {
            number = calculationNumber;
            var tariffKopecks = (BigInteger)baseTariff * 100;
            if (authorized && decimal.TryParse(Text(card, "discountPercent")?.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var discount))
                tariffKopecks -= (tariffKopecks * (int)(discount * 10) + 500) / 1000;
            tariff = tariffKopecks.ToString(CultureInfo.InvariantCulture);
            if (BigInteger.TryParse(Text(card, "weight"), NumberStyles.None, CultureInfo.InvariantCulture, out var weight))
                cost = (tariffKopecks * weight).ToString(CultureInfo.InvariantCulture);
        }
        return new
        {
            number, stationFrom = Station(card, "stationFrom"), stationTo = Station(card, "stationTo"), tariff, cost,
            parameters = new
            {
                agreement = Lookup(card, "agreement", "id", "type", "name", "number"),
                calculationDate = Text(card, "calculationDate"),
                stationFrom = Lookup(card, "stationFrom", "id", "code6", "name", "railwayShortName", "countryName"),
                stationTo = Lookup(card, "stationTo", "id", "code6", "name", "railwayShortName", "countryName"),
                countryFrom = Text(card, "countryFrom"), countryTo = Text(card, "countryTo"),
                etsng = Lookup(card, "etsng", "id", "code6", "name"),
                gng = Lookup(card, "gng", "id", "code", "name"),
                carKind = Lookup(card, "carKind", "id", "code", "name"),
                shipmentType = Text(card, "shipmentType"),
                weight = Text(card, "weight"), wagonCount = Text(card, "wagonCount"), extraWagonDays = Text(card, "extraWagonDays"),
                directPortTransfer = Flag(card, "directPortTransfer"),
                contractorPaysLoadedTrip = Flag(card, "contractorPaysLoadedTrip"),
                contractorPaysEmptyTrip = Flag(card, "contractorPaysEmptyTrip")
            }
        };
    }

    public Review? Start(Guid id, string owner, Guid? companyId, JsonElement card, CalculationApprover[] approvers)
    {
        lock (gate)
        {
            if (reviews.TryGetValue(id, out var existing)) return existing.Owner == owner ? existing : null;
            if (register.TryGetValue(id, out var registered) && registered.Owner != owner) return null;
            var assigned = approvers.Where(item => item.User.Id != owner).ToArray();
            var hasReviewers = assigned.Any(item => item.Role == "reviewer");
            var now = DateTimeOffset.UtcNow;
            var review = new Review(id, owner, card.Clone(), now,
                assigned.Select(item =>
                {
                    var waiting = item.Role == "approver" && hasReviewers;
                    return new Participant(item.User, item.Role, waiting ? "waiting" : "pending", waiting ? null : now);
                }).ToArray(),
                approvers.Any(item => item.User.Id == owner && item.Role == "approver"));
            reviews.Add(id, review);
            register[id] = new(id, owner, companyId, review.Card);
            return review;
        }
    }

    public Review? Find(Guid id, string user)
    {
        lock (gate)
            return reviews.TryGetValue(id, out var review) &&
                (review.Owner == user || ActiveParticipant(review, user) is not null) ? review : null;
    }

    public object[] Statuses(string user)
    {
        lock (gate) return reviews.Values.Where(review => review.Owner == user)
            .Select(review => (object)new { review.Id, review.Status }).ToArray();
    }

    public object[] Notices(string user)
    {
        lock (gate)
            return reviews.Values.Where(review => ActiveParticipant(review, user) is not null)
                .OrderByDescending(review => review.CreatedAt)
                .Select(review => (object)new
                {
                    review.Id,
                    review.CreatedAt,
                    status = ActiveParticipant(review, user)!.Status,
                    calculationStatus = review.Status,
                    role = ActiveParticipant(review, user)!.Role,
                    read = readNotices.Contains((review.Id, user)),
                    cancelled = cancelledNotices.Contains((review.Id, user))
                }).Concat(decisionNotices.Values.Where(notice => notice.Owner == user)
                    .Select(notice => (object)new
                    {
                        notice.Id, notice.CalculationId, notice.Actor, notice.Role, notice.Status, notice.CreatedAt, notice.Read
                    })).ToArray();
    }

    public void MarkRead(string user, Guid id)
    {
        lock (gate)
        {
            foreach (var review in reviews.Values.Where(review => (id == Guid.Empty || review.Id == id) &&
                ActiveParticipant(review, user) is not null && !cancelledNotices.Contains((review.Id, user))))
                readNotices.Add((review.Id, user));
            foreach (var notice in decisionNotices.Values.Where(notice => notice.Owner == user && !notice.Read &&
                (id == Guid.Empty || notice.Id == id)).ToArray())
                decisionNotices[notice.Id] = notice with { Read = true };
        }
    }

    public Review? Decide(Guid id, string user, string? decision)
    {
        lock (gate)
        {
            if (!reviews.TryGetValue(id, out var review)) return null;
            var participant = ActiveParticipant(review, user);
            var status = (participant?.Status, decision) switch
            {
                ("pending", "approve") => "approved",
                ("pending", "reject") => "rejected",
                ("approved", "recall") => "pending",
                _ => null
            };
            if (status is null) return null;
            if (decision == "recall")
            {
                RemoveDecisionNotices(id, unreadOnly: true);
                foreach (var recipient in review.ActiveParticipants)
                {
                    var notice = (id, recipient.User.Id);
                    if (!readNotices.Contains(notice)) cancelledNotices.Add(notice);
                }
            }
            var now = DateTimeOffset.UtcNow;
            var updated = review.Participants.Select(item =>
                item.User.Id == user ? item with { Status = status, StatusChangedAt = now } : item).ToArray();
            var approverIndex = Array.FindIndex(updated, item => item.Role == "approver");
            if (approverIndex >= 0 && participant!.Role == "reviewer")
            {
                var approver = updated[approverIndex];
                var ready = updated.All(item => item.Role != "reviewer" || item.Status == "approved");
                if (!ready) updated[approverIndex] = approver with { Status = "waiting", SentAt = null, StatusChangedAt = null };
                else if (approver.Status == "waiting")
                {
                    updated[approverIndex] = approver with { Status = "pending", SentAt = now };
                    readNotices.Remove((id, approver.User.Id));
                    cancelledNotices.Remove((id, approver.User.Id));
                }
            }
            review = review with { Participants = updated };
            reviews[id] = review;
            var noticeId = Guid.NewGuid();
            decisionNotices.Add(noticeId, new(noticeId, id, review.Owner, participant!.User.Name,
                participant.Role, status, DateTimeOffset.UtcNow));
            return review;
        }
    }

    public bool Withdraw(Guid id, string user)
    {
        lock (gate)
        {
            if (!reviews.TryGetValue(id, out var review) || review.Owner != user ||
                review.Status == "authorized") return false;
            reviews.Remove(id);
            readNotices.RemoveWhere(item => item.Id == id);
            cancelledNotices.RemoveWhere(item => item.Id == id);
            RemoveDecisionNotices(id, unreadOnly: false);
            return true;
        }
    }

    private void RemoveDecisionNotices(Guid calculationId, bool unreadOnly)
    {
        foreach (var notice in decisionNotices.Values.Where(notice => notice.CalculationId == calculationId &&
            (!unreadOnly || !notice.Read)).ToArray())
            decisionNotices.Remove(notice.Id);
    }
}

public static class RateApprovalEndpoints
{
    private static string? UserId(HttpContext context) =>
        context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);

    private static bool CanReadRegister(MemoryAccessStore access, string user, Guid? companyId)
    {
        var permissions = access.For(user);
        return permissions["precalculations"].View && (companyId is null || permissions["contracts.client"].View);
    }

    private static bool CardIdentity(JsonElement card, Guid id, out Guid? companyId)
    {
        companyId = null;
        if (id == Guid.Empty || card.ValueKind != JsonValueKind.Object ||
            !card.TryGetProperty("id", out var cardId) || cardId.ValueKind != JsonValueKind.String ||
            !cardId.TryGetGuid(out var parsedId) || parsedId != id) return false;
        if (!card.TryGetProperty("companyId", out var company) || company.ValueKind == JsonValueKind.Null) return true;
        if (company.ValueKind != JsonValueKind.String || !company.TryGetGuid(out var parsedCompany)) return false;
        companyId = parsedCompany;
        return true;
    }

    private static object View(RateApprovals.Review review, string user) => new
    {
        review.Id,
        review.Card,
        review.Status,
        myStatus = review.Participants.FirstOrDefault(item => item.User.Id == user)?.Status,
        myRole = review.Participants.FirstOrDefault(item => item.User.Id == user)?.Role,
        participants = review.Owner == user ? review.ActiveParticipants.ToArray()
            : review.ActiveParticipants.Any(item => item.User.Id == user && item.Role == "approver")
                ? review.ActiveParticipants.Where(item => item.Role == "reviewer").ToArray() : []
    };

    public static void MapRateApprovalEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/rate-approvals").RequireAuthorization();
        group.MapGet("/register", (Guid? companyId, HttpContext context, MemoryAccessStore access, RateApprovals store) =>
        {
            if (UserId(context) is not { } user) return Results.Unauthorized();
            return CanReadRegister(access, user, companyId)
                ? Results.Ok(new { store.Generation, rows = store.Register(user, companyId) }) : Results.Forbid();
        });
        group.MapPost("/{id:guid}/draft", (Guid id, JsonElement card, HttpContext context, MemoryAccessStore access, RateApprovals store) =>
        {
            if (UserId(context) is not { } user) return Results.Unauthorized();
            if (!CardIdentity(card, id, out var companyId) || card.GetRawText().Length > 16 * 1024 ||
                !card.TryGetProperty("calculation", out var calculation) ||
                (calculation.ValueKind != JsonValueKind.Null && (calculation.ValueKind != JsonValueKind.Object ||
                    !calculation.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number ||
                    !number.TryGetInt32(out var numberValue) || numberValue <= 0 ||
                    !calculation.TryGetProperty("baseTariff", out var tariff) || tariff.ValueKind != JsonValueKind.Number ||
                    !tariff.TryGetInt32(out var tariffValue) || tariffValue <= 0)))
                return Results.BadRequest();
            if (!CanReadRegister(access, user, companyId)) return Results.Forbid();
            return store.SaveCard(id, user, companyId, card) ? Results.Ok(new { success = true }) : Results.Conflict();
        });
        group.MapGet("/statuses", (HttpContext context, RateApprovals store) =>
            UserId(context) is { } user ? Results.Ok(store.Statuses(user)) : Results.Unauthorized());
        group.MapGet("/notices", (HttpContext context, RateApprovals store) =>
            UserId(context) is { } user ? Results.Ok(store.Notices(user)) : Results.Unauthorized());
        group.MapPost("/notices/{id:guid}", (Guid id, HttpContext context, RateApprovals store) =>
        {
            if (UserId(context) is not { } user) return Results.Unauthorized();
            store.MarkRead(user, id);
            return Results.Ok(new { success = true });
        });
        group.MapGet("/{id:guid}", (Guid id, HttpContext context, RateApprovals store) =>
            UserId(context) is { } user && store.Find(id, user) is { } review
                ? Results.Ok(View(review, user)) : Results.NotFound());
        group.MapPost("/{id:guid}", (Guid id, JsonElement card, HttpContext context, MemoryAccessStore access, RateApprovals store) =>
        {
            if (UserId(context) is not { } user) return Results.Unauthorized();
            if (!CardIdentity(card, id, out var companyId) || card.GetRawText().Length > 16 * 1024 ||
                !card.TryGetProperty("weight", out var weight) || weight.ValueKind != JsonValueKind.String || !Regex.IsMatch(weight.GetString()!, @"^[1-9][0-9]{0,20}$") ||
                !card.TryGetProperty("discountPercent", out var percent) ||
                percent.ValueKind != JsonValueKind.String || !Regex.IsMatch(percent.GetString()!, @"^[0-9]{0,3}(,[0-9]?)?$") ||
                !decimal.TryParse(percent.GetString()!.Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) || value is <= 0 or > 100 ||
                !card.TryGetProperty("calculation", out var calculation) || calculation.ValueKind != JsonValueKind.Object ||
                !calculation.TryGetProperty("baseTariff", out var tariff) || tariff.ValueKind != JsonValueKind.Number || !tariff.TryGetInt32(out var baseTariff) || baseTariff <= 0 ||
                !calculation.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var calculationNumber) || calculationNumber <= 0 ||
                !card.TryGetProperty("calculationDate", out var date) || date.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                return Results.BadRequest();
            if (!CanReadRegister(access, user, companyId)) return Results.Forbid();
            var participants = access.Approvers();
            if (participants.Length == 0) return Results.Conflict();
            return store.Start(id, user, companyId, card, participants) is { } review ? Results.Ok(View(review, user)) : Results.Conflict();
        });
        group.MapPost("/{id:guid}/decision", (Guid id, Decision request, HttpContext context, RateApprovals store) =>
            UserId(context) is { } user && store.Decide(id, user, request.Action) is { } review
                ? Results.Ok(View(review, user)) : Results.Conflict());
        group.MapPost("/{id:guid}/withdraw", (Guid id, HttpContext context, RateApprovals store) =>
            UserId(context) is { } user && store.Withdraw(id, user)
                ? Results.Ok(new { success = true }) : Results.Conflict());
    }

    public record Decision(string? Action);
}
