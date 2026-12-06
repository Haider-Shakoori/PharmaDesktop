using System.Net;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Classify a received HTTP rejection separately from loss of transport.
/// Never expose the server response body or supplied credentials.</summary>
public sealed class StandaloneAuthorityException(HttpStatusCode status) :
    HttpRequestException("The standalone licensing authority did not accept the request.", null, status)
{
    public bool IsTemporary => StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
        (int)status is >= 500 and <= 599;
}

internal static class StandaloneVerificationFailure
{
    public static bool IsTemporary(Exception error, CancellationToken ct) =>
        error is StandaloneAuthorityException server ? server.IsTemporary :
        error is OperationCanceledException ? !ct.IsCancellationRequested :
        error is HttpRequestException http && http.StatusCode is null &&
            http.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded;
}
