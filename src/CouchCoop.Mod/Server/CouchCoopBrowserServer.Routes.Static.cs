using System.Net;
using System.Text;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private async Task HandleStaticFileRouteAsync(Stream stream, CouchCoopHttpRequest request,
        StaticSpaFileProvider files, string path, IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        var hosted = files == staticFiles;
        var file = await files.TryOpenAsync(path, cancellationToken, hosted).ConfigureAwait(false);
        if (file is null)
        {
            _arrivals.Record(remoteAddress, request.Path, ConnectionArrivalOutcome.NotFound,
                userAgent: request.Header("User-Agent"));
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound,
                "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var headers = hosted ? await HostedStaticHeadersAsync(path, cancellationToken).ConfigureAwait(false)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bytes = file.Bytes;
        if (VisitIdTag.IsHtml(file.ContentType))
        {
            headers["Cache-Control"] = VisitIdTag.RequiredCacheControl;
            // The service worker fetches the offline documents: they stay byte-identical and are no visit.
            if (!(hosted && IsOfflinePage(request.Path)))
            {
                bytes = VisitIdTag.Inject(bytes, _arrivals.BeginVisit(remoteAddress, request.Header("User-Agent"), request.Path));
                if (_lifecycleDiagnostics is not null)
                    bytes = VisitIdTag.InjectMeta(bytes, _lifecycleDiagnostics.BeginVisitMeta());
                if (SyntheticSeatPort is { } syntheticPort)
                    bytes = VisitIdTag.InjectMeta(bytes, $"<meta name=\"couchcoop-synthetic-seat\" content=\"{syntheticPort}\" />");
            }
        }
        await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", bytes, file.ContentType, headers, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The client's offline page, <c>/offline.html</c> in English and <c>/offline-LANGUAGE.html</c> in others.</summary>
    private static bool IsOfflinePage(string path)
        => path == "/offline.html"
            || path.StartsWith("/offline-", StringComparison.Ordinal) && path.EndsWith(".html", StringComparison.Ordinal);

    private async Task<Dictionary<string, string>> HostedStaticHeadersAsync(string path, CancellationToken token)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (await staticFiles.TryReadExactAsync("/headers.txt", token).ConfigureAwait(false) is { } policy)
        {
            foreach (var line in Encoding.UTF8.GetString(policy.Bytes).Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon];
                var value = line[(colon + 1)..].Trim();
                if (name is "Content-Security-Policy" or "Referrer-Policy" or "Permissions-Policy" or "X-Content-Type-Options"
                    && value.All(c => c is >= ' ' and <= '~'))
                    headers[name] = value;
            }
        }
        headers["Cache-Control"] = StaticSpaFileProvider.IsVersionedPath(path)
            ? "public, max-age=31536000, immutable" : "no-cache";
        return headers;
    }
}
