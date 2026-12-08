using System.Globalization;
using System.Text.Json;

namespace CouchCoop.Mod.Session;

public sealed partial class HeadlessClientManager
{
    /// <summary>
    /// Ask a direct-port headless instance whether TLS is ready on its browser port, or
    /// <see langword="null"/> when it is not ready within <paramref name="timeout"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The instance owns certificate readiness. The host's certificate is not proof that a direct seat has
    /// enabled TLS yet, even though both protocols now use that seat's one browser port.
    /// </para>
    /// <para>
    /// The host explicitly requests TLS preparation before it starts this readiness check. The seat loads
    /// the host-shared cache and fetches only when the secure viewer's request has made that necessary.
    /// </para>
    /// <para>
    /// Only ever called for a TLS viewer. A plain-HTTP join never reaches here, which is what keeps that path
    /// byte-for-byte unchanged.
    /// </para>
    /// </remarks>
    public static async Task<int?> TryResolveSecurePortAsync(
        int httpPort,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (httpPort <= 0)
        {
            return null;
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var response = await http
                    .GetAsync($"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}{CouchCoop.Mod.Server.SecureOriginEndpoint.Route}", ct)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("securePort", out var value)
                        && value.ValueKind == JsonValueKind.Number
                        && value.TryGetInt32(out var securePort)
                        && securePort > 0)
                    {
                        return securePort;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Not up yet, or an older instance with no such route. Both are "keep waiting".
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ask a headless seat, over loopback, to prepare its secure listener. This is called only for a TLS
    /// viewer; plain-HTTP joins never trigger certificate loading or provider traffic in the seat.
    /// </summary>
    public static async Task<bool> RequestSecureOriginAsync(int httpPort, CancellationToken ct)
    {
        if (httpPort <= 0)
        {
            return false;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}{CouchCoop.Mod.Server.SecureOriginEndpoint.EnableRoute}")
            {
                Content = new ByteArrayContent([]),
            };
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Prepare an authorized leaf bundle once and await IP-specific readiness, without polling.</summary>
    public static Task<int?> RequestDirectIpOriginAsync(
        int httpPort, CouchCoop.Mod.Server.DirectIpSeatPreparation preparation, CancellationToken ct)
        => RequestDirectIpIdentityAsync(httpPort, preparation, refresh: false, ct);

    public static async Task<bool> RequestDirectIpRefreshAsync(
        int hostPort, CouchCoop.Mod.Server.DirectIpSeatPreparation preparation, CancellationToken ct)
        => preparation.HostPort == hostPort && hostPort > 0
            && await RequestDirectIpIdentityAsync(hostPort, preparation, refresh: true, ct).ConfigureAwait(false) == hostPort;

    private static async Task<int?> RequestDirectIpIdentityAsync(
        int httpPort, CouchCoop.Mod.Server.DirectIpSeatPreparation preparation, bool refresh, CancellationToken ct)
    {
        if (httpPort is <= 0 or > 65535 || !preparation.IsValid) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(12) };
            var query = $"?bundle={Uri.EscapeDataString(preparation.BundleId)}&address={Uri.EscapeDataString(preparation.Address)}&ca={Uri.EscapeDataString(preparation.CaFingerprint)}&hostPort={preparation.HostPort.ToString(CultureInfo.InvariantCulture)}";
            var route = refresh ? CouchCoop.Mod.Server.SecureOriginEndpoint.RefreshDirectIpRoute : CouchCoop.Mod.Server.SecureOriginEndpoint.EnableDirectIpRoute;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}{route}{query}")
            { Content = new ByteArrayContent([]) };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            // Never redirect on the strength of a generic TLS-ready flag or another authority's response.
            if (response.Content.Headers.ContentLength is > 4096) return null;
            await using var responseStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var boundedBody = new MemoryStream();
            var buffer = new byte[4097];
            int count;
            while ((count = await responseStream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, 4097 - (int)boundedBody.Length)), token).ConfigureAwait(false)) > 0)
            {
                boundedBody.Write(buffer, 0, count);
                if (boundedBody.Length > 4096) return null;
            }
            var bytes = boundedBody.ToArray();
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            return root.TryGetProperty("securePort", out var port) && port.TryGetInt32(out var value)
                && value == httpPort
                && root.TryGetProperty("address", out var address) && address.GetString() == preparation.Address
                && root.TryGetProperty("caFingerprint", out var ca) && ca.GetString() == preparation.CaFingerprint
                ? value : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException
            || exception is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }
}
