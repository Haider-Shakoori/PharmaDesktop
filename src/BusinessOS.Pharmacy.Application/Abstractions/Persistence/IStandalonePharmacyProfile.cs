using System.Globalization;
using System.Text;

namespace BusinessOS.Pharmacy.Application.Abstractions.Persistence;

/// <summary>Local display only; never an activation or tenancy authority.</summary>
public interface IStandalonePharmacyProfile
{
    Task<LocalDatabaseIdentity> InitializeWithProfileAsync(
        string tenantId, string? displayName, CancellationToken cancellationToken = default);

    Task<string?> GetDisplayNameAsync(string tenantId, CancellationToken cancellationToken = default);
}

public static class StandalonePharmacyName
{
    public const int MaxLength = 120;

    public static string? Normalize(string? value)
    {
        if (value is null) return null;
        if (value.Length > MaxLength * 2)
            throw new ArgumentException("The pharmacy name is too long.", nameof(value));

        var name = value.Trim().Normalize(NormalizationForm.FormC);
        if (name.Length == 0) return null;
        if (name.Length > MaxLength)
            throw new ArgumentException("The pharmacy name is too long.", nameof(value));

        foreach (var rune in name.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                category == UnicodeCategory.Format && rune.Value is not (0x200C or 0x200D))
                throw new ArgumentException("The pharmacy name contains unsupported control characters.", nameof(value));
        }

        return name;
    }
}
