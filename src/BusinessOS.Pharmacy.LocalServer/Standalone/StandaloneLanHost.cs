using System.Net;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using System.Runtime.Versioning;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Api;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using BusinessOS.Pharmacy.LocalServer.Security;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Standalone;

/// <summary>
/// Same Windows user as the licensed pharmacy. Deliberately does not use the
/// legacy service host, operational cloud clients, or operational HTTP routes.
/// An operator must explicitly start the preview on a specific local address.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class StandaloneLanHost
{
    public static async Task<int> RunAsync(ApplicationPaths paths, string addressText)
    {
        if (!OperatingSystem.IsWindows()) return 78;
        try { return await RunAuthorizedAsync(paths, addressText); }
        catch (Exception e) when (e is LicenseApiException or IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException or ArgumentException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine("The licensed standalone LAN preview could not start safely.");
            return 78;
        }
    }

    private static async Task<int> RunAuthorizedAsync(ApplicationPaths paths, string addressText)
    {
        if (!StandaloneLanScope.TryBind(addressText, out var address) || !File.Exists(paths.DatabasePath) ||
            !File.Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName)))
            return 78;

        var network = await new NetworkConfigurationStore(paths).LoadAsync();
        if (network.Mode != DeploymentMode.Standalone) return 78;
        var loopback = IPAddress.IsLoopback(address);
        if (!loopback && !await PrivateNetworkAsync()) return 78;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        if (!builder.Configuration.GetValue<bool>("BusinessOS:Licensing:EnableStandaloneV2LanPreview"))
            return 78;
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var services = builder.Services;
        services.AddBusinessOSInfrastructure(paths);
        services.AddBusinessOSLicensing(builder.Configuration, standalone: true);
        services.AddBusinessOSPersistence(isolateCloud: true, enforceStandaloneWrites: true);
        services.AddSingleton<IStandaloneAdminBootstrapStore, StandaloneAdminBootstrapStore>();
        services.AddSingleton<IStandaloneAccessStore, StandaloneAccessStore>();

        services.AddSingleton<StandaloneAccessAuthority>();
        services.AddSingleton<StandaloneOwnerSessionService>();
        services.AddSingleton<LocalServerRuntimeState>();
        services.AddScoped<TerminalAuthenticationFilter>();
        services.AddScoped<UserSessionAuthenticationFilter>();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 8, Window = TimeSpan.FromMinutes(1) }));
            options.AddPolicy("lan", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
        });

        // Load the protected key, signed allocation and exact confirmed DB identity
        // before touching operational state or opening any listener.
        await using var licensing = CreatePreflight(paths, builder.Configuration);
        var runtime = licensing.GetRequiredService<StandaloneRuntimeLicense>();
        await runtime.StartAsync();
        var identity = runtime.Identity;
        if (!runtime.CanWrite || identity is null || !StandaloneLanScope.Allows(identity, identity))
            return 78;
        var scope = identity;
        services.AddSingleton(runtime);
        services.AddSingleton<IStandaloneWriteGuard>(runtime);

        var certificateProvider = new LocalServerCertificateProvider(paths, new WindowsNetworkSecretStore(paths));
        using var certificate = await certificateProvider.GetOrCreateAsync();
        var fingerprint = LocalServerCertificateProvider.Sha256Fingerprint(certificate);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 16 * 1024;
            k.Limits.MaxRequestHeadersTotalSize = 8192;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            k.Listen(address, network.ServerPort, listen => listen.UseHttps(certificate));
            if (!loopback) k.Listen(IPAddress.Loopback, network.ServerPort, listen => listen.UseHttps(certificate));
        });

        await using var app = builder.Build();
        if (!runtime.CanWrite || !StandaloneLanScope.Allows(scope, runtime.Identity))
            return 78;
        var terminals = app.Services.GetRequiredService<ILocalTerminalService>();
        var server = await terminals.GetOrCreateServerIdentityAsync(scope.TenantId, network.ServerName);
        app.Services.GetRequiredService<LocalServerRuntimeState>().Initialize(server, network, fingerprint);
        var privateNetwork = loopback || await PrivateNetworkAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
        var polling = PollAsync(runtime, loopback, allowed => Volatile.Write(ref privateNetwork, allowed), stop.Token);
        try
        {
            app.Use(async (http, next) =>
            {
                http.Response.Headers["Cache-Control"] = "no-store";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                var localControl = StandaloneLanScope.IsLocalControlPlane(http.Connection.LocalIpAddress, http.Connection.RemoteIpAddress);
                var networkPeer = !loopback && Equals(http.Connection.LocalIpAddress, address)
                    && Volatile.Read(ref privateNetwork) && StandaloneLanScope.AllowsPeer(address, http.Connection.RemoteIpAddress);
                if (!http.Request.IsHttps || (!localControl && !networkPeer) ||
                    !runtime.CanWrite || !StandaloneLanScope.Allows(scope, runtime.Identity))
                {
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                try { await next(); }
                catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or ArgumentException or CryptographicException)
                {
                    if (http.Response.HasStarted) throw;
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                }
            });
            app.UseRateLimiter();
            var local = app.MapGroup("/api/local/v1").RequireRateLimiting("lan");
            local.MapGet("/health", () => new LocalServerHealth(true, "v1", server.ServerId, DateTimeOffset.UtcNow));
            local.MapGet("/server-info", () => new LocalServerInfoResponse(
                "BusinessOS.Pharmacy.LocalServer", "v1",
                typeof(StandaloneLanHost).Assembly.GetName().Version?.ToString(3) ?? "1.0.13",
                "1.0.13", server.ServerId, server.ServerName, Environment.MachineName, network.ServerPort, fingerprint));
            local.MapPost("/standalone/pairing-code", async (HttpContext http, LocalLoginRequest request,
                StandaloneOwnerSessionService credentials, CancellationToken ct) =>
            {
                // Never permit administrator pairing-code creation on the network.
                if (!StandaloneLanScope.IsLocalControlPlane(http.Connection.LocalIpAddress, http.Connection.RemoteIpAddress) ||
                    !ValidLogin(request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                var owner = await credentials.LoginAsync(request.Email, request.Password, allowOfflineSignIn: true, ct);
                if (!owner.Roles.Contains("owner") || !runtime.CanWrite || !StandaloneLanScope.Allows(scope, runtime.Identity))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return Results.Ok(await terminals.CreatePairingCodeAsync(TimeSpan.FromMinutes(5), ct));
            }).RequireRateLimiting("auth");
            local.MapPost("/pairing/complete", async (PairTerminalApiRequest request, CancellationToken ct) =>
            {
                var result = await terminals.PairAsync(request.ToApplication(), ct);
                return Results.Ok(new PairTerminalApiResponse(result.TerminalId, result.TerminalSecret,
                    result.ServerId, result.TenantId, result.RegisteredAt));
            }).RequireRateLimiting("auth");
            var terminal = local.MapGroup(string.Empty);
            terminal.AddEndpointFilter<TerminalAuthenticationFilter>();
            terminal.AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                var entitlement = runtime.Identity;
                if (!runtime.CanWrite || !StandaloneLanScope.Allows(scope, entitlement))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var registrations = await terminals.ListAsync(http.RequestAborted);
                var admitted = registrations.Where(item => item.IsActive && item.RevokedAt is null)
                    .OrderBy(item => item.RegisteredAt).ThenBy(item => item.TerminalId, StringComparer.Ordinal)
                    .Take(entitlement!.MaxLanTerminals).Any(item => item.TerminalId == Registered(http).TerminalId);
                return admitted ? await next(context) : Results.StatusCode(StatusCodes.Status403Forbidden);
            });
            terminal.MapPost("/terminals/heartbeat", (HttpContext http) =>
                new TerminalHeartbeatResponse(Registered(http).TerminalId, DateTimeOffset.UtcNow));
            terminal.MapPost("/auth/login", async (HttpContext http, LocalLoginRequest request,
                StandaloneOwnerSessionService credentials, ILocalLanCredentialStore sessions,
                IClock clock, CancellationToken ct) =>
            {
                if (!ValidLogin(request)) return Results.Unauthorized();
                var user = await credentials.LoginAsync(request.Email, request.Password, allowOfflineSignIn: true, ct);
                if (!runtime.CanWrite || !StandaloneLanScope.Allows(scope, runtime.Identity) || user.TenantId != server.TenantId ||
                    user.ActivationId != scope.ActivationId || user.DeviceId != scope.DeviceId || user.Roles.Contains("owner"))
                    return Results.Unauthorized();
                var now = clock.UtcNow;
                var lease = DateTimeOffset.FromUnixTimeSeconds(runtime.Identity!.ExpiresAt);
                var expiry = new[] { now.AddMinutes(15), user.ExpiresAt, lease }.Min();
                if (expiry <= now) return Results.Unauthorized();
                var principal = new LocalLanSessionPrincipal("", Registered(http).TerminalId, user.UserId, user.TenantId,
                    user.Name, user.Email, user.Roles, user.Permissions, now, expiry, null);
                var session = await sessions.CreateSessionAsync(principal,
                    http.Request.Headers["X-BusinessOS-Terminal-Secret"].First()!, expiry - now, ct);
                return Results.Ok(new LocalLoginResponse(session.SessionToken, session.Principal.ExpiresAt,
                    new LocalUserResponse(user.UserId, user.Name, user.Email, user.Roles, user.Permissions)));
            }).RequireRateLimiting("auth");
            terminal.MapPost("/auth/session/validate", async (HttpContext http, StandaloneAccessAuthority staff, CancellationToken ct) =>
            {
                if (http.Items[LanRequestKeys.Session] is not LocalLanSessionPrincipal session ||
                    !await staff.ValidateLanStaffSessionAsync(session, ct))
                    return Results.Unauthorized();

                return Results.NoContent();
            }).AddEndpointFilter<UserSessionAuthenticationFilter>();
            // No pharmacy read/write routes yet. The legacy route graph is not
            // mounted here; there is no fallthrough to cloud or unguarded writes.
            await ((IHost)app).RunAsync(stop.Token);
            return 0;
        }
        finally
        {
            await stop.CancelAsync();
            try { await polling; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static RegisteredTerminal Registered(HttpContext http) => (RegisteredTerminal)http.Items[LanRequestKeys.Terminal]!;
    private static bool ValidLogin(LocalLoginRequest request) =>
        request.Email is { Length: > 0 and <= 254 } && request.Password is { Length: > 0 and <= 1024 };

    private static ServiceProvider CreatePreflight(ApplicationPaths paths, IConfiguration config)
    {
        var services = new ServiceCollection();
        services.AddBusinessOSInfrastructure(paths);
        services.AddBusinessOSLicensing(config, standalone: true);
        services.AddSingleton<HttpClient>(_ => StandaloneActivationClient.CreateLicensingHttpClient());
        services.AddSingleton(sp => new StandaloneActivationClient(sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<IOptions<LicenseApiOptions>>().Value.SigningPublicKey));
        services.AddSingleton<WindowsStandaloneEntitlementStore>();
        services.AddSingleton<StandaloneActivationCoordinator>();
        services.AddSingleton<IStandaloneAdminBootstrapStore, StandaloneAdminBootstrapStore>();
        services.AddSingleton<StandaloneRuntimeLicense>();
        return services.BuildServiceProvider();
    }

    private static async Task<bool> PrivateNetworkAsync(CancellationToken ct = default)
    {
        var state = await new WindowsLocalServerServiceController().GetNetworkProfileStatusAsync(ct);
        return state.IsWindows && state.HasConnectedNetwork && state.HasPrivateOrDomainNetwork && !state.HasPublicNetwork;
    }

    private static async Task PollAsync(StandaloneRuntimeLicense runtime, bool loopback,
        Action<bool> networkAllowed, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                networkAllowed(loopback || await PrivateNetworkAsync(ct));
                await runtime.PollAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { networkAllowed(false); }
        }
    }
}
