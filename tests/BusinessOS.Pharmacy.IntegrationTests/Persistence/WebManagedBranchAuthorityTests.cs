using BusinessOS.Pharmacy.Persistence;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class WebManagedBranchAuthorityTests
{
    [Fact]
    public async Task NativeBranchAdministrationIsDeniedBeforeAccessingAnyDatabase()
    {
        // Null dependencies deliberately prove no local database or permission
        // service is consulted by a branch-administration command.
        var service = new StandaloneBranchService(null!, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync("NORTH", "North"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetActiveAsync("branch-id", true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetActiveAsync("branch-id", false));
    }
}
