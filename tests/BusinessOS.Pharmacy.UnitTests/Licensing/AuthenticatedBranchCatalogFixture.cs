using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

// Exercise the same authenticated catalog parser used by the production client.
// No test bypass or mutable session binding is added to the production assembly.
internal static class AuthenticatedBranchCatalogFixture
{
    internal static DesktopBranchCatalog Bind(DesktopBranchCatalog catalog, DesktopSessionState state)
    {
        using var http = new HttpClient(new Handler(catalog));
        return new DesktopBranchCatalogClient(http, new Store(state), new Verifier(state.User))
            .ReadAsync().GetAwaiter().GetResult();
    }

    private sealed class Store(DesktopSessionState state) : IUserSessionStore
    {
        public Task<DesktopSessionState?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DesktopSessionState?>(state);
        public Task SaveAsync(DesktopSessionState state, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Verifier(UserSessionSnapshot user) : ISignedDesktopSessionVerifier
    {
        public UserSessionSnapshot Verify(string token) => user;
    }

    private sealed class Handler(DesktopBranchCatalog catalog) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(new { data = new
            {
                schema_version = 1, tenant_id = catalog.TenantId, user_id = catalog.UserId,
                mode = "assigned", enforcement = "preview_only", revision = catalog.Revision,
                branch_ids = catalog.Branches.Select(b => b.Id),
                location_ids = catalog.Locations.Select(l => l.Id),
                branches = catalog.Branches.Select(b => new { id = b.Id, code = b.Code, name = b.Name }),
                locations = catalog.Locations.Select(l => new { id = l.Id, branch_id = l.BranchId }),
            }});
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
