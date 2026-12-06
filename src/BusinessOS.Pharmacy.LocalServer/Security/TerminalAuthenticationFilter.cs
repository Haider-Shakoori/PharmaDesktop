using BusinessOS.Pharmacy.Application.Abstractions.Networking;

namespace BusinessOS.Pharmacy.LocalServer.Security;

public sealed class TerminalAuthenticationFilter(
    ILocalTerminalService terminals,
    ILogger<TerminalAuthenticationFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var ids = http.Request.Headers["X-BusinessOS-Terminal-Id"];
        var secrets = http.Request.Headers["X-BusinessOS-Terminal-Secret"];
        var terminalId = ids.Count == 1 ? ids[0] : null;
        var terminalSecret = secrets.Count == 1 ? secrets[0] : null;

        if (string.IsNullOrWhiteSpace(terminalId) ||
            string.IsNullOrWhiteSpace(terminalSecret))
        {
            return Results.Unauthorized();
        }

        RegisteredTerminal? terminal;

        try
        {
            terminal = await terminals.AuthenticateTerminalAsync(
                terminalId,
                terminalSecret,
                http.RequestAborted);
        }
        catch (ArgumentException)
        {
            return Results.Unauthorized();
        }

        if (terminal is null)
        {
            logger.LogWarning("Rejected LAN request from an unregistered or revoked terminal.");
            return Results.Unauthorized();
        }

        http.Items[LanRequestKeys.Terminal] = terminal;

        if (terminal.LastSeenAt is null ||
            DateTimeOffset.UtcNow - terminal.LastSeenAt > TimeSpan.FromSeconds(30))
        {
            await terminals.TouchAsync(terminal.TerminalId, http.RequestAborted);
        }

        return await next(context);
    }
}
