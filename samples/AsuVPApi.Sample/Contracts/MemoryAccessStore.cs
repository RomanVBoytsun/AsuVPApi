using System.Security.Claims;

namespace AsuVPApi.Sample.Contracts;

public record AccessUser(string Id, string Name, string Username);
public record ResourcePermission(bool View, bool Edit, bool Delete)
{
    public ResourcePermission Normalize() => this with { View = View || Edit || Delete };
}
public record AccessResource(string Id, string Name, string Group);
public record UserAccess(AccessUser User, long Version, Dictionary<string, ResourcePermission> Permissions);

public sealed class MemoryAccessStore
{
    public static readonly AccessResource[] Resources = [
        new("counterparties", "Контрагенты", "Взаиморасчеты"),
        new("contracts.client", "Договоры с клиентами", "Договоры"),
        new("contracts.partner", "Договоры с соисполнителями", "Договоры"),
        new("precalculations", "Тарифный калькулятор", "Заказы")
    ];
    private readonly object gate = new();
    private readonly HashSet<string> administrators;
    private readonly Dictionary<string, UserAccess> users;
    public MemoryAccessStore(IEnumerable<AccessUser> initialUsers, IEnumerable<string> administratorIds,
        Dictionary<string, string[]>? defaultPermissions = null)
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
            return new UserAccess(u, 0, permissions);
        }, StringComparer.Ordinal);
    }
    public static Dictionary<string, ResourcePermission> Empty() => Resources.ToDictionary(r => r.Id, _ => new ResourcePermission(false, false, false));
    public bool IsAdministrator(ClaimsPrincipal principal) => (principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)) is { } id && administrators.Contains(id);
    public UserAccess[] List()
    {
        lock (gate) return users.Values.Select(Clone).ToArray();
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
