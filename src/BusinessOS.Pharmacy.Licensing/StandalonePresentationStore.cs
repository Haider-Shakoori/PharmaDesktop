using System.Runtime.Versioning;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Read-only adapter for existing display components. Never stores or
/// returns a legacy bearer token; operational authority remains the runtime.</summary>
[SupportedOSPlatform("windows")]
public sealed class StandalonePresentationStore(StandaloneRuntimeLicense runtime) : IActivationStore
{
    public Task<ActivationState?> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = runtime.Identity;
        return Task.FromResult<ActivationState?>(identity is null ? null : new ActivationState(
            string.Empty, identity.DeviceId, DateTimeOffset.FromUnixTimeSeconds(identity.IssuedAt),
            DateTimeOffset.FromUnixTimeSeconds(identity.IssuedAt), StandaloneRuntimeLicense.Snapshot(identity),
            SubscriptionHealth: runtime.CanWrite ? identity.Status : "expired"));
    }
    public Task SaveAsync(ActivationState state, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Use the standalone licensing authority.");
    public Task ClearAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Use authorized standalone recovery.");
}
