namespace BusinessOS.Pharmacy.Application.Abstractions.Branches;

// Verify exact bytes with a separately configured trust root. Implementations must
// never accept a public key supplied by the approval document itself.
public interface IScopedBatchApprovalSignatureVerifier
{
    bool Verify(byte[] payload, byte[] signature);
}
