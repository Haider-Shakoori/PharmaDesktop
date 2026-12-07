using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class StandaloneAdministratorBootstrapTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1796490000);
    private const string Tenant = "tenant-fixture";
    private const string Device = "fe000000-0000-4000-8000-000000000001";
    private const string Password = "disposable-catalogue-paper-48";

    [Fact]
    public void Signed_bootstrap_grant_does_not_authorize_another_edition_device_or_lease()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var (lease, grants, _) = Fixture(key);
        var good = Grant(key, lease);
        Assert.Equal("owner-fixture-1", grants.Verify(good, lease, Device, Now).Id);
        Assert.Throws<CryptographicException>(() => grants.Verify(good, lease, "other-device", Now));
        Assert.Throws<CryptographicException>(() => grants.Verify(good, lease, Device, Now.AddMinutes(2)));
        Assert.Throws<CryptographicException>(() => grants.Verify(good + ".invalid", lease, Device, Now));
        Assert.Throws<CryptographicException>(() => grants.Verify(Grant(key, lease, "all_in_one"), lease, Device, Now));
        Assert.Throws<CryptographicException>(() => grants.Verify(Grant(key, lease, cloudSync: true), lease, Device, Now));
        Assert.Throws<CryptographicException>(() => grants.Verify(Grant(key, lease, tenant: "other-tenant"), lease, Device, Now));
        Assert.Throws<CryptographicException>(() => grants.Verify(lease, lease, Device, Now));
    }

    [WindowsFact]
    public async Task Administrator_is_created_once_and_protected_without_creating_a_cloud_or_LAN_user()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var root = Directory.CreateTempSubdirectory("darmaltoon-local-owner-fixture-");
        try
        {
            using var key = Key.Create(SignatureAlgorithm.Ed25519);
            var (lease, grant, grants, leases, at) = WindowsFixture(key);
            var paths = new ApplicationPaths(Path.Combine(root.FullName, "new-standalone"));
            var services = new ServiceCollection().AddBusinessOSInfrastructure(paths).AddBusinessOSPersistence();
            await using var provider = services.BuildServiceProvider();
            var clock = provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>();
            var contexts = provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>();
            var store = new StandaloneAdminBootstrapStore(paths, contexts, clock);
            var setup = new WindowsStandaloneAdminBootstrap(grants, leases, store);

            await Assert.ThrowsAsync<CryptographicException>(() =>
                setup.ProvisionAsync(Grant(key, lease, "all_in_one"), lease, Device, at, "owner", Password));
            Assert.False(File.Exists(paths.DatabasePath));

            await setup.ProvisionAsync(grant, lease, Device, at, "owner", Password);
            var original = Assert.IsType<BusinessOS.Pharmacy.Application.Abstractions.Persistence.ProtectedStandaloneAdminRecord>(
                await store.ReadAsync(Tenant));
            Assert.Null(await store.ReadAsync("other-tenant"));
            Assert.DoesNotContain(Password, Encoding.UTF8.GetString(original.Envelope));

            var reopened = new WindowsStandaloneAdminBootstrap(grants, leases, new StandaloneAdminBootstrapStore(paths, contexts, clock));
            Assert.True(await reopened.VerifyPasswordAsync(lease, Device, at.AddMinutes(2), "owner", Password));
            Assert.False(await reopened.VerifyPasswordAsync(lease, Device, at, "owner", "long-but-wrong-41"));
            Assert.False(await reopened.VerifyPasswordAsync(lease, Device, at, "someone-else", Password));
            Assert.False(await reopened.VerifyPasswordAsync(lease, "other-device", at, "owner", Password));
            Assert.False(await reopened.VerifyPasswordAsync(lease, Device, at.AddHours(2), "owner", Password));

            await Assert.ThrowsAnyAsync<IOException>(() =>
                reopened.ProvisionAsync(grant, lease, Device, at, "replacement", "another-test-password-88"));
            var retained = Assert.IsType<BusinessOS.Pharmacy.Application.Abstractions.Persistence.ProtectedStandaloneAdminRecord>(
                await store.ReadAsync(Tenant));
            Assert.Equal(original.DatabaseInstanceId, retained.DatabaseInstanceId);
            Assert.Equal(original.Envelope, retained.Envelope);
            Assert.True(await reopened.VerifyPasswordAsync(lease, Device, at, "owner", Password));

            await using var read = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly;Pooling=False");
            await read.OpenAsync();
            await using var command = read.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM local_lan_user_credentials";
            Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Existing_database_is_not_opened_or_replaced_by_bootstrap_store()
    {
        var root = Directory.CreateTempSubdirectory("darmaltoon-owner-existing-fixture-");
        try
        {
            var paths = new ApplicationPaths(root.FullName);
            paths.EnsureCreated();
            var original = Encoding.UTF8.GetBytes("existing-file-sentinel");
            await File.WriteAllBytesAsync(paths.DatabasePath, original);
            var services = new ServiceCollection().AddBusinessOSInfrastructure(paths).AddBusinessOSPersistence();
            await using var provider = services.BuildServiceProvider();
            var store = new StandaloneAdminBootstrapStore(paths,
                provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
                provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>());

            await Assert.ThrowsAnyAsync<IOException>(() =>
                store.InitializeNewDatabaseAsync(Tenant, _ => throw new InvalidOperationException("Existing database was opened.")));
            Assert.Equal(original, await File.ReadAllBytesAsync(paths.DatabasePath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Interrupted_preparation_can_retry_without_leaving_a_partial_live_database()
    {
        var root = Directory.CreateTempSubdirectory("darmaltoon-owner-retry-fixture-");
        try
        {
            var paths = new ApplicationPaths(root.FullName);
            await using var provider = new ServiceCollection().AddBusinessOSInfrastructure(paths)
                .AddBusinessOSPersistence().BuildServiceProvider();
            var store = new StandaloneAdminBootstrapStore(paths,
                provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
                provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>());

            await Assert.ThrowsAsync<CryptographicException>(() =>
                store.InitializeNewDatabaseAsync(Tenant, _ => throw new CryptographicException("Simulated protection failure.")));
            Assert.False(File.Exists(paths.DatabasePath));
            Assert.Empty(Directory.EnumerateDirectories(paths.RootDirectory, ".owner-bootstrap-*"));

            using var canceled = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.InitializeNewDatabaseAsync(Tenant, _ =>
                {
                    canceled.Cancel();
                    return [20, 21, 22];
                }, canceled.Token));
            Assert.False(File.Exists(paths.DatabasePath));

            var bytes = new byte[] { 42, 86, 17 };
            await store.InitializeNewDatabaseAsync(Tenant, _ => bytes.ToArray());
            var reopened = await store.ReadAsync(Tenant);
            Assert.NotNull(reopened);
            Assert.Equal(bytes, reopened!.Envelope);
            Assert.NotEqual(Guid.Empty, reopened.DatabaseInstanceId);
            Assert.Empty(Directory.EnumerateDirectories(paths.RootDirectory, ".owner-bootstrap-*"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_database_appearing_before_publish_is_never_overwritten()
    {
        var root = Directory.CreateTempSubdirectory("darmaltoon-owner-publish-race-fixture-");
        try
        {
            var paths = new ApplicationPaths(root.FullName);
            await using var provider = new ServiceCollection().AddBusinessOSInfrastructure(paths)
                .AddBusinessOSPersistence().BuildServiceProvider();
            var store = new StandaloneAdminBootstrapStore(paths,
                provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
                provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>());
            var winner = Encoding.UTF8.GetBytes("existing pharmacy won the simulated publish race");

            await Assert.ThrowsAnyAsync<IOException>(() =>
                store.InitializeNewDatabaseAsync(Tenant, _ =>
                {
                    using var file = new FileStream(paths.DatabasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(winner);
                    return [1, 2, 3];
                }));
            Assert.Equal(winner, await File.ReadAllBytesAsync(paths.DatabasePath));
            Assert.Empty(Directory.EnumerateDirectories(paths.RootDirectory, ".owner-bootstrap-*"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Database_bootstrap_marker_blocks_legacy_initialization_even_without_licensing_files()
    {
        var root = Directory.CreateTempSubdirectory("darmaltoon-isolation-boundary-fixture-");
        try
        {
            var paths = new ApplicationPaths(root.FullName);
            await using var provider = new ServiceCollection().AddBusinessOSInfrastructure(paths)
                .AddBusinessOSPersistence().BuildServiceProvider();
            var store = new StandaloneAdminBootstrapStore(paths,
                provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
                provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>());
            Assert.False(StandaloneDatabaseBoundary.RequiresIsolatedHost(paths.DatabasePath));
            await store.InitializeNewDatabaseAsync(Tenant, _ => [42, 86, 17]);
            Assert.True(StandaloneDatabaseBoundary.RequiresIsolatedHost(paths.DatabasePath));
            Assert.False(File.Exists(paths.ActivationStatePath));

            var before = await File.ReadAllBytesAsync(paths.DatabasePath);
            var legacy = provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Persistence.ILocalDatabaseInitializer>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => legacy.InitializeAsync(Tenant));
            Assert.Equal(before, await File.ReadAllBytesAsync(paths.DatabasePath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Boundary_preserves_ordinary_legacy_databases_and_fails_closed_on_corruption()
    {
        var root = Directory.CreateTempSubdirectory("darmaltoon-legacy-boundary-fixture-");
        try
        {
            var paths = new ApplicationPaths(root.FullName);
            await using var provider = new ServiceCollection().AddBusinessOSInfrastructure(paths)
                .AddBusinessOSPersistence().BuildServiceProvider();
            var legacy = provider.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Persistence.ILocalDatabaseInitializer>();
            await legacy.InitializeAsync(Tenant);
            Assert.False(StandaloneDatabaseBoundary.RequiresIsolatedHost(paths.DatabasePath));
            var corrupt = Path.Combine(root.FullName, "corrupt.sqlite");
            await File.WriteAllTextAsync(corrupt, "not a SQLite database");
            Assert.True(StandaloneDatabaseBoundary.RequiresIsolatedHost(corrupt));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static (string Lease, string Grant, StandaloneAdminGrantVerifier Grants, SignedLeaseVerifier Leases, DateTimeOffset At)
        WindowsFixture(Key key)
    {
        if (Environment.GetEnvironmentVariable("DARMALTOON_USE_STANDALONE_ADMIN_VECTOR") != "1")
        {
            var local = Fixture(key);
            return (local.Lease, Grant(key, local.Lease), local.Grants, local.Leases, Now);
        }

        Assert.Equal("true", Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        Assert.Equal("github-hosted", Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT"));
        var temporary = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Assert.False(string.IsNullOrWhiteSpace(temporary));
        Assert.True(Path.IsPathFullyQualified(temporary!));
        var file = new FileInfo(Path.Combine(temporary!, "desktop-recovery-vector", "darmaltoon-standalone-admin-vector.json"));
        Assert.True(file.Exists && file.Length is > 0 and <= 16384 && (file.Attributes & FileAttributes.ReparsePoint) == 0);
        using var vector = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
        var root = vector.RootElement;
        string Read(string name) => root.GetProperty(name).GetString() ?? throw new InvalidOperationException();
        var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Read("public_key") });
        var leases = new SignedLeaseVerifier(options);
        return (Read("lease"), Read("grant"), new StandaloneAdminGrantVerifier(options, leases),
            leases, DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("trusted_now").GetInt64()));
    }

    private static (string Lease, StandaloneAdminGrantVerifier Grants, SignedLeaseVerifier Leases) Fixture(Key key)
    {
        var options = Options.Create(new LicenseApiOptions
        {
            SigningPublicKey = Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)),
        });
        var leases = new SignedLeaseVerifier(options);
        var lease = Sign(key, new
        {
            v = 1, purpose = "offline_lease", platform = "windows", tenant_id = Tenant,
            subscription_id = "sub-fixture", license_id = "lic-fixture", license_version = 2,
            activation_id = "activation-fixture", device_id = Device, plan_code = "fixture",
            subscription_status = "active", issued_at = Now.AddMinutes(-1).ToUnixTimeSeconds(),
            expires_at = Now.AddHours(1).ToUnixTimeSeconds(),
        });
        return (lease, new StandaloneAdminGrantVerifier(options, leases), leases);
    }

    private static string Grant(Key key, string lease, string edition = "desktop_only", bool cloudSync = false, string tenant = Tenant) =>
        Sign(key, new
        {
            v = 1, purpose = "standalone_admin_bootstrap", edition, platform = "windows", desktop_cloud_sync = cloudSync,
            grant_id = "owner-fixture-1", tenant_id = tenant, subscription_id = "sub-fixture", license_id = "lic-fixture",
            license_version = 2, activation_id = "activation-fixture", device_id = Device,
            lease_sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lease))),
            issued_at = Now.AddSeconds(-5).ToUnixTimeSeconds(), expires_at = Now.AddMinutes(2).ToUnixTimeSeconds(),
        });

    private static string Sign(Key key, object payload)
    {
        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        return "v1." + Encode(body) + "." + Encode(SignatureAlgorithm.Ed25519.Sign(key, body));
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Verifies CurrentUser DPAPI on Windows.";
        }
    }
}
