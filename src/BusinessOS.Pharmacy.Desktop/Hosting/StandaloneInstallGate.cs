using System.IO;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Only one normal standalone host may use the installation at a time.</summary>
internal sealed class StandaloneInstallGate : IDisposable
{
    private readonly FileStream _lease;
    public StandaloneInstallGate(IApplicationPaths paths)
    {
        Directory.CreateDirectory(paths.LicensingDirectory);
        _lease = new FileStream(Path.Combine(paths.LicensingDirectory, "standalone-v2.host.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public void Dispose() => _lease.Dispose();
}
