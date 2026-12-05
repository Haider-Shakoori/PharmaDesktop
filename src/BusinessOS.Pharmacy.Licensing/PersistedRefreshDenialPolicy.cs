using System.Security.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Raw evidence and trusted checkpoints for a future protected activation store.
/// A caller must read and write this as one aggregate with the exact activation.
/// </summary>
public sealed record PersistedRefreshDenial(
    string SignedToken,
    DateTimeOffset FirstVerifiedAt,
    DateTimeOffset LastTrustedCheckAt);

/// <summary>
/// Unwired, side-effect-free checks. Never removes an activation or a denial.
/// Failure requires online reconciliation rather than silently clearing state.
/// A future consumer must synchronize all readers and writers and distinguish
/// missing from corrupt evidence. Whole-store restore cannot be detected by
/// these checks (including local-administrator rollback of DPAPI-protected files);
/// separately anchored TPM or server state and signed recovery are not provided.
/// </summary>
public sealed class PersistedRefreshDenialPolicy(SignedRefreshDenialVerifier verifier)
{
    /// <summary>A first observation or replacement always requires a currently fresh signed token.</summary>
    public PersistedRefreshDenial Observe(
        string signedToken,
        ActivationState cached,
        string installationDeviceId,
        DateTimeOffset trustedNow,
        PersistedRefreshDenial? previous = null)
    {
        EnsureCacheClock(cached, trustedNow);
        var candidate = verifier.Verify(signedToken, cached, installationDeviceId, trustedNow);
        if (previous is null)
        {
            return new PersistedRefreshDenial(signedToken, trustedNow, trustedNow);
        }

        var existing = VerifyRetained(previous, cached, installationDeviceId, trustedNow);
        if (candidate.AuthorityRevision < existing.AuthorityRevision ||
            candidate.IssuedAt < existing.IssuedAt)
        {
            throw ReconciliationRequired();
        }

        if (candidate.AuthorityRevision == existing.AuthorityRevision)
        {
            if (!string.Equals(signedToken, previous.SignedToken, StringComparison.Ordinal))
            {
                throw ReconciliationRequired();
            }

            return previous with { LastTrustedCheckAt = trustedNow };
        }

        return new PersistedRefreshDenial(signedToken, trustedNow, trustedNow);
    }

    /// <summary>
    /// Recheck a previously accepted denial after restart without treating its
    /// first-observation deadline as automatic recovery. Retain returned state
    /// with the current protected aggregate before admitting later checks.
    /// </summary>
    public PersistedRefreshDenial Retain(
        PersistedRefreshDenial previous,
        ActivationState cached,
        string installationDeviceId,
        DateTimeOffset trustedNow)
    {
        _ = VerifyRetained(previous, cached, installationDeviceId, trustedNow);
        return previous with { LastTrustedCheckAt = trustedNow };
    }

    private SignedRefreshDenialEvidence VerifyRetained(
        PersistedRefreshDenial previous,
        ActivationState cached,
        string installationDeviceId,
        DateTimeOffset trustedNow)
    {
        ArgumentNullException.ThrowIfNull(previous);
        EnsureCacheClock(cached, trustedNow);
        if (previous.LastTrustedCheckAt < previous.FirstVerifiedAt || trustedNow < previous.LastTrustedCheckAt)
        {
            throw ReconciliationRequired();
        }

        // Keeping the raw token allows signature, exact lease bytes and
        // activation scope to be revalidated on every retained observation.
        return verifier.Verify(previous.SignedToken, cached, installationDeviceId, previous.FirstVerifiedAt);
    }

    private static void EnsureCacheClock(ActivationState cached, DateTimeOffset trustedNow)
    {
        ArgumentNullException.ThrowIfNull(cached);
        if (trustedNow < cached.LastTrustedLocalTime || trustedNow < cached.LastServerTime)
        {
            throw ReconciliationRequired();
        }
    }

    private static CryptographicException ReconciliationRequired() =>
        new("Persisted desktop refresh denial requires online reconciliation.");
}
