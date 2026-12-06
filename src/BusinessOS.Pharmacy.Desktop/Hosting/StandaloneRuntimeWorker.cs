using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal sealed class StandaloneRuntimeWorker(StandaloneRuntimeLicense runtime,
    ILogger<StandaloneRuntimeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await runtime.PollAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { logger.LogWarning("Standalone verification failed; operational writes remain closed."); }
        }
    }
}
