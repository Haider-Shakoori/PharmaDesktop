using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using BusinessOS.Pharmacy.LocalServer.Security;
using Microsoft.Data.Sqlite;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.LocalServer.Rehearsal;

/// <summary>Compiled out of Release; no production grant issuance or route.</summary>
internal sealed class LanExpiredReadFixture : IDisposable
{
    internal const string PhpFixtureServer = "archive-server-php-fixture";
    private const string History = "/api/local/v1/archive/sales";
    private const string Export = "/api/local/v1/archive/sales.csv";
    private const string TerminalId = "archive-report-terminal";
    private const string RevokedTerminal = "archive-revoked-terminal";
    private const string UserId = "archive-user";
    private const string InactiveUser = "archive-inactive-user";
    private readonly string _secret;
    private readonly Key _key = Key.Create(SignatureAlgorithm.Ed25519);
    private readonly ApplicationPaths _paths;
    private readonly ExpiredLanReadGrantVerifier _verifier;
    private readonly string? _phpGrant;
    private readonly ExpiredLanReportReader _reader;

    public LanExpiredReadFixture(ApplicationPaths paths, string? phpPublicKey = null, string? phpGrant = null)
    {
        _paths = paths;
        _reader = new(paths);
        _verifier = new(phpPublicKey ?? Convert.ToBase64String(_key.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        _phpGrant = phpGrant;
        // Synthetic only: replay the same disposable terminal credential in the restart process.
        _secret = phpGrant is null ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("archive-test-terminal:" + phpGrant)));
    }

    public async Task<bool> TryHandleAsync(HttpContext context, LanAccessGate access, LocalServerRuntimeState runtime)
    {
        var url = context.Request.Path.Value;
        if (!HttpMethods.IsGet(context.Request.Method) || url is not (History or Export) ||
            context.Request.QueryString.HasValue)
            return false;

        var scope = access.GetExpiredReadScope();
        if (scope is null)
            return false;

        var (entitlement, now) = scope.Value;
        var identity = runtime.Require().Identity;
        if (identity.TenantId != entitlement.TenantId)
            return false;

        var terminal = context.Request.Headers["X-BusinessOS-Terminal-Id"].ToString();
        var secret = context.Request.Headers["X-BusinessOS-Terminal-Secret"].ToString();
        var grant = context.Request.Headers["X-Darmaltoon-Archive-Grant"].ToString();
        var user = _verifier.Verify(grant, entitlement, identity.ServerId, terminal, now, out var role);
        if (user is null || role is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return true;
        }

        IReadOnlyList<ArchivedSale>? rows;
        try
        {
            rows = await _reader.ReadAsync(entitlement.TenantId, identity.ServerId, terminal, secret, user, role, context.RequestAborted);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return true;
        }

        var latest = access.GetExpiredReadScope();
        if (latest is null || !ReferenceEquals(latest.Value.Entitlement, entitlement) ||
            _verifier.Verify(grant, entitlement, identity.ServerId, terminal, latest.Value.TrustedNow, out _) != user ||
            rows is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return true;
        }

        if (url == Export)
        {
            context.Response.ContentType = "text/csv; charset=utf-8";
            context.Response.Headers.ContentDisposition = "attachment; filename=darmaltoon-sales-history.csv";
            var csv = new StringBuilder("Sale,Date,Currency,Total\r\n");
            foreach (var row in rows)
                csv.Append(Csv(row.SaleNumber)).Append(',').Append(Csv(row.BusinessDate)).Append(',')
                    .Append(Csv(row.Currency)).Append(',').Append(row.Total.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            await context.Response.WriteAsync(csv.ToString());
        }
        else
        {
            await context.Response.WriteAsJsonAsync(rows);
        }

        return true;
    }

    public async Task VerifyAsync(HttpClient client, Uri address, LanAccessGate access, string server,
        LanBootFixture.FixtureTimeline timeline, CancellationToken token)
    {
        var scope = access.GetExpiredReadScope() ?? throw new InvalidOperationException("Expected expired rehearsal authority.");
        var before = DatabaseFingerprint();

        async Task Http(string path, HttpStatusCode status, string? grant = null, string terminal = TerminalId,
            string? secret = null, bool post = false, Action<string>? verify = null)
        {
            using var req = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, new Uri(address, path));
            req.Headers.TryAddWithoutValidation("X-BusinessOS-Terminal-Id", terminal);
            req.Headers.TryAddWithoutValidation("X-BusinessOS-Terminal-Secret", secret ?? _secret);
            if (grant is not null) req.Headers.TryAddWithoutValidation("X-Darmaltoon-Archive-Grant", grant);
            if (post) req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var reply = await client.SendAsync(req, token);
            if (reply.StatusCode != status)
                throw new InvalidOperationException($"Unexpected archive HTTP status for {path}: {reply.StatusCode}.");
            if (verify is not null)
            {
                Check(reply.Headers.CacheControl?.NoStore == true);
                verify(await reply.Content.ReadAsStringAsync(token));
            }
        }

        if (_phpGrant is not null) Check(server == PhpFixtureServer);
        var grant = _phpGrant ?? Issue(scope.Entitlement, server, TerminalId, UserId, "manager", scope.TrustedNow);
        await Http(History, HttpStatusCode.OK, grant, verify: text =>
        {
            using var doc = JsonDocument.Parse(text);
            var rows = doc.RootElement.EnumerateArray().ToArray();
            Check(rows.Length == 1 && rows[0].GetProperty("saleNumber").GetString() == "=archive-fixture" &&
                  rows[0].GetProperty("total").GetDecimal() == 9.25m && !text.Contains("not-for-export", StringComparison.Ordinal));
        });
        await Http(Export, HttpStatusCode.OK, grant, verify: text =>
            Check(text.Contains("\"'=archive-fixture\"", StringComparison.Ordinal) && text.Contains("9.25", StringComparison.Ordinal)));
        await Http(History, HttpStatusCode.Unauthorized);
        await Http(History, HttpStatusCode.Unauthorized, grant + ".invalid");
        await Http(History, HttpStatusCode.Unauthorized, grant, terminal: RevokedTerminal);
        await Http(History, HttpStatusCode.Forbidden, grant, secret: "incorrect-terminal-secret-not-valid");
        if (_phpGrant is null)
        {
            await Http(History, HttpStatusCode.Forbidden,
                Issue(scope.Entitlement, server, RevokedTerminal, UserId, "manager", scope.TrustedNow), terminal: RevokedTerminal);
            await Http(History, HttpStatusCode.Forbidden, Issue(scope.Entitlement, server, TerminalId, InactiveUser, "manager", scope.TrustedNow));
            await Http(History, HttpStatusCode.Forbidden, Issue(scope.Entitlement, server, TerminalId, UserId, "other-role", scope.TrustedNow));
            await Http(History, HttpStatusCode.Unauthorized, Issue(scope.Entitlement with { TenantId = "wrong-tenant" },
                server, TerminalId, UserId, "manager", scope.TrustedNow));
            await Http(History, HttpStatusCode.Unauthorized, Issue(scope.Entitlement, "different-server", TerminalId, UserId, "manager", scope.TrustedNow));
        }
        await Http(History, (HttpStatusCode)423, grant, post: true);
        await Http("/api/local/v1/inventory/summary", (HttpStatusCode)423, grant);
        await Http(History + "?extra=1", (HttpStatusCode)423, grant);

        timeline.Advance(_phpGrant is null ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(15));
        await Http(History, HttpStatusCode.Unauthorized, grant);
        var later = access.GetExpiredReadScope() ?? throw new InvalidOperationException();
        var newGrant = _phpGrant ?? Issue(later.Entitlement, server, TerminalId, UserId, "manager", later.TrustedNow);
        await access.RevalidateAsync(token);
        await Http(History, HttpStatusCode.Forbidden, newGrant);
        await Http(Export, HttpStatusCode.Forbidden, newGrant);
        Check(before == DatabaseFingerprint());
        Console.WriteLine(_phpGrant is null
            ? "LAN archive: pinned HTTPS history/CSV, scoped identity and revocation passed; SQLite and WAL bytes unchanged."
            : "Laravel-issued grant: Windows pinned HTTPS history and CSV passed; expiry and denial enforced; SQLite and WAL bytes unchanged.");
    }

    public async Task SeedIdentityAsync(string tenant)
    {
        if (_phpGrant is null) throw new InvalidOperationException("The PHP archive vector is missing.");
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true,
        }.ToString());
        await db.OpenAsync();
        await using var seed = db.CreateCommand();
        seed.CommandText = """
            INSERT INTO local_server_identity (id,server_id,tenant_id,server_name,created_at,updated_at)
                VALUES (1,$server,$tenant,'Disposable LAN service rehearsal','2026-12-05T00:00:00Z','2026-12-05T00:00:00Z');
            """;
        seed.Parameters.AddWithValue("$server", PhpFixtureServer);
        seed.Parameters.AddWithValue("$tenant", tenant);
        Check(await seed.ExecuteNonQueryAsync() == 1);
    }

    public async Task SeedTestRecordsAsync(string tenant, CancellationToken token)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true,
        }.ToString());
        await db.OpenAsync(token);
        await using var insert = db.CreateCommand();
        insert.CommandText = """
            INSERT INTO branches (id,code,name,is_default,is_active,created_at,updated_at)
                VALUES ('archive-branch','archive-branch','Archive fixture',1,1,$date,$date);
            INSERT INTO stock_locations (id,branch_id,code,name,kind,is_default,is_active,created_at,updated_at)
                VALUES ('archive-stock','archive-branch','fixture','Fixture','store',1,1,$date,$date);
            INSERT INTO sales (id,sale_number,stock_location_id,business_date,status,currency,subtotal,discount_total,
                tax_total,grand_total,paid_total,due_total,change_total,payment_status,idempotency_key,notes,created_by,created_at,updated_at)
                VALUES ('archive-sale','=archive-fixture','archive-stock','2026-12-05','completed','AFN','9.25','0','0',
                '9.25','9.25','0','0','paid','archive-idempotency','not-for-export','archive-user',$date,$date);
            INSERT INTO registered_terminals (id,name,computer_name,terminal_role,secret_hash,allowed_permissions_json,is_active,registered_at,revoked_at)
                VALUES ($terminal,'Archive terminal','fixture','terminal',$hash,'["reports.view"]',1,$date,NULL),
                       ($revoked,'Revoked terminal','fixture','terminal',$hash,'["reports.view"]',1,$date,$date);
            INSERT INTO local_lan_user_credentials (user_id,tenant_id,name,email,roles_json,permissions_json,password_salt_base64,
                password_hash_base64,password_iterations,last_online_verified_at,identity_valid_until,updated_at,is_active)
                VALUES ($user,$tenant,'Archive fixture','archive@example.test','["manager"]','["reports.view"]','fixture','fixture',1,$date,$date,$date,1),
                       ($inactive,$tenant,'Inactive fixture','inactive@example.test','["manager"]','["reports.view"]','fixture','fixture',1,$date,$date,$date,0);
            """;
        insert.Parameters.AddWithValue("$date", "2026-12-05T00:00:00Z");
        insert.Parameters.AddWithValue("$terminal", TerminalId);
        insert.Parameters.AddWithValue("$revoked", RevokedTerminal);
        insert.Parameters.AddWithValue("$hash", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_secret))));
        insert.Parameters.AddWithValue("$user", UserId);
        insert.Parameters.AddWithValue("$inactive", InactiveUser);
        insert.Parameters.AddWithValue("$tenant", tenant);
        await insert.ExecuteNonQueryAsync(token);
        await using var checkpoint = db.CreateCommand();
        checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        await checkpoint.ExecuteNonQueryAsync(token);
    }

    private string Issue(EntitlementSnapshot e, string server, string terminal, string user, string role, DateTimeOffset now)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1, purpose = ExpiredLanReadGrantVerifier.Purpose, tenant_id = e.TenantId, subscription_id = e.SubscriptionId,
            license_id = e.LicenseId, license_version = e.LicenseVersion, activation_id = e.ActivationId, device_id = e.DeviceId,
            server_id = server, terminal_id = terminal, user_id = user, role, permission = "reports.view",
            issued_at = now.AddSeconds(-10).ToUnixTimeSeconds(), expires_at = now.AddMinutes(1).ToUnixTimeSeconds(),
        });
        return "v1." + ExpiredLanReadGrantVerifier.Encode(data) + "." +
            ExpiredLanReadGrantVerifier.Encode(SignatureAlgorithm.Ed25519.Sign(_key, data));
    }

    internal bool CanServe(EntitlementSnapshot lease, DateTimeOffset now) =>
        _phpGrant is not null &&
        _verifier.Verify(_phpGrant, lease, PhpFixtureServer, TerminalId, now, out var role) == UserId &&
        role == "manager";

    internal async Task VerifyRestartAsync(HttpClient client, Uri address, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, Export));
        request.Headers.TryAddWithoutValidation("X-BusinessOS-Terminal-Id", TerminalId);
        request.Headers.TryAddWithoutValidation("X-BusinessOS-Terminal-Secret", _secret);
        request.Headers.TryAddWithoutValidation("X-Darmaltoon-Archive-Grant", _phpGrant);
        using var reply = await client.SendAsync(request, token);
        Check(reply.StatusCode == HttpStatusCode.OK && reply.Headers.CacheControl?.NoStore == true &&
            (await reply.Content.ReadAsStringAsync(token)).Contains("\"'=archive-fixture\"", StringComparison.Ordinal));
        using var denied = await client.PostAsync(new Uri(address, History), null, token);
        Check(denied.StatusCode == (HttpStatusCode)423);
        using var health = await client.GetAsync(new Uri(address, "/api/local/v1/health"), token);
        Check(health.StatusCode == (HttpStatusCode)423);
    }

    internal string DatabaseFingerprint()
    {
        static string Hash(string path)
        {
            if (!File.Exists(path)) return Convert.ToHexString(SHA256.HashData(Array.Empty<byte>()));
            // SQLite owns open handles on Windows. Use compatible read-only
            // sharing without asking it to close or alter the database.
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(input));
        }

        return Hash(_paths.DatabasePath) + ":" + Hash(_paths.DatabasePath + "-wal");
    }

    private static string Csv(string value)
    {
        var normalized = value.TrimStart();
        if ((normalized.Length > 0 && normalized[0] is '=' or '+' or '-' or '@') || value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n'))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("A read-only archive fixture invariant failed.");
    }

    public void Dispose() => _key.Dispose();
}
