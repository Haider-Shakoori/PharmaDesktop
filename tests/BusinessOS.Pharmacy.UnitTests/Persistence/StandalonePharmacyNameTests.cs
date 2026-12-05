using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Persistence;

public sealed class StandalonePharmacyNameTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("  Green Pharmacy  ", "Green Pharmacy")]
    [InlineData("دواخانه نمونه", "دواخانه نمونه")]
    [InlineData("ازمایښتي درملتون", "ازمایښتي درملتون")]
    [InlineData("دواخانه\u200cای", "دواخانه\u200cای")]
    public void Display_name_is_optional_and_keeps_valid_local_scripts(string? value, string? expected) =>
        Assert.Equal(expected, StandalonePharmacyName.Normalize(value));

    [Theory]
    [InlineData("First\nSecond")]
    [InlineData("Pharmacy\u202E123")]
    [InlineData("Pharmacy\u0007")]
    public void Display_name_does_not_allow_control_or_direction_override(string value) =>
        Assert.Throws<ArgumentException>(() => StandalonePharmacyName.Normalize(value));

    [Fact]
    public void Display_name_rejects_an_overlong_value_instead_of_truncating_it() =>
        Assert.Throws<ArgumentException>(() => StandalonePharmacyName.Normalize(new string('x', StandalonePharmacyName.MaxLength + 1)));
}
