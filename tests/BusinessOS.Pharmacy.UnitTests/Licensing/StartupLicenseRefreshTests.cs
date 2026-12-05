using System.Net;
using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class StartupLicenseRefreshTests
{
    private static readonly EntitlementSnapshot SignedFixture = new(
        "tenant", "subscription", "license", 1, "activation", "device", "STANDARD",
        SubscriptionState.Active, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7),
        new HashSet<string>());

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.ConnectionError)]
    public async Task TransportFailure_RereadsTheVerifiedCache(HttpRequestError error)
    {
        var service = new StubLicenseService(new LicenseApiException(
            "Temporary connection failure.", true, innerException: new HttpRequestException(error)));

        var refreshed = await StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(service);

        Assert.Same(SignedFixture, refreshed);
        Assert.Equal(1, service.CacheReads);
    }

    [Fact]
    public async Task HttpTimeout_DoesNotReuseAnExpiredCacheSnapshot()
    {
        var service = new StubLicenseService(new LicenseApiException(
            "Timeout.", true, innerException: new TaskCanceledException("Timeout.", new TimeoutException())))
        {
            Cached = null,
        };

        Assert.Null(await StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(service));
        Assert.Equal(1, service.CacheReads);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)]
    public async Task CompletedHttpResponse_DoesNotFallBackEvenWhenRetryable(HttpStatusCode status)
    {
        var error = new LicenseApiException("Received an HTTP response.", true, status);
        var service = new StubLicenseService(error);

        Assert.Same(error, await Assert.ThrowsAsync<LicenseApiException>(() =>
            StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(service)));
        Assert.Equal(0, service.CacheReads);
    }

    [Fact]
    public async Task TlsFailureAndInvalidLease_NeverUseCache()
    {
        var tls = new StubLicenseService(new LicenseApiException(
            "TLS validation failed.", true,
            innerException: new HttpRequestException(HttpRequestError.SecureConnectionError)));
        var invalidLease = new StubLicenseService(new CryptographicException("Lease signature is invalid."));

        await Assert.ThrowsAsync<LicenseApiException>(() => StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(tls));
        await Assert.ThrowsAsync<CryptographicException>(() => StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(invalidLease));
        Assert.Equal(0, tls.CacheReads);
        Assert.Equal(0, invalidLease.CacheReads);
    }

    [Fact]
    public async Task CallerCancellation_IsNotAnOutage()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = new StubLicenseService(new OperationCanceledException(cancellation.Token));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(service, cancellation.Token));
        Assert.Equal(0, service.CacheReads);
    }

    [Fact]
    public void RecognizesCurrentBackendDenialsWithoutDependingOnEnglishMessages()
    {
        var denied = new LicenseApiException("Fixture.", false, HttpStatusCode.UnprocessableEntity,
            new Dictionary<string, string[]> { ["license_key"] = ["Fixture rejection."] });
        var invalidRequest = new LicenseApiException("Fixture.", false, HttpStatusCode.UnprocessableEntity,
            new Dictionary<string, string[]> { ["device_id"] = ["Fixture validation."] });

        Assert.True(StartupLicenseRefresh.IsAuthoritativeRejection(denied));
        Assert.True(StartupLicenseRefresh.IsAuthoritativeRejection(
            new LicenseApiException("Fixture.", false, HttpStatusCode.Unauthorized)));
        Assert.False(StartupLicenseRefresh.IsAuthoritativeRejection(invalidRequest));
    }

    private sealed class StubLicenseService(Exception error) : ILicenseService
    {
        public EntitlementSnapshot? Cached { get; init; } = SignedFixture;
        public int CacheReads { get; private set; }

        public Task<EntitlementSnapshot?> GetCachedEntitlementAsync(CancellationToken cancellationToken = default)
        {
            CacheReads++;
            return Task.FromResult(Cached);
        }

        public Task<EntitlementSnapshot> ActivateAsync(string licenseKey, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<EntitlementSnapshot> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<EntitlementSnapshot>(error);
    }
}
