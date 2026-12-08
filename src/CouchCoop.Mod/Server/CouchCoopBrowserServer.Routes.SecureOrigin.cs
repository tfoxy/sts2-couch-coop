using System.Net;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private async Task HandleDirectIpSeatRouteAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        // This endpoint authorizes no new identity: it accepts only a locally provisioned leaf bundle.
        var refresh = string.Equals(request.Path, SecureOriginEndpoint.RefreshDirectIpRoute, StringComparison.Ordinal);
        if ((refresh ? _isHeadlessClient || RefreshDirectIpSeatMaterialAsync is null : !_isHeadlessClient || EnableDirectIpSeatAsync is null)
            || !string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            || !IPAddress.IsLoopback(remoteAddress) || request.Header("Origin") is not null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound, "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }
        var preparation = new DirectIpSeatPreparation(
            request.QueryValues.GetValueOrDefault("bundle") ?? "",
            request.QueryValues.GetValueOrDefault("address") ?? "",
            request.QueryValues.GetValueOrDefault("ca") ?? "",
            int.TryParse(request.QueryValues.GetValueOrDefault("hostPort"), out var hostPort) ? hostPort : -1);
        if (!preparation.IsValid || refresh && preparation.HostPort <= 0)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.BadRequest, "invalid-request", "Invalid certificate identity.", cancellationToken).ConfigureAwait(false);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        int? readyPort = null;
        try
        {
            readyPort = refresh
                ? await RefreshDirectIpSeatMaterialAsync!(preparation, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false) ? preparation.HostPort : null
                : await EnableDirectIpSeatAsync!(preparation, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is OperationCanceledException or IOException or System.Security.Cryptography.CryptographicException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { }
        await HttpResponseWriter.WriteJsonAsync(stream, readyPort is > 0 ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable,
            new { securePort = readyPort ?? 0, address = preparation.Address, caFingerprint = preparation.CaFingerprint }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSecureOriginEnableRouteAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!_isHeadlessClient
            || !string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            || !IPAddress.IsLoopback(remoteAddress)
            || _requestSecureOrigin is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream, HttpStatusCode.NotFound, "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }

        _requestSecureOrigin();
        await HttpResponseWriter.WriteJsonAsync(
            stream, HttpStatusCode.Accepted, new { accepted = true }, cancellationToken).ConfigureAwait(false);
    }
}
