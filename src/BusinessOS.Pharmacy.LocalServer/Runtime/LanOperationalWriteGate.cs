using BusinessOS.Pharmacy.Application.Abstractions.Persistence;

namespace BusinessOS.Pharmacy.LocalServer.Runtime;

internal sealed class LanOperationalWriteGate(LanAccessGate access) : IPurchaseReceiptWriteGate
{
    public void DemandAdmission() => RequireAllowed(access.CurrentDecision);

    public void Commit(Action commit, CancellationToken cancellationToken) =>
        RequireAllowed(access.CompleteOperationalWrite(commit, cancellationToken));

    private static void RequireAllowed(LanAccessDecision decision)
    {
        if (decision != LanAccessDecision.Allowed)
            throw new OperationalWriteBlockedException(decision switch
            {
                LanAccessDecision.Expired => OperationalWriteBlock.Expired,
                LanAccessDecision.Denied => OperationalWriteBlock.Denied,
                _ => OperationalWriteBlock.VerificationRequired,
            });
    }
}
