using System.Security.Claims;

namespace AsuVPApi.Sample.Contracts;

public record AccessUser(string Id, string Name, string Username);
public record ResourcePermission(bool View, bool Edit, bool Delete)
{
    public ResourcePermission Normalize() => this with { View = View || Edit || Delete };
}
public record AccessResource(string Id, string Name, string Group);
public record UserAccess(AccessUser User, long Version, Dictionary<string, ResourcePermission> Permissions);
public record CalculationApprover(AccessUser User, string Role);

public sealed class MemoryAccessStore
{
    public static readonly AccessResource[] Resources = [
        new("counterparties", "Контрагенты", "Взаиморасчеты"),
        new("contracts.client", "Договоры с клиентами", "Договоры"),
        new("contracts.partner", "Договоры с соисполнителями", "Договоры"),
        new("precalculations", "Тарифный калькулятор", "Заказы")
    ];
    private readonly object gate = new();
    private readonly Dictionary<string, CalculationApprover> approvers = new(StringComparer.Ordinal);
    private long approverVersion;
    public CalculationApprover[] Approvers()
    {
        lock (gate) return approvers.Values.ToArray();
    }
    private readonly HashSet<string> administrators;
    private readonly Dictionary<string, UserAccess> users;
    public MemoryAccessStore(IEnumerable<AccessUser> initialUsers, IEnumerable<string> administratorIds,
        Dictionary<string, string[]>? defaultPermissions = null,
        IReadOnlyDictionary<string, string>? defaultApproverRoles = null)
    {
        administrators = administratorIds.ToHashSet(StringComparer.Ordinal);
        var defaults = new Dictionary<string, string[]>(defaultPermissions ?? [], StringComparer.OrdinalIgnoreCase);
        if (defaults.Values.Any(resources => resources is null || resources.Any(id => !Resources.Any(resource => resource.Id == id))))
            throw new ArgumentException("Default permissions contain an unknown resource.", nameof(defaultPermissions));
        users = initialUsers.ToDictionary(u => u.Id, u =>
        {
            var permissions = Empty();
            if (defaults.TryGetValue(u.Username, out var resources))
                foreach (var resource in resources) permissions[resource] = new(true, true, true);
            // Correct the legacy display names stored in existing IIS settings.
            var user = (u.Username, u.Name) switch
            {
                ("user1", "РџРѕР»СЊР·РѕРІР°С‚РµР»СЊ 1") => u with { Name = "Пользователь 1" },
                ("user2", "РџРѕР»СЊР·РѕРІР°С‚РµР»СЊ 2") => u with { Name = "Пользователь 2" },
                ("user3", "User3") => u with { Name = "Пользователь 3" },
                ("user4", "User4") => u with { Name = "Пользователь 4" },
                _ => u
            };
            return new UserAccess(user, 0, permissions);
        }, StringComparer.Ordinal);
        if (defaultApproverRoles is not null)
        {
            var assignments = users.Values.Select(entry => entry.User)
                .Where(user => defaultApproverRoles.ContainsKey(user.Username))
                .Select(user => new ApproverAssignment(user.Id, defaultApproverRoles[user.Username])).ToArray();
            if (SaveApprovers(0, assignments) != "ok")
                throw new ArgumentException("Invalid default calculation approvers.", nameof(defaultApproverRoles));
        }
    }
    public static Dictionary<string, ResourcePermission> Empty() => Resources.ToDictionary(r => r.Id, _ => new ResourcePermission(false, false, false));
    public bool IsAdministrator(ClaimsPrincipal principal) => (principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)) is { } id && administrators.Contains(id);
    public UserAccess[] List()
    {
        lock (gate) return users.Values.Select(Clone).ToArray();
    }
    public object ListApprovers()
    {
        lock (gate) return new { users = users.Values.Select(entry => entry.User).ToArray(), approvers = approvers.Values.ToArray(), version = approverVersion };
    }
    public string SaveApprovers(long version, IReadOnlyList<ApproverAssignment?>? assignments)
    {
        lock (gate)
        {
            if (version != approverVersion) return "conflict";
            if (assignments is null) return "invalid";
            var next = new Dictionary<string, CalculationApprover>(StringComparer.Ordinal);
            foreach (var assignment in assignments)
            {
                if (assignment is not { UserId: string userId, Role: "reviewer" or "approver" } ||
                    !users.TryGetValue(userId, out var entry) ||
                    !next.TryAdd(userId, new(entry.User, assignment.Role)))
                    return "invalid";
            }
            if (next.Values.Count(item => item.Role == "approver") > 1) return "invalid";
            approvers.Clear();
            foreach (var item in next) approvers.Add(item.Key, item.Value);
            approverVersion++;
            return "ok";
        }
    }
    private static UserAccess Clone(UserAccess value) => value with { Permissions = new(value.Permissions) };
    public Dictionary<string, ResourcePermission> For(string userId)
    {
        lock (gate)
        {
            if (users.TryGetValue(userId, out var user)) return new(user.Permissions);
            // The configured administrator may inspect the sections, without edit or delete rights.
            return Resources.ToDictionary(r => r.Id, _ => new ResourcePermission(administrators.Contains(userId), false, false));
        }
    }
    public string Save(string userId, long version, Dictionary<string, ResourcePermission>? permissions)
    {
        if (permissions is null || permissions.Count != Resources.Length ||
            Resources.Any(r => !permissions.ContainsKey(r.Id)) || permissions.Values.Any(p => p is null)) return "invalid";
        lock (gate)
        {
            if (!users.TryGetValue(userId, out var user)) return "missing";
            if (user.Version != version) return "conflict";
            users[userId] = user with { Version = version + 1, Permissions = permissions.ToDictionary(p => p.Key, p => p.Value.Normalize()) };
            return "ok";
        }
    }
}
