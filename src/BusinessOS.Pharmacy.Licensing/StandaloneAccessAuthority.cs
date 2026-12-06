using System.Globalization;
using System.Net.Mail;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Administration;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;

namespace BusinessOS.Pharmacy.Licensing;

[SupportedOSPlatform("windows")]
public sealed class StandaloneAccessAuthority(StandaloneRuntimeLicense runtime,
    IStandaloneAdminBootstrapStore administrators, IStandaloneAccessStore store)
{
    private const string Prefix = "standalone.access.credential.v2.";
    private const int Work = 600_000;
    // Stable catalog IDs. Never grant owner/admin capabilities to a custom role.
    private static readonly string[] Codes = [
        "dashboard.view", "pos.sell", "pos.discount", "pos.price_override", "medicines.manage",
        "inventory.manage", "inventory.status", "inventory.adjust", "purchases.manage", "purchases.approve",
        "purchases.pay", "customers.manage", "returns.manage", "accounting.manage",
        "daily_closing.perform", "daily_closing.approve", "reports.view",
    ];
    private static readonly AccessPermissionItem[] Catalog = Codes.Select((code, i) =>
        new AccessPermissionItem(i + 1, code, code.Replace('.', ' '), null)).ToArray();
    internal static readonly IReadOnlySet<string> OwnerPermissions = Codes.Concat(
        new[] { "users.manage", "roles.manage", "settings.manage" }).ToHashSet(StringComparer.Ordinal);

    internal sealed record StaffPrincipal(string UserId, string Name, string Login, IReadOnlySet<string> Roles, IReadOnlySet<string> Permissions);
    private sealed record User(int Id, string Name, string Login, bool Active, int[] Roles, string Salt, string Hash);
    private sealed record Role(int Id, string Name, string Code, int[] Permissions);
    private sealed record State(List<User> Users, List<Role> Roles);

    internal async Task<StaffPrincipal?> AuthenticateAsync(StandaloneEntitlement identity, string login, string password, CancellationToken ct)
    {
        var key = login.Trim().ToLowerInvariant();
        var state = Decode(await store.ReadAsync(identity.TenantId, Database(identity), ct), Database(identity));
        var user = state.Users.SingleOrDefault(x => x.Login == key && x.Active);
        if (user is null || !Verify(password, user)) return null;
        var roles = state.Roles.Where(x => user.Roles.Contains(x.Id)).ToArray();
        var permissions = roles.SelectMany(x => x.Permissions).Distinct().Select(x => Codes[x - 1]).ToHashSet(StringComparer.Ordinal);
        return new StaffPrincipal("standalone-staff-" + user.Id.ToString(CultureInfo.InvariantCulture), user.Name, user.Login,
            roles.Select(x => x.Code).ToHashSet(StringComparer.Ordinal), permissions);
    }

    /// <summary>Re-check terminal staff against the current confirmed local pharmacy without returning credentials.</summary>
    public async Task<bool> ValidateLanStaffSessionAsync(LocalLanSessionPrincipal session, CancellationToken ct = default)
    {
        if (!runtime.CanWrite || runtime.Identity is not { } identity || session.TenantId != identity.TenantId ||
            session.Roles.Contains("owner"))
            return false;

        var database = Database(identity);
        var state = Decode(await store.ReadAsync(identity.TenantId, database, ct), database);
        var staff = state.Users.SingleOrDefault(user => user.Active &&
            "standalone-staff-" + user.Id.ToString(CultureInfo.InvariantCulture) == session.UserId);
        if (staff is null || !string.Equals(staff.Login, session.Email, StringComparison.Ordinal))
            return false;

        var roles = state.Roles.Where(role => staff.Roles.Contains(role.Id)).ToArray();
        var permissions = roles.SelectMany(role => role.Permissions).Distinct().Select(id => Codes[id - 1]).ToHashSet(StringComparer.Ordinal);
        return runtime.CanWrite && runtime.Identity is { } current && current.DatabaseId == database &&
            current.ActivationId == identity.ActivationId && current.Revision == identity.Revision &&
            roles.Select(role => role.Code).ToHashSet(StringComparer.Ordinal).SetEquals(session.Roles) &&
            permissions.SetEquals(session.Permissions);
    }

    internal async Task<AccessManagementSnapshot> LoadAsync(CancellationToken ct)
    {
        var identity = RequireIdentity();
        var owner = await new WindowsStandaloneV2AdminCredentials(administrators).OwnerNameAsync(identity, ct);
        return Snapshot(Decode(await store.ReadAsync(identity.TenantId, Database(identity), ct), Database(identity)), owner);
    }

    internal Task<AccessManagementSnapshot> SaveUserAsync(int? id, SaveAccessUserRequest request, CancellationToken ct) =>
        ChangeAsync((state, owner, identity) =>
        {
            if (id == 1) throw new InvalidOperationException("The enrolled owner cannot be disabled or reassigned.");
            var current = id is null ? null : state.Users.SingleOrDefault(x => x.Id == id)
                ?? throw new InvalidOperationException("Local staff account not found.");
            var name = Required(request.Name, 180);
            var login = Required(request.Email, 255).ToLowerInvariant();
            if (!MailAddress.TryCreate(login, out var address) || address.Address != login ||
                login == owner || state.Users.Any(x => x.Login == login && x.Id != id))
                throw new ArgumentException("Use a unique staff email.");
            var roles = request.RoleIds.Distinct().Order().ToArray();
            if (roles.Length == 0 || roles.Length > 20 || roles.Any(x => !state.Roles.Any(r => r.Id == x)))
                throw new ArgumentException("Assign valid local staff roles.");
            var active = 1 + state.Users.Count(x => x.Active); // Owner always occupies one slot.
            if (request.IsActive && current?.Active != true && active >= identity.MaxActiveUsers)
                throw new InvalidOperationException($"Active user limit reached ({active}/{identity.MaxActiveUsers}). Disable an existing staff account first.");
            var credential = request.Password is null && current is not null
                ? (current.Salt, current.Hash) : Password(request.Password ?? "");
            var newId = current?.Id ?? checked(state.Users.Select(x => x.Id).DefaultIfEmpty(1).Max() + 1);
            var row = new User(newId, name, login, request.IsActive, roles, credential.Item1, credential.Item2);
            state.Users.RemoveAll(x => x.Id == newId);
            state.Users.Add(row);
            return Protect(UserKey(newId), row, Database(identity));
        }, ct);

    internal Task<AccessManagementSnapshot> SaveRoleAsync(int? id, SaveAccessRoleRequest? request, IReadOnlyList<int> permissionIds, CancellationToken ct) =>
        ChangeAsync((state, owner, identity) =>
        {
            if (id == 1) throw new InvalidOperationException("The owner role is immutable.");
            var current = id is null ? null : state.Roles.SingleOrDefault(x => x.Id == id)
                ?? throw new InvalidOperationException("Local role not found.");
            var name = current?.Name ?? Required(request!.Name, 80);
            var code = current?.Code ?? Required(request!.Code, 48).ToLowerInvariant();
            if (code == "owner" || code.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')) ||
                state.Roles.Any(x => x.Code == code && x.Id != id))
                throw new ArgumentException("Use a unique role code, other than owner.");
            var permissions = permissionIds.Distinct().Order().ToArray();
            if (permissions.Length == 0 || permissions.Any(x => x < 1 || x > Codes.Length))
                throw new ArgumentException("Select valid local operational permissions.");
            var newId = current?.Id ?? checked(state.Roles.Select(x => x.Id).DefaultIfEmpty(1).Max() + 1);
            var row = new Role(newId, name, code, permissions);
            state.Roles.RemoveAll(x => x.Id == newId);
            state.Roles.Add(row);
            return Protect(RoleKey(newId), row, Database(identity));
        }, ct);

    private async Task<AccessManagementSnapshot> ChangeAsync(Func<State, string, StandaloneEntitlement, ProtectedAccessRecord> change, CancellationToken ct)
    {
        runtime.DemandWrite();
        var identity = RequireIdentity();
        var owner = await new WindowsStandaloneV2AdminCredentials(administrators).OwnerNameAsync(identity, ct);
        var db = Database(identity);
        var saved = await store.ChangeAsync(identity.TenantId, db, records =>
        {
            var state = Decode(records, db);
            var updated = change(state, owner, identity);
            return records.Where(x => x.Key != updated.Key).Append(updated).ToArray();
        }, () =>
        {
            var current = RequireIdentity();
            if (current.DatabaseId != db || current.ActivationId != identity.ActivationId ||
                current.Revision != identity.Revision || current.MaxActiveUsers != identity.MaxActiveUsers)
                throw new InvalidOperationException("The licensed quota changed before commit. Retry.");
        }, ct);
        return Snapshot(Decode(saved, db), owner);
    }

    private StandaloneEntitlement RequireIdentity() => runtime.Identity ??
        throw new InvalidOperationException("Confirmed local licensing identity is required.");

    private static Guid Database(StandaloneEntitlement identity) => identity.DatabaseId ??
        throw new InvalidOperationException("Confirmed local database is required.");

    private static AccessManagementSnapshot Snapshot(State state, string owner)
    {
        var roles = new List<AccessRoleItem> { new(1, "Owner", "owner", true, 1, Catalog) };
        roles.AddRange(state.Roles.OrderBy(x => x.Id).Select(r => new AccessRoleItem(r.Id, r.Name, r.Code, false,
            state.Users.Count(x => x.Roles.Contains(r.Id)), Catalog.Where(x => r.Permissions.Contains(x.Id)).ToArray())));
        var users = new List<AccessUserItem> { new(1, owner, owner, true, [new AccessRoleReference(1, "Owner", "owner")]) };
        users.AddRange(state.Users.OrderBy(x => x.Id).Select(u => new AccessUserItem(u.Id, u.Name, u.Login, u.Active,
            roles.Where(r => u.Roles.Contains(r.Id)).Select(r => new AccessRoleReference(r.Id, r.Name, r.Code)).ToArray())));
        return new AccessManagementSnapshot(users, roles, Catalog);
    }

    private static State Decode(IReadOnlyList<ProtectedAccessRecord> records, Guid db)
    {
        var users = new List<User>();
        var roles = new List<Role>();
        foreach (var record in records)
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(record.Envelope), Entropy(db, record.Key), DataProtectionScope.CurrentUser);
            try
            {
                if (record.Key.StartsWith(Prefix + "user.", StringComparison.Ordinal))
                {
                    var u = JsonSerializer.Deserialize<User>(plain) ?? throw Invalid();
                    if (u.Id < 2 || UserKey(u.Id) != record.Key || string.IsNullOrWhiteSpace(u.Name) ||
                        string.IsNullOrWhiteSpace(u.Login) || u.Login != u.Login.ToLowerInvariant() || u.Roles.Length == 0 ||
                        u.Roles.Length > 20 || u.Roles.Distinct().Count() != u.Roles.Length ||
                        Convert.FromBase64String(u.Salt).Length != 16 || Convert.FromBase64String(u.Hash).Length != 32)
                        throw Invalid();
                    users.Add(u);
                }
                else if (record.Key.StartsWith(Prefix + "role.", StringComparison.Ordinal))
                {
                    var r = JsonSerializer.Deserialize<Role>(plain) ?? throw Invalid();
                    if (r.Id < 2 || RoleKey(r.Id) != record.Key || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Code) ||
                        r.Code == "owner" || r.Permissions.Length == 0 || r.Permissions.Any(x => x < 1 || x > Codes.Length))
                        throw Invalid();
                    roles.Add(r);
                }
                else throw Invalid();
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        if (users.Select(x => x.Id).Distinct().Count() != users.Count ||
            users.Select(x => x.Login).Distinct(StringComparer.Ordinal).Count() != users.Count ||
            roles.Select(x => x.Id).Distinct().Count() != roles.Count ||
            roles.Select(x => x.Code).Distinct(StringComparer.Ordinal).Count() != roles.Count ||
            users.Any(x => x.Roles.Any(id => !roles.Any(r => r.Id == id))))
            throw Invalid();
        return new State(users, roles);
    }

    private static ProtectedAccessRecord Protect<T>(string key, T value, Guid db)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            var envelope = ProtectedData.Protect(bytes, Entropy(db, key), DataProtectionScope.CurrentUser);
            return new ProtectedAccessRecord(key, Convert.ToBase64String(envelope));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Entropy(Guid db, string key) => Encoding.UTF8.GetBytes("Darmaltoon.Standalone.Access.v2:" + db.ToString("N") + ":" + key);
    private static string UserKey(int id) => Prefix + "user." + id.ToString(CultureInfo.InvariantCulture);
    private static string RoleKey(int id) => Prefix + "role." + id.ToString(CultureInfo.InvariantCulture);
    private static CryptographicException Invalid() => new("The protected local access records are invalid.");

    private static string Required(string text, int max)
    {
        var value = text.Trim();
        if (value.Length == 0 || value.Length > max || value.Any(char.IsControl))
            throw new ArgumentException("Invalid local account field.");
        return value;
    }

    private static (string, string) Password(string password)
    {
        if (!ValidPassword(password)) throw new ArgumentException("Use a password of 12–128 characters.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Work, HashAlgorithmName.SHA256, 32);
        try { return (Convert.ToBase64String(salt), Convert.ToBase64String(hash)); }
        finally { CryptographicOperations.ZeroMemory(salt); CryptographicOperations.ZeroMemory(hash); }
    }

    private static bool ValidPassword(string value) => value.Length is >= 12 and <= 128 &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool Verify(string password, User user)
    {
        if (!ValidPassword(password)) return false;
        var salt = Convert.FromBase64String(user.Salt);
        var hash = Convert.FromBase64String(user.Hash);
        var computed = Rfc2898DeriveBytes.Pbkdf2(password, salt, Work, HashAlgorithmName.SHA256, 32);
        try { return CryptographicOperations.FixedTimeEquals(hash, computed); }
        finally { CryptographicOperations.ZeroMemory(salt); CryptographicOperations.ZeroMemory(hash); CryptographicOperations.ZeroMemory(computed); }
    }
}

[SupportedOSPlatform("windows")]
public sealed class StandaloneAccessManagementService(StandaloneAccessAuthority authority,
    IUserSessionService sessions, StandaloneRuntimeLicense runtime) : IAccessManagementService
{
    private void Owner()
    {
        if (sessions.Current is not { } session || !session.Roles.Contains("owner") ||
            !session.HasPermission("users.manage") || !session.HasPermission("roles.manage"))
            throw new InvalidOperationException("An active local owner session is required.");
        runtime.DemandWrite();
    }

    public Task<AccessManagementSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    { Owner(); return authority.LoadAsync(cancellationToken); }
    public Task<AccessManagementSnapshot> CreateUserAsync(SaveAccessUserRequest request, CancellationToken cancellationToken = default)
    { Owner(); return authority.SaveUserAsync(null, request, cancellationToken); }
    public Task<AccessManagementSnapshot> UpdateUserAsync(int userId, SaveAccessUserRequest request, CancellationToken cancellationToken = default)
    { Owner(); return authority.SaveUserAsync(userId, request, cancellationToken); }
    public Task<AccessManagementSnapshot> CreateRoleAsync(SaveAccessRoleRequest request, CancellationToken cancellationToken = default)
    { Owner(); return authority.SaveRoleAsync(null, request, request.PermissionIds, cancellationToken); }
    public Task<AccessManagementSnapshot> UpdateRoleAsync(int roleId, IReadOnlyList<int> permissionIds, CancellationToken cancellationToken = default)
    { Owner(); return authority.SaveRoleAsync(roleId, null, permissionIds, cancellationToken); }
}
