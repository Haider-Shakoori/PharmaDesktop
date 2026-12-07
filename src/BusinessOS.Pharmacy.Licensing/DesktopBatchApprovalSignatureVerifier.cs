using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

// Uses the same pinned Ed25519 trust root and exact JSON bytes as OfflineLeaseSigner.
// The approval store separately enforces the approval protocol and all identity claims.
public sealed class DesktopBatchApprovalSignatureVerifier : IScopedBatchApprovalSignatureVerifier
{
    private readonly PublicKey _key;

    public DesktopBatchApprovalSignatureVerifier(string trustedSigningPublicKey)
    {
        var raw = Convert.FromBase64String(trustedSigningPublicKey);
        if (raw.Length != SignatureAlgorithm.Ed25519.PublicKeySize ||
            Convert.ToBase64String(raw) != trustedSigningPublicKey)
            throw new ArgumentException("A canonical trusted Ed25519 public key is required.");
        _key = PublicKey.Import(SignatureAlgorithm.Ed25519, raw, KeyBlobFormat.RawPublicKey);
    }

    public bool Verify(byte[] payload, byte[] signature) =>
        signature.Length == SignatureAlgorithm.Ed25519.SignatureSize &&
        SignatureAlgorithm.Ed25519.Verify(_key, payload, signature);
}
