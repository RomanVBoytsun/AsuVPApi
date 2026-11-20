using System.Security.Claims;


namespace AsuVPApi.Sample.Contracts;

public record ApproverAssignment(string? UserId, string? Role);

public static class AccessEndpoints
{
    public static void MapAccessEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/access/me", (HttpContext context, MemoryAccessStore store) =>
        {
            var userId = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId is null) return Results.Unauthorized();
            return Results.Ok(new { isAdministrator = store.IsAdministrator(context.User), permissions = store.For(userId) });
        }).RequireAuthorization();
        var group = app.MapGroup("/api/v1/admin/access").RequireAuthorization("AccessAdministration");
        group.MapGet("/approvers", (MemoryAccessStore store) => Results.Ok(store.ListApprovers()));
        group.MapPost("/approvers", (SaveApprover request, MemoryAccessStore store) =>
            store.SaveApprovers(request.Version, request.Assignments) switch
            {
                "ok" => Results.Ok(store.ListApprovers()),
                "conflict" => Results.Conflict(),
                _ => Results.BadRequest()
            });
        group.MapGet("/", (MemoryAccessStore store) => Results.Ok(new
        { users = store.List(), resources = MemoryAccessStore.Resources, storage = "memory" }));
        group.MapPost("/{userId}", (string userId, SaveAccess request, MemoryAccessStore store) =>
        {


            var result = store.Save(userId, request.Version, request.Permissions);
            return result switch
            {
                "ok" => Results.Ok(store.List().Single(u => u.User.Id == userId)),
                "missing" => Results.NotFound(),
                "conflict" => Results.Conflict(new { error = "Права уже изменены. Обновите данные перед сохранением." }),
                _ => Results.BadRequest(new { error = "Передан некорректный набор разрешений." })
            };
        });
    }
    public record SaveAccess(long Version, Dictionary<string, ResourcePermission>? Permissions);
    public record SaveApprover(long Version, ApproverAssignment?[]? Assignments);
}
