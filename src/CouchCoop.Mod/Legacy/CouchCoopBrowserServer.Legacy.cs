using System.Net;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Legacy;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private Task? TryHandleLegacyRoute(Stream stream, CouchCoopHttpRequest request, ReadOnlyMemory<byte> rawHeader,
        bool secure, bool fromSeatPipe, IPAddress peer, CancellationToken token)
    {
        if (!_legacy.Matches(request.Path)) return null;
        // A seat still serves its allocating host over the authenticated pipe.
        if (request.Path == "/ws" && fromSeatPipe) return null;
        if (!LegacyPage.Enabled)
            return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound,
                "not-found", "Route was not found.", token);
        if (request.Path == "/ws")
        {
            // Validate Host before serving the socket or forwarding it to a seat whose pipe trusts the host.
            // The tunnel stamps its own IP literal and Origin.
            if (!CouchCoopWebOrigin.AllowsWebSocketHost(request.Header("Host"), secure))
            {
                RecordWebSocketArrival(request, peer, ConnectionArrivalOutcome.OriginRefused);
                return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.Forbidden,
                    "host-not-allowed", "This address is not allowed to open the game socket.", token);
            }
            if (_headlessManager is not null && request.QueryValues.TryGetValue("seat", out var seatRoute))
                return RelaySeatWebSocketAsync(stream, request, rawHeader, seatRoute, secure, peer, token);
            return null;
        }
        if (request.Method == "OPTIONS") return null;
        if (request.Method != "GET")
            return HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.MethodNotAllowed,
                "method-not-allowed", "Only GET is supported.", token);
        if (request.Path == StaticSpaFileProvider.BootManifestPath)
            return HandleBootManifestRequestAsync(stream, request, secure, token);
        if (request.Path == LegacyPage.Prefix)
            return HttpResponseWriter.WriteBytesAsync(stream, 302, "Found", [], "text/plain",
                new Dictionary<string, string> { ["Location"] = LegacyPage.Path + (request.Query.Length == 0 ? "" : "?" + request.Query) }, token);
        return HandleStaticFileRouteAsync(stream, request, _legacy.Files, request.Path[LegacyPage.Prefix.Length..],
            peer, token);
    }

    /// <summary>
    /// <c>/app-boot.json</c> — the build's boot manifest, plus this request's ORIGIN VERDICT.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A route rather than a plain static file for one reason: it is the only chance to tell a browser
    /// that its origin will be refused, EARLY and over a channel that works.
    /// </para>
    /// <para>
    /// <b>The failure this prevents.</b> HTTP here answers a wildcard CORS grant, so a browser on any
    /// origin can fetch the manifest and load the app perfectly — and then have its <c>/ws</c> upgrade
    /// refused with a 403 by <see cref="CouchCoopWebOrigin.IsAllowedWebSocketOrigin"/>. A browser cannot
    /// read the status code of a failed WebSocket handshake (the spec deliberately hides it), so the
    /// client sees an indistinguishable connection error and retries forever: the player gets a permanent
    /// "Waiting for the game…" with nothing to act on. That is exactly the outcome the join path already
    /// learned not to produce. Answering the verdict HERE turns it into one accurate sentence, before a
    /// megabyte of bundle has even been fetched.
    /// </para>
    /// <para>
    /// This is a realistic misconfiguration, not a hypothetical: an operator who deploys the client to
    /// their own domain, or rehearses behind a tunnel, without also setting
    /// <c>COUCHCOOP_WEB_ORIGIN</c> hits it immediately.
    /// </para>
    /// <para>
    /// Re-emitted field by field rather than string-patched, so a malformed manifest on disk fails here
    /// as a 404 instead of shipping a half-valid document to the bootstrap's parser.
    /// </para>
    /// </remarks>
    private async Task HandleBootManifestRequestAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        bool secure,
        CancellationToken cancellationToken)
    {
        var file = await _legacy.Files
            .TryReadExactAsync(StaticSpaFileProvider.BootManifestDiskName, cancellationToken)
            .ConfigureAwait(false);
        if (file is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "boot-manifest-missing",
                "This host has no app boot manifest; use the plain LAN address instead.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var webOrigin = CouchCoopWebOrigin.Resolve();
        var origin = request.Header("Origin");
        var hostAllowed = CouchCoopWebOrigin.AllowsWebSocketHost(request.Header("Host"), secure);
        var originAllowed = hostAllowed && CouchCoopWebOrigin.IsAllowedWebSocketOrigin(origin, request.Header("Host"), webOrigin);

        using var buffer = new MemoryStream();
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(file.Bytes);
            using var writer = new System.Text.Json.Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("tunnel")) continue;
                property.WriteTo(writer);
            }

            if (LanRtc.LanRtcAvailability.IsAvailable(request.Header("Host")))
                writer.WriteString("tunnel", LanRtc.LanRtcAvailability.Protocol);

            // Whether THIS caller's origin may open the game socket, and which origin this host expects —
            // the second so the message can name the address to go to rather than just refusing.
            writer.WriteBoolean("originAllowed", originAllowed);
            // None when the host's address is the problem: another page would be refused at it too.
            writer.WriteString("webOrigin", hostAllowed ? webOrigin : null);
            writer.WriteEndObject();
            writer.Flush();
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "boot-manifest-malformed",
                "This host's app boot manifest could not be read; use the plain LAN address instead.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!originAllowed)
        {
            _networkDiagnostics.Write("boot-origin-not-allowed",
                "browser-server diagnostic code=boot-origin-not-allowed "
                + $"origin={origin} expected={webOrigin} "
                + (hostAllowed
                    ? $"detail=set COUCHCOOP_WEB_ORIGIN to this origin, or {CouchCoopWebOrigin.OriginCheckEnvironmentVariable}=0"
                    : $"host={request.Header("Host")} detail=set {AdvertisedHostOverride.EnvironmentVariable} to this host name"));
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            (int)HttpStatusCode.OK,
            "OK",
            buffer.ToArray(),
            "application/json; charset=utf-8",
            // The verdict depends on the request's Origin, so this response is not shareable between
            // origins — and the manifest changes with every build besides.
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Cache-Control"] = "no-store",
                ["Vary"] = "Origin",
            },
            cancellationToken).ConfigureAwait(false);
    }
}
