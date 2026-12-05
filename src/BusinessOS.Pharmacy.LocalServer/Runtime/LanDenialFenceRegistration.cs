using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Runtime;

internal static class LanDenialFenceRegistration
{
    internal static void AddConfiguredLanDenialFence(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>($"{LicenseApiOptions.SectionName}:{nameof(LicenseApiOptions.EnableProtectedLanDenialFence)}"))
            return;

        services.AddSingleton<ILanRefreshDenialFence>(provider =>
        {
            var paths = provider.GetRequiredService<IApplicationPaths>();
            return new WindowsLanProtectedDenialFence(
                Path.Combine(paths.LicensingDirectory, WindowsLanProtectedDenialFence.DirectoryName),
                provider.GetRequiredService<IOptions<LicenseApiOptions>>(),
                provider.GetRequiredService<ISignedLeaseVerifier>());
        });
    }
}
