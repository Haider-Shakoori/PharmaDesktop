namespace BusinessOS.Pharmacy.Application.Abstractions.Persistence;

public enum OperationalWriteBlock
{
    Expired,
    Denied,
    VerificationRequired,
}

public sealed class OperationalWriteBlockedException(OperationalWriteBlock reason)
    : InvalidOperationException("Licensing does not allow this operational write.")
{
    public OperationalWriteBlock Reason { get; } = reason;
}

/// <summary>Optional, host-scoped authorization for explicit operational transactions.</summary>
public interface IOperationalWriteGate
{
    void DemandAdmission();
    void Commit(Action commit, CancellationToken cancellationToken);
}

/// <summary>Separate switch for purchase paths that post received stock.</summary>
public interface IPurchaseReceiptWriteGate : IOperationalWriteGate
{
}
