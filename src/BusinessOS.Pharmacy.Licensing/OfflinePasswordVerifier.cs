using System.Security.Cryptography;
using BCryptNet = BCrypt.Net.BCrypt;

namespace BusinessOS.Pharmacy.Licensing;

public interface IOfflinePasswordVerifier
{
    OfflinePasswordCredential Create(string password);
    bool Verify(string password, OfflinePasswordCredential credential);
}

public sealed class OfflinePasswordVerifier : IOfflinePasswordVerifier
{
    public const int DefaultWorkFactor = 12;
    public const int DefaultIterations = 600_000;
    public const int MinimumIterations = 100_000;
    public const int MaximumIterations = 1_500_000;
    public const int MaximumPasswordLength = 1024;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    public OfflinePasswordCredential Create(string password)
    {
        ValidatePassword(password);
        var salt = BCryptNet.GenerateSalt(DefaultWorkFactor);
        var hash = BCryptNet.HashPassword(password, salt);
        return new OfflinePasswordCredential(salt, hash, 0);
    }

    public bool Verify(string password, OfflinePasswordCredential credential)
    {
        if (string.IsNullOrEmpty(password) || password.Length > MaximumPasswordLength)
            return false;

        // New desktop credentials use the same bcrypt format as Laravel's
        // default password driver, but retain a separate desktop salt/hash.
        if (credential.Iterations == 0 &&
            credential.HashBase64.StartsWith("$2", StringComparison.Ordinal))
        {
            try { return BCryptNet.Verify(password, credential.HashBase64); }
            catch (BCrypt.Net.SaltParseException) { return false; }
        }

        // Backward-compatible verification for existing PBKDF2 desktop credentials.
        if (credential.Iterations is < MinimumIterations or > MaximumIterations)
            return false;

        try
        {
            var salt = Convert.FromBase64String(credential.SaltBase64);
            var expected = Convert.FromBase64String(credential.HashBase64);
            if (salt.Length != SaltSize || expected.Length != HashSize)
                return false;

            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, credential.Iterations,
                HashAlgorithmName.SHA256, expected.Length);
            try { return CryptographicOperations.FixedTimeEquals(actual, expected); }
            finally
            {
                CryptographicOperations.ZeroMemory(actual);
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(salt);
            }
        }
        catch (FormatException) { return false; }
    }

    private static void ValidatePassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (password.Length > MaximumPasswordLength)
            throw new ArgumentOutOfRangeException(nameof(password),
                $"Password length cannot exceed {MaximumPasswordLength} characters.");
    }
}
