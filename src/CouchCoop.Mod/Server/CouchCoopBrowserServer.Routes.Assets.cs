using System.Net;
using CouchCoop.MirrorProtocol.Assets;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private async Task HandleResourceRouteAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        // Validate both halves of a `::` path before forwarding the qualified key to the shared asset seam.
        // It resolves the named resource inside the loaded parent and returns shader text or texture pixels.
        var decodedResourcePath = Uri.UnescapeDataString(request.RawPath["/res/".Length..]);
        var subMark = decodedResourcePath.LastIndexOf("::", StringComparison.Ordinal);
        string? subResourceId = null;
        if (subMark >= 0)
        {
            subResourceId = decodedResourcePath[(subMark + 2)..];
            decodedResourcePath = decodedResourcePath[..subMark];
            if (subResourceId.Length == 0
                || decodedResourcePath.Contains("::", StringComparison.Ordinal)
                || !BrowserResourcePath.IsSafeSelector(subResourceId)
                || subResourceId.Contains(':'))
            {
                await HttpResponseWriter.WriteJsonErrorAsync(
                    stream,
                    HttpStatusCode.BadRequest,
                    "invalid-resource-route",
                    "A sub-resource request must name one: /res/{path}::{sub-resource-id}.",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            // The named resource determines its own representation; a format override is ambiguous here.
            if (request.QueryValues.ContainsKey("format"))
            {
                await HttpResponseWriter.WriteJsonErrorAsync(
                    stream,
                    HttpStatusCode.BadRequest,
                    "invalid-resource-route",
                    "?format is not supported for a ::-qualified sub-resource.",
                    cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var key = TryMintDecodedAssetKey("res://", decodedResourcePath);
        if (key is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-resource-route",
                "The /res route serves res:// resources as /res/{path}; scheme-prefixed keys are not accepted.",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        var assetKey = subResourceId is null ? key : key + "::" + subResourceId;

        // The spirectl asset seam resolves res:// keys (scenes→GodotSceneState JSON,
        // localization→JSON, textures→PNG, fonts) behind one opaque key. The route mints the
        // scheme from the readable path and forwards; the seam validates the specific id and
        // returns structured errors.
        // Godot-native-first: resource `.tres` documents default to their raw Godot bytes; a raster consumer
        // opts into the cropped/rendered PNG with
        // `?format=png` (an AtlasTexture `.tres` rasterizes via spirectl's atlas-crop path). A query param
        // (not a header) so the route's immutable caching stays cache-key-safe with no `Vary` handling.
        // Absent or explicit `raw` is raw. Any other value is rejected rather than silently selecting raw.
        var formatValue = request.QueryValues.GetValueOrDefault("format");
        if (formatValue is not null
            && !string.Equals(formatValue, "raw", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(formatValue, "png", StringComparison.OrdinalIgnoreCase))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-resource-format",
                "Resource format must be raw or png.",
                cancellationToken).ConfigureAwait(false);
            return;
        }
        var resourceFormat = string.Equals(formatValue, "png", StringComparison.OrdinalIgnoreCase)
            ? CouchCoopResourceFormat.Png
            : CouchCoopResourceFormat.Raw;
        // Bound the extraction await (missing-textures fix): asset extraction runs on the game's MAIN
        // thread, so while the game loads a run / churns a transition this await can stall indefinitely — which
        // used to hang the client's untimed HttpRequests and silently wedge its fetch pipeline. A busy host now
        // answers 503 asset-busy instead; clients treat 5xx as transient and retry (AssetFetchPolicy).
        var assetTask = assets.TryGetAssetAsync(assetKey, resourceFormat, cancellationToken: cancellationToken);
        var completed = await Task.WhenAny(assetTask, Task.Delay(TimeSpan.FromSeconds(20), cancellationToken)).ConfigureAwait(false);
        if (!ReferenceEquals(completed, assetTask))
        {
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                HttpStatusCode.ServiceUnavailable,
                new
                {
                    type = "error",
                    requestId = "http",
                    code = "asset-busy",
                    message = "The host is busy (loading/transitioning); retry shortly.",
                    field = "key",
                    value = assetKey
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var asset = await assetTask.ConfigureAwait(false);
        if (asset.Error is not null)
        {
            // A headless seat's "I don't extract" is TRANSIENT-elsewhere, not "no such asset": the bytes
            // exist, this process just isn't the one that can make them. 404 would tell AssetFetchPolicy to
            // give up; 503 sends it back to the host origin, which renders for real.
            var status = string.Equals(
                asset.Error.Code,
                CachedSpirectlAssetHttpAdapter.ExtractionUnavailableCode,
                StringComparison.Ordinal)
                ? HttpStatusCode.ServiceUnavailable
                : HttpStatusCode.NotFound;
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                status,
                new
                {
                    type = "error",
                    requestId = "http",
                    code = asset.Error.Code,
                    message = asset.Error.Message,
                    field = asset.Error.Field,
                    value = asset.Error.Value,
                    notices = asset.Error.Notices
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Track F2a: `?fmt=astc` opts a native phone client into GPU-native ASTC delivery. When the sidecar has
        // already transcoded THESE response bytes (content-addressed), serve the precompressed CCTX container
        // (8bpp, no client decode/mipgen); on a cold miss, record the source for background transcode and fall
        // through to serve the ORIGINAL bytes unchanged. `fmt` is a response-format param, never part of the
        // asset key — a request WITHOUT it is byte-identical to the raw response.
        var wantsAstc = string.Equals(request.QueryValues.GetValueOrDefault("fmt"), "astc", StringComparison.OrdinalIgnoreCase);
        if (wantsAstc && asset.Bytes is { Length: > 0 } sourceBytes && LooksLikeRaster(sourceBytes))
        {
            _astcCache ??= new AstcTranscodeCache();
            var transcoded = _astcCache.TryReadForContent(sourceBytes);
            if (transcoded is not null)
            {
                await HttpResponseWriter.WriteBytesAsync(
                    stream,
                    200,
                    "OK",
                    transcoded,
                    CctxContainer.ContentType,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Cache-Control"] = "public, max-age=31536000, immutable",
                        ["X-Cache"] = "ASTC",
                    },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            _astcCache.RecordPending(sourceBytes); // fire-and-forget; never blocks, never execs
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            200,
            "OK",
            asset.Bytes ?? [],
            asset.ContentType ?? "application/octet-stream",
            asset.Headers,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleSpineClipRouteAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        if (envelopeFactory is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.ServiceUnavailable,
                "runtime-unavailable",
                "The embedded spirectl runtime is not configured.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // /spines/<scene-path>?node=&anim= mints the producer's canonical spine://<scene>?node=&anim=
        // SpineSprite key (the same id stamped on every mirror SpineSprite node), then streams the
        // rendered clip. Every caller forwards the same key, so one clip cache serves them all. anim is
        // required for animation clips but OPTIONAL with &still=1 (a still caller asks for a single frame it
        // cannot name; the extractor defaults the animation). node defaults to the sole SpineSprite.
        var spineKey = TryMintSpineClipKey(request);
        if (spineKey is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-spine-route",
                "The /spines route serves SpineSprite clips as /spines/{scene-path}?node={rel}&anim={name}; anim is required unless &still=1 is set, and scheme-prefixed paths are not accepted.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // In-process clip producer (no bridge-IPC payload cap), lazily built. Shares
        // the binary-cache root with the other byte assets so a rendered clip survives across requests.
        // #14: the provider samples the live instance count (this game + every seat whose headless process is
        // up) at each bake admission, so a bake degrades to a single frame — and the producer's encode fan-out
        // shrinks — exactly while the machine is oversubscribed, with no latching.
        _spineClips ??= new CouchCoopSpineClipProvider(
            envelopeFactory.RuntimeHost.Assets,
            new SpirectlAssetBinaryCache(resourceCacheRoot),
            _log,
            () => SpineBakeBudget.CountGameInstances(
                _headlessManager?.CountLiveSeatProcesses(),
                Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_SLOT")));

        var clip = await _spineClips.GetClipAsync(spineKey, cancellationToken).ConfigureAwait(false);
        if (clip.Error is not null)
        {
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                HttpStatusCode.NotFound,
                new
                {
                    type = "error",
                    requestId = "http",
                    code = clip.Error.Code,
                    message = clip.Error.Message,
                    field = clip.Error.Field,
                    value = clip.Error.Value,
                    notices = clip.Error.Notices
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await HttpResponseWriter.WriteSpineClipAsync(
            stream,
            clip.Blob ?? [],
            clip.CacheStatus,
            clip.Degraded,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleFaviconRouteAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var asset = await assets.TryGetAssetAsync("res://images/icon.ico", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (asset.Error is not null)
        {
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                HttpStatusCode.NotFound,
                new
                {
                    type = "error",
                    requestId = "http",
                    code = asset.Error.Code,
                    message = asset.Error.Message,
                    field = asset.Error.Field,
                    value = asset.Error.Value,
                    notices = asset.Error.Notices
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            200,
            "OK",
            asset.Bytes ?? [],
            asset.ContentType ?? "image/x-icon",
            asset.Headers,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleModelAssetRouteAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        // 1–2 segment /models paths were already handled above as model JSON routes; anything
        // deeper is a readable model asset path: /models/{path} mints model://{path} and the
        // seam resolves it directly (camelCase kinds, 4-segment backgroundLayer keys, …).
        var key = TryMintAssetKey("model://", request.RawPath["/models/".Length..]);
        if (key is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-model-route",
                "The /models route serves model:// resources as /models/{path}; scheme-prefixed keys are not accepted.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var asset = await assets.TryGetAssetAsync(key, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (asset.Error is not null)
        {
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                HttpStatusCode.NotFound,
                new
                {
                    type = "error",
                    requestId = "http",
                    code = asset.Error.Code,
                    message = asset.Error.Message,
                    field = asset.Error.Field,
                    value = asset.Error.Value,
                    notices = asset.Error.Notices
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            200,
            "OK",
            asset.Bytes ?? [],
            asset.ContentType ?? "application/octet-stream",
            asset.Headers,
            cancellationToken).ConfigureAwait(false);
    }
}
