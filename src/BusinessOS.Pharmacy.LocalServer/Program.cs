using System.IO.Compression;
using System.Security.Cryptography;
#if DARMALTOON_LAN_REHEARSAL
using System.Net;
using BusinessOS.Pharmacy.LocalServer.Rehearsal;
#endif
using BusinessOS.Pharmacy.Application.Abstractions.Sales;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Application.Abstractions.Reports;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.DailyClosing;
using BusinessOS.Pharmacy.Application.Abstractions.Customers;
using BusinessOS.Pharmacy.Application.Abstractions.Accounting;
using System.Threading.RateLimiting;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Dashboard;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Api;
using BusinessOS.Pharmacy.LocalServer.Authentication;
using BusinessOS.Pharmacy.LocalServer.Discovery;
using BusinessOS.Pharmacy.LocalServer.Logging;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using BusinessOS.Pharmacy.LocalServer.Security;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;

#if DARMALTOON_LAN_REHEARSAL
if (args is ["denial-fence-record" or "denial-fence-restart" or "denial-fence-recover" or "denial-fence-recovered-offline" or "denial-fence-missing" or "denial-fence-corrupt"])
    return await LanDenialRestartFixture.RunAsync(args[0]);
if (args is ["runtime-php-archive-restart"])
    return await LanArchiveRestartFixture.RunAsync();
using var fixture = await LanBootFixture.CreateAsync(args);
var paths = fixture.Paths;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
});
fixture.Configure(builder.Configuration);
#else
#if DARMALTOON_BRANCH_LAN_PREVIEW
var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), "DarmaltoonBranchLanPreview"));
#else
var paths = new ApplicationPaths();
if (args is ["--standalone-v2-lan", var bind])
    return await BusinessOS.Pharmacy.LocalServer.Standalone.StandaloneLanHost.RunAsync(paths, bind);
if (args.FirstOrDefault() == "--standalone-v2-lan")
    return 78;
#endif
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
#endif
paths.EnsureCreated();

// A v2 standalone database must never be exposed by the old Windows Service
// composition, which has neither its device-bound keys nor its runtime fence.
// Until the same-user licensed LAN host is integrated, fail closed even if
// someone edits network configuration or leaves a legacy service installed.
if (File.Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName)) ||
    File.Exists(Path.Combine(paths.LicensingDirectory, "device-key-v2.provider")) ||
    StandaloneDatabaseBoundary.RequiresIsolatedHost(paths.DatabasePath))
{
    Console.Error.WriteLine("The installed standalone v2 pharmacy requires its own licensed LAN host. The legacy service cannot open it.");
    return 78;
}

var bootstrapConfigurationStore = new NetworkConfigurationStore(paths);
var networkConfiguration = await bootstrapConfigurationStore.LoadAsync();

if (networkConfiguration.Mode != DeploymentMode.Server)
{
    throw new InvalidOperationException(
        "BusinessOS Pharmacy Local Server can run only when this computer is configured as Main Pharmacy Server.");
}

#if !DARMALTOON_LAN_REHEARSAL
if (OperatingSystem.IsWindows())
{
    var networkProfile = await new WindowsLocalServerServiceController()
        .GetNetworkProfileStatusAsync();

    if (networkProfile.HasPublicNetwork &&
        !networkProfile.HasPrivateOrDomainNetwork)
    {
        throw new InvalidOperationException(
            "Darmaltoon Local Server will not listen on a Public-only Windows network. Mark the trusted pharmacy LAN as Private, then start the service again.");
    }
}

#endif

// Resolve only licensing before constructing a certificate, opening the
// tenant database or starting Kestrel and discovery.
var startupServices = new ServiceCollection();
startupServices.AddBusinessOSInfrastructure(paths);
startupServices.AddBusinessOSLicensing(builder.Configuration);
startupServices.AddConfiguredLanDenialFence(builder.Configuration);
startupServices.AddSingleton<LanStartupLicense>();
#if DARMALTOON_LAN_REHEARSAL
fixture.Configure(startupServices);
#endif
await using var preflight = startupServices.BuildServiceProvider();
var licenseCheck = preflight.GetRequiredService<LanStartupLicense>();
LanLicenseCheck? initial;
try
{
    initial = await licenseCheck.CheckAsync();
}
catch (Exception error) when (error is LicenseApiException or CryptographicException or IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or ArgumentException)
{
    // Do not log tokens, tenant data, or a provider's error body to the service console.
    initial = null;
}

if (initial is null)
{
#if DARMALTOON_LAN_REHEARSAL
    return await fixture.VerifyBlockedAsync();
#else
    Console.Error.WriteLine("The Main Pharmacy Server could not verify its licensing. Verify the activation in Darmaltoon before starting the LAN service.");
    return 78;
#endif
}

var entitlement = initial.Entitlement;
#if DARMALTOON_LAN_REHEARSAL
var timeline = fixture.Monotonic;
#else
var timeline = TimeProvider.System;
#endif
var access = new LanAccessGate(licenseCheck, preflight.GetRequiredService<IClock>(), timeline, initial);

var bootstrapSecrets = new WindowsNetworkSecretStore(paths);
var certificateProvider = new LocalServerCertificateProvider(paths, bootstrapSecrets);
using var certificate = await certificateProvider.GetOrCreateAsync();
var certificateSha256 = LocalServerCertificateProvider.Sha256Fingerprint(certificate);

#if !DARMALTOON_LAN_REHEARSAL
builder.Host.UseWindowsService(options =>
{
    options.ServiceName = "BusinessOS Pharmacy Local Server";
});
#endif

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
    options.Limits.MaxRequestHeaderCount = 64;
    options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);

#if DARMALTOON_LAN_REHEARSAL
    options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
#else
    options.ListenAnyIP(networkConfiguration.ServerPort, listen => listen.UseHttps(certificate));
#endif
});

builder.Services.AddBusinessOSInfrastructure(paths);
builder.Services.AddBusinessOSPersistence();
builder.Services.AddBusinessOSLicensing(builder.Configuration);

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IUserSessionService, RequestUserSessionService>();
builder.Services.AddSingleton<IPermissionAuthorizer, RequestPermissionAuthorizer>();
builder.Services.AddScoped<TerminalAuthenticationFilter>();
builder.Services.AddScoped<UserSessionAuthenticationFilter>();
builder.Services.AddScoped<LanUserAuthenticationService>();
#if DARMALTOON_BRANCH_LAN_PREVIEW
var branchLanPreview = builder.Configuration.GetValue<bool>("BusinessOS:BranchManagement:EnableLanScopePreview");
if (!branchLanPreview) return 78;
#else
var branchLanPreview = false;
#endif
if (branchLanPreview)
{
    builder.Services.AddSingleton<LanBranchScopePreview>();
#if DARMALTOON_BRANCH_LAN_PREVIEW
    builder.Services.AddSingleton(sp => new LanBranchStockPreview(
        sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PharmacyDbContext>>()));
#endif
}

builder.Services.AddSingleton<LocalServerRuntimeState>();
builder.Services.AddSingleton(access);
if (builder.Configuration.GetValue<bool>("BusinessOS:Licensing:InventoryAdjustmentCommitGuard"))
{
    // Intentionally off unless a staging operator opts in for this path.
    builder.Services.AddSingleton<IOperationalWriteGate, LanOperationalWriteGate>();
}
if (builder.Configuration.GetValue<bool>("BusinessOS:Licensing:PurchaseReceiptCommitGuard"))
{
    builder.Services.AddSingleton<IPurchaseReceiptWriteGate, LanOperationalWriteGate>();
}
builder.Services.AddHostedService<LanLicenseRevalidationWorker>();
builder.Services.AddSingleton<NetworkFileLogger>();
builder.Services.AddHostedService<UdpDiscoveryResponder>();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
    options.Level = CompressionLevel.Fastest);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("pairing", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    options.AddPolicy("lan", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 600,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 10,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }));
});

var app = builder.Build();

app.UseResponseCompression();
app.UseRateLimiter();
if (branchLanPreview)
{
    app.Use(async (http, next) =>
    {
        if (!http.Request.IsHttps || !LanBranchScopePreview.Allows(http.Request.Method, http.Request.Path.Value))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next();
    });
}

app.Use(async (context, next) =>
{
    context.Response.Headers["Cache-Control"] = "no-store";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    await next();
});

app.Use(async (context, next) =>
{
    var decision = access.CurrentDecision;
    if (decision != LanAccessDecision.Allowed)
    {
#if DARMALTOON_LAN_REHEARSAL
        if (decision == LanAccessDecision.Expired && await fixture.TryHandleExpiredReadAsync(context, access,
                app.Services.GetRequiredService<LocalServerRuntimeState>()))
            return;
#endif
        var (status, code) = decision switch
        {
            LanAccessDecision.Denied => (StatusCodes.Status403Forbidden, "lan_license_denied"),
            LanAccessDecision.Expired => (StatusCodes.Status423Locked, "lan_license_expired"),
            _ => (StatusCodes.Status503ServiceUnavailable, "lan_license_verification_required"),
        };
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { code, message = "The LAN license no longer authorizes this request." });
        return;
    }

    await next();
});

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (PermissionDeniedException)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new
        {
            message = "This pharmacy user does not have permission for this operation."
        });
    }
    catch (LicenseApiException exception)
    {
        context.Response.StatusCode = exception.IsRetryable
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status401Unauthorized;

        await context.Response.WriteAsJsonAsync(new { message = exception.Message });
    }
    catch (UnauthorizedAccessException)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { message = "This pharmacy user is not authorized for this operation." });
    }
    catch (ArgumentException exception)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { message = exception.Message });
    }
    catch (OperationalWriteBlockedException exception)
    {
        var (status, code) = exception.Reason switch
        {
            OperationalWriteBlock.Expired => (StatusCodes.Status423Locked, "lan_license_expired"),
            OperationalWriteBlock.Denied => (StatusCodes.Status403Forbidden, "lan_license_denied"),
            _ => (StatusCodes.Status503ServiceUnavailable, "lan_license_verification_required"),
        };
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { code, message = exception.Message });
    }
    catch (InvalidOperationException exception)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { message = exception.Message });
    }
});

#if DARMALTOON_BRANCH_LAN_PREVIEW
var localDatabase =
#endif
await app.Services
    .GetRequiredService<ILocalDatabaseInitializer>()
    .InitializeAsync(entitlement.TenantId);

#if DARMALTOON_LAN_REHEARSAL
await fixture.SeedArchiveIdentityAsync(entitlement.TenantId);
#endif

var identity = await app.Services
    .GetRequiredService<ILocalTerminalService>()
    .GetOrCreateServerIdentityAsync(
        entitlement.TenantId,
        networkConfiguration.ServerName);

networkConfiguration = networkConfiguration with
{
    ServerHost = Environment.MachineName,
    ServerId = identity.ServerId,
    ServerCertificateSha256 = certificateSha256,
    IsConfigured = true,
};

await app.Services
    .GetRequiredService<INetworkConfigurationStore>()
    .SaveAsync(networkConfiguration);

app.Services
    .GetRequiredService<LocalServerRuntimeState>()
    .Initialize(identity, networkConfiguration, certificateSha256);

var networkLog = app.Services.GetRequiredService<NetworkFileLogger>();
await networkLog.WriteAsync(
    "server.started",
    $"server_id={identity.ServerId}; host={Environment.MachineName}; port={networkConfiguration.ServerPort}");

app.Lifetime.ApplicationStopping.Register(() =>
{
    try
    {
        networkLog.WriteAsync(
                "server.stopping",
                $"server_id={identity.ServerId}")
            .GetAwaiter()
            .GetResult();
    }
    catch
    {
        // Shutdown logging must never block service termination.
    }
});

var local = app.MapGroup("/api/local/v1")
    .RequireRateLimiting("lan");

local.MapGet("/health", (LocalServerRuntimeState runtime) =>
{
    var state = runtime.Require();
    return Results.Ok(new LocalServerHealth(
        true,
        "v1",
        state.Identity.ServerId,
        DateTimeOffset.UtcNow));
});

local.MapGet("/server-info", (LocalServerRuntimeState runtime) =>
{
    var state = runtime.Require();
    return Results.Ok(new LocalServerInfoResponse(
        "BusinessOS.Pharmacy.LocalServer",
        "v1",
        typeof(LocalServerInfoResponse).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
        "1.0.0",
        state.Identity.ServerId,
        state.Identity.ServerName,
        Environment.MachineName,
        state.Configuration.ServerPort,
        state.CertificateSha256));
});

local.MapPost(
        "/pairing/complete",
        async (
            PairTerminalApiRequest request,
            ILocalTerminalService terminals,
            LocalServerRuntimeState runtime,
            NetworkFileLogger fileLog,
            CancellationToken cancellationToken) =>
        {
            var paired = await terminals.PairAsync(
                request.ToApplication(),
                cancellationToken);

            var state = runtime.Require();
            if (!string.Equals(
                    paired.TenantId,
                    state.Identity.TenantId,
                    StringComparison.Ordinal))
            {
                return Results.Conflict(new
                {
                    message = "The paired terminal does not belong to this pharmacy tenant."
                });
            }

            await fileLog.WriteAsync(
                "terminal.paired",
                $"terminal_id={paired.TerminalId}",
                cancellationToken);

            return Results.Ok(new PairTerminalApiResponse(
                paired.TerminalId,
                paired.TerminalSecret,
                paired.ServerId,
                paired.TenantId,
                paired.RegisteredAt));
        })
    .RequireRateLimiting("pairing");

var terminal = local.MapGroup(string.Empty);
terminal.AddEndpointFilter<TerminalAuthenticationFilter>();

terminal.MapPost(
    "/auth/login",
    async (
        LocalLoginRequest request,
        HttpContext http,
        LanUserAuthenticationService authentication,
        NetworkFileLogger fileLog,
        CancellationToken cancellationToken) =>
    {
        var registered = (RegisteredTerminal)http.Items[LanRequestKeys.Terminal]!;
        var result = await authentication.LoginAsync(
            registered.TerminalId,
            http.Request.Headers["X-BusinessOS-Terminal-Secret"].First()!,
            request.Email,
            request.Password,
            cancellationToken);

        await fileLog.WriteAsync(
            "user.login",
            $"terminal_id={registered.TerminalId}; user_id={result.User.Id}",
            cancellationToken);

        return Results.Ok(result);
    });

terminal.MapPost(
    "/terminals/heartbeat",
    (HttpContext http) =>
    {
        var registered = (RegisteredTerminal)http.Items[LanRequestKeys.Terminal]!;
        return Results.Ok(new TerminalHeartbeatResponse(
            registered.TerminalId,
            DateTimeOffset.UtcNow));
    });

var authorized = terminal.MapGroup(string.Empty);
authorized.AddEndpointFilter<UserSessionAuthenticationFilter>();
if (branchLanPreview)
{
#if DARMALTOON_BRANCH_LAN_PREVIEW
    authorized.MapGet("/branches/stock", async (HttpContext http, string? branch, string? revision,
        LanBranchScopePreview branches, LanBranchStockPreview stock, ILocalLanCredentialStore sessions, CancellationToken ct) =>
    {
        if (http.Items[LanRequestKeys.Session] is not LocalLanSessionPrincipal principal ||
            http.Items[LanRequestKeys.Terminal] is not RegisteredTerminal terminalRegistration ||
            terminalRegistration.TerminalId != principal.TerminalId ||
            !System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var authorization) ||
            !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(authorization.Parameter))
            return Results.Unauthorized();

        var sessionToken = authorization.Parameter;
        var terminalSecret = http.Request.Headers["X-BusinessOS-Terminal-Secret"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(terminalSecret)) return Results.Unauthorized();

        try
        {
            async Task<bool> Authenticate(CancellationToken token)
            {
                var current = await sessions.AuthenticateSessionAsync(principal.TerminalId, terminalSecret, sessionToken, token);
                return current is not null && current.SessionId == principal.SessionId &&
                    current.UserId == principal.UserId && current.TenantId == principal.TenantId &&
                    current.ExpiresAt == principal.ExpiresAt && current.Permissions.Contains("inventory.status");
            }

            var result = await stock.ReadAsync(principal, branch, revision, localDatabase, entitlement.ActivationId,
                entitlement.DeviceId, token => branches.ReadInventoryAccessAsync(principal, token),
                Authenticate, stamp => branches.IsCurrent(principal, stamp),
                () => access.CurrentDecision == LanAccessDecision.Allowed, ct);
            http.Response.Headers["Cache-Control"] = "private, no-store";
            return Results.Ok(result);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or HttpRequestException or
                                      System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or
                                      KeyNotFoundException or FormatException or Microsoft.Data.Sqlite.SqliteException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    });
#endif
    authorized.MapGet("/access/branch-scope", async (HttpContext http, LanBranchScopePreview branches, CancellationToken ct) =>
    {
        if (http.Items[LanRequestKeys.Session] is not LocalLanSessionPrincipal principal)
            return Results.Unauthorized();
        try
        {
            var catalog = await branches.ReadCurrentAsync(principal, ct);
            http.Response.Headers["Cache-Control"] = "private, no-store";
            return Results.Ok(catalog);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or HttpRequestException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    });
}

authorized.MapGet(
    "/medicines",
    async (
        string? search,
        string? categoryId,
        string? status,
        int? take,
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
    {
        bool? active = status?.ToLowerInvariant() switch
        {
            "active" => true,
            "inactive" => false,
            _ => null,
        };

        var result = await medicines.SearchAsync(
            new MedicineSearchFilter(
                search,
                categoryId,
                active,
                Math.Clamp(take ?? 250, 1, 1000)),
            cancellationToken);

        return Results.Ok(result);
    });

authorized.MapGet(
    "/medicines/references",
    async (
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
        Results.Ok(await medicines.GetReferenceDataAsync(cancellationToken)));

authorized.MapGet(
    "/medicines/{id}",
    async (
        string id,
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
    {
        var result = await medicines.GetAsync(id, cancellationToken);
        return result is null ? Results.NotFound() : Results.Ok(result);
    });

authorized.MapPost(
    "/medicines",
    async (
        SaveMedicineRequest request,
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
    {
        var id = await medicines.CreateAsync(request, cancellationToken);
        return Results.Ok(new MedicineCreateResponse(id));
    });

authorized.MapPost(
    "/medicine-categories",
    async (
        CreateCategoryRequest request,
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
    {
        var id = await medicines.CreateCategoryAsync(request.Name, cancellationToken);
        return Results.Ok(new MedicineCreateResponse(id));
    });

authorized.MapPost(
    "/manufacturers",
    async (
        CreateManufacturerRequest request,
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
    {
        var id = await medicines.CreateManufacturerAsync(
            request.Name,
            request.Country,
            cancellationToken);
        return Results.Ok(new MedicineCreateResponse(id));
    });

authorized.MapGet(
    "/dashboard",
    async (
        DateOnly businessDate,
        int? lowStockThreshold,
        int? nearExpiryDays,
        string? period,
        IPermissionAuthorizer permissions,
        ILocalDashboardQueryService dashboard,
        CancellationToken cancellationToken) =>
    {
        permissions.Demand("dashboard.view");

        var snapshot = await dashboard.GetSnapshotAsync(
            new DashboardQueryOptions(
                businessDate,
                lowStockThreshold ?? 10,
                nearExpiryDays ?? 90,
                string.IsNullOrWhiteSpace(period) ? "today" : period),
            cancellationToken);

        return Results.Ok(snapshot);
    });

authorized.MapPut(
    "/medicines/{id}",
    async (
        string id,
        SaveMedicineRequest request,
        IMedicineCatalogService medicines,
        CancellationToken cancellationToken) =>
    {
        await medicines.UpdateAsync(id, request, cancellationToken);
        return Results.NoContent();
    });


// Batch 18 operational LAN surface. Business rules remain server-authoritative.
authorized.MapPost("/inventory/defaults", async (IInventoryService service, CancellationToken ct) => { await service.EnsureDefaultsAsync(ct); return Results.NoContent(); });
authorized.MapGet("/inventory/references", async (IInventoryService service, CancellationToken ct) => Results.Ok(await service.GetReferenceDataAsync(ct)));
authorized.MapPost("/inventory/batches/search", async (InventoryBatchFilter filter, IInventoryService service, CancellationToken ct) => Results.Ok(await service.SearchBatchesAsync(filter, ct)));
authorized.MapGet("/inventory/summary", async (IInventoryService service, CancellationToken ct) => Results.Ok(await service.GetSummaryAsync(ct)));
authorized.MapGet("/inventory/batches/{id}", async (string id, IInventoryService service, CancellationToken ct) => { var result = await service.GetBatchAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapPost("/inventory/opening-stock", async (CreateOpeningStockRequest request, IInventoryService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CreateOpeningStockAsync(request, ct))));
authorized.MapPost("/inventory/adjust", async (InventoryAdjustmentRequest request, IInventoryService service, CancellationToken ct) => Results.Ok(await service.AdjustAsync(request, ct)));
authorized.MapPost("/inventory/change-status", async (ChangeBatchStatusRequest request, IInventoryService service, CancellationToken ct) => { await service.ChangeBatchStatusAsync(request, ct); return Results.NoContent(); });

authorized.MapPost("/suppliers/search", async (SupplierSearchFilter filter, ISupplierService service, CancellationToken ct) => Results.Ok(await service.SearchAsync(filter, ct)));
authorized.MapGet("/suppliers/summary", async (ISupplierService service, CancellationToken ct) => Results.Ok(await service.GetSummaryAsync(ct)));
authorized.MapGet("/suppliers/{id}", async (string id, ISupplierService service, CancellationToken ct) => { var result = await service.GetAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapPost("/suppliers", async (SaveSupplierRequest request, ISupplierService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CreateAsync(request, ct))));
authorized.MapPut("/suppliers/{id}", async (string id, SaveSupplierRequest request, ISupplierService service, CancellationToken ct) => { await service.UpdateAsync(id, request, ct); return Results.NoContent(); });

authorized.MapGet("/purchasing/references", async (IPurchasingService service, CancellationToken ct) => Results.Ok(await service.GetReferenceDataAsync(ct)));
authorized.MapPost("/purchasing/orders/search", async (PurchaseOrderSearchFilter filter, IPurchasingService service, CancellationToken ct) => Results.Ok(await service.SearchOrdersAsync(filter, ct)));
authorized.MapGet("/purchasing/orders/{id}", async (string id, IPurchasingService service, CancellationToken ct) => { var result = await service.GetOrderAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapPost("/purchasing/orders", async (CreatePurchaseOrderRequest request, IPurchasingService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CreateOrderAsync(request, ct))));
authorized.MapPost("/purchasing/complete", async (CompletePurchaseRequest request, IPurchasingService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CompletePurchaseAsync(request, ct))));
authorized.MapPost("/purchasing/orders/{id}/submit", async (string id, IPurchasingService service, CancellationToken ct) => { await service.SubmitOrderAsync(id, ct); return Results.NoContent(); });
authorized.MapPost("/purchasing/orders/{id}/approve", async (string id, IPurchasingService service, CancellationToken ct) => { await service.ApproveOrderAsync(id, ct); return Results.NoContent(); });
authorized.MapPost("/purchasing/orders/{id}/cancel", async (string id, IPurchasingService service, CancellationToken ct) => { await service.CancelOrderAsync(id, ct); return Results.NoContent(); });
authorized.MapPost("/purchasing/orders/{id}/receipts", async (string id, CaptureGoodsReceiptRequest request, IPurchasingService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CaptureGoodsReceiptAsync(id, request, ct))));
authorized.MapPost("/purchasing/receipts/{id}/post", async (string id, StockLocationApiRequest request, IPurchasingService service, CancellationToken ct) => { await service.PostGoodsReceiptAsync(id, request.StockLocationId, ct); return Results.NoContent(); });
authorized.MapPost("/purchasing/orders/{id}/invoices", async (string id, CreatePurchaseInvoiceRequest request, IPurchasingService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CreateInvoiceAsync(id, request, ct))));
authorized.MapPost("/purchasing/invoices/{id}/payments", async (string id, RecordSupplierPaymentRequest request, IPurchasingService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.RecordSupplierPaymentAsync(id, request, ct))));

authorized.MapPost("/customers/search", async (CustomerSearchFilter filter, ICustomerService service, CancellationToken ct) => Results.Ok(await service.SearchAsync(filter, ct)));
authorized.MapGet("/customers/summary", async (ICustomerService service, CancellationToken ct) => Results.Ok(await service.GetSummaryAsync(ct)));
authorized.MapGet("/customers/{id}", async (string id, ICustomerService service, CancellationToken ct) => { var result = await service.GetAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapPost("/customers", async (SaveCustomerRequest request, ICustomerService service, CancellationToken ct) => Results.Ok(new MedicineCreateResponse(await service.CreateAsync(request, ct))));
authorized.MapPut("/customers/{id}", async (string id, SaveCustomerRequest request, ICustomerService service, CancellationToken ct) => { await service.UpdateAsync(id, request, ct); return Results.NoContent(); });

authorized.MapGet("/pos/references", async (IPosService service, CancellationToken ct) => Results.Ok(await service.GetReferenceDataAsync(ct)));
authorized.MapPost("/pos/products/search", async (PosProductSearchFilter filter, IPosService service, CancellationToken ct) => Results.Ok(await service.SearchProductsAsync(filter, ct)));
authorized.MapPost("/pos/checkout", async (PosCheckoutRequest request, IPosService service, CancellationToken ct) => Results.Ok(await service.CheckoutAsync(request, ct)));
authorized.MapPost("/pos/sales/search", async (SaleSearchFilter filter, IPosService service, CancellationToken ct) => Results.Ok(await service.SearchSalesAsync(filter, ct)));
authorized.MapGet("/pos/sales/{id}", async (string id, IPosService service, CancellationToken ct) => { var result = await service.GetSaleAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapGet("/pos/top-products", async (string stockLocationId, int? take, int? days, IPosService service, CancellationToken ct) => Results.Ok(await service.GetTopProductsAsync(stockLocationId, take ?? 10, days ?? 30, ct)));

authorized.MapPost("/returns/returnable-sales/search", async (SaleSearchFilter filter, ISaleReturnService service, CancellationToken ct) => Results.Ok(await service.SearchReturnableSalesAsync(filter, ct)));
authorized.MapGet("/returns/returnable-sales/{id}", async (string id, ISaleReturnService service, CancellationToken ct) => { var result = await service.GetReturnableSaleAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapPost("/returns/process", async (ProcessSaleReturnRequest request, ISaleReturnService service, CancellationToken ct) => Results.Ok(await service.ProcessAsync(request, ct)));
authorized.MapPost("/returns/search", async (SaleReturnSearchFilter filter, ISaleReturnService service, CancellationToken ct) => Results.Ok(await service.SearchReturnsAsync(filter, ct)));
authorized.MapGet("/returns/{id}", async (string id, ISaleReturnService service, CancellationToken ct) => { var result = await service.GetReturnAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });

authorized.MapPost("/expenses/defaults", async (IExpenseService service, CancellationToken ct) => { await service.EnsureDefaultsAsync(ct); return Results.NoContent(); });
authorized.MapGet("/expenses/references", async (IExpenseService service, CancellationToken ct) => Results.Ok(await service.GetReferenceDataAsync(ct)));
authorized.MapPost("/expenses/categories", async (string name, IExpenseService service, CancellationToken ct) => Results.Ok(await service.CreateCategoryAsync(name, ct)));
authorized.MapPost("/expenses", async (PostExpenseRequest request, IExpenseService service, CancellationToken ct) => Results.Ok(await service.PostAsync(request, ct)));
authorized.MapPost("/expenses/{id}/reverse", async (string id, ReasonApiRequest request, IExpenseService service, CancellationToken ct) => Results.Ok(await service.ReverseAsync(id, request.Reason, ct)));
authorized.MapPost("/expenses/{id}/amend", async (string id, ExpenseAmendApiRequest request, IExpenseService service, CancellationToken ct) => Results.Ok(await service.AmendAsync(id, request.Expense, request.Reason, ct)));
authorized.MapPost("/expenses/search", async (ExpenseSearchFilter filter, IExpenseService service, CancellationToken ct) => Results.Ok(await service.SearchAsync(filter, ct)));
authorized.MapGet("/expenses/{id}", async (string id, IExpenseService service, CancellationToken ct) => { var result = await service.GetAsync(id, ct); return result is null ? Results.NotFound() : Results.Ok(result); });
authorized.MapGet("/expenses/{id}/journals", async (string id, IExpenseService service, CancellationToken ct) => Results.Ok(await service.GetJournalsAsync(id, ct)));

authorized.MapGet("/closing/references", async (IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.GetReferenceDataAsync(ct)));
authorized.MapPost("/closing/workspace", async (ClosingWorkspaceApiRequest request, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.GetWorkspaceAsync(request.StockLocationId, request.BusinessDate, ct)));
authorized.MapPost("/closing/shifts/open", async (OpenShiftApiRequest request, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.OpenShiftAsync(request.StockLocationId, request.OpeningCash, ct)));
authorized.MapPost("/closing/shifts/{id}/close", async (string id, CloseShiftApiRequest request, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.CloseShiftAsync(id, request.CountedCash, request.Notes, ct)));
authorized.MapPost("/closing/finalize", async (FinalizeClosingApiRequest request, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.FinalizeAsync(request.StockLocationId, request.CountedCash, request.Notes, ct)));
authorized.MapPost("/closing/{id}/approve", async (string id, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.ApproveAsync(id, ct)));
authorized.MapPost("/closing/{id}/reopen", async (string id, ReasonApiRequest request, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.ReopenAsync(id, request.Reason, ct)));
authorized.MapPost("/closing/sales-blocked", async (SalesBlockedApiRequest request, IDailyClosingService service, CancellationToken ct) => Results.Ok(await service.SalesBlockedAsync(request.StockLocationId, request.BusinessDate, ct)));

authorized.MapPost("/reports/workspace", async (ReportRange range, IPharmacyReportService service, CancellationToken ct) => Results.Ok(await service.GetAsync(range, ct)));
authorized.MapPost("/reports/csv", async (ReportCsvApiRequest request, IPharmacyReportService service, CancellationToken ct) => Results.Ok(await service.BuildCsvAsync(request.Type, request.Range, ct)));

#if DARMALTOON_LAN_REHEARSAL
await using var ownedApp = app;
return await fixture.VerifyHealthyAsync(app, identity.ServerId, certificateSha256, access);
#else
await app.RunAsync();
return 0;
#endif
