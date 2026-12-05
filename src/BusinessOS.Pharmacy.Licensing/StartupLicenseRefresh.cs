using System.Net;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Domain.Licensing;

namespace BusinessOS.Pharmacy.Licensing;

public static class StartupLicenseRefresh
{
    public static async Task<EntitlementSnapshot?> RefreshWithOfflineFallbackAsync(
        ILicenseService licenseService,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await licenseService.RefreshAsync(cancellationToken);
        }
        catch (LicenseApiException exception)
            when (!cancellationToken.IsCancellationRequested && IsTransportUnavailable(exception))
        {
        }

        // Do not return the earlier snapshot: the signed offline window may have
        // expired during the network attempt. The service revalidates it now.
        cancellationToken.ThrowIfCancellationRequested();
        return await licenseService.GetCachedEntitlementAsync(cancellationToken);
    }

    public static bool IsAuthoritativeRejection(LicenseApiException exception) =>
        exception.StatusCode == HttpStatusCode.Unauthorized ||
        (exception.StatusCode == HttpStatusCode.UnprocessableEntity &&
            exception.ValidationErrors.ContainsKey("license_key"));

    internal static bool IsTransportUnavailable(LicenseApiException exception) =>
        exception.StatusCode is null &&
        (exception.InnerException is OperationCanceledException { InnerException: TimeoutException } ||
            exception.InnerException is HttpRequestException
            {
                HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError,
                StatusCode: null,
            });
}
