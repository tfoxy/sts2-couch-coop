using System.Globalization;
using System.Net;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private async Task HandleStaticBackgroundRequestAsync(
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

        var route = TryParseStaticBackgroundRoute(request.RawPath);
        if (route is null && Uri.UnescapeDataString(request.RawPath).StartsWith("/bg/char-select/", StringComparison.Ordinal))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound,
                "unknown-background", "Character-select background was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }
        // `layers` must look like the digest BuildImageUrl minted (short lowercase hex); anything else is a
        // garbled URL, rejected before it can fragment the cache. `v` is accepted as an opaque cache-buster.
        // An EVENT URL carrying `layers=` is garbled too: event backdrops mount no layer variants, so no such
        // URL was ever minted — rejecting it keeps the events key space digest-free by construction.
        var digest = request.QueryValues.TryGetValue("layers", out var layersValue) ? layersValue.Trim() : null;
        if (digest is { Length: 0 })
        {
            digest = null;
        }

        var digestValid = digest is null || (digest.Length <= 32 && digest.All(ch => char.IsAsciiDigit(ch) || ch is >= 'a' and <= 'f'));
        // `frame=` is the EVENTS counterpart of `layers=`: the tracker-probed live frame spec qualifying the
        // variant. Combat URLs never carry one; a malformed spec is a garbled URL.
        var frame = request.QueryValues.TryGetValue("frame", out var frameValue) ? frameValue.Trim() : null;
        if (frame is { Length: 0 })
        {
            frame = null;
        }

        var frameValid = frame is null || CouchCoopStaticBackgroundProvider.IsValidEventFrameSpec(frame);
        if (route is not { } bg
            || !digestValid
            || !frameValid
            || (bg.Family != StaticBackgroundFamily.Combat && digest is not null)
            || (bg.Family is StaticBackgroundFamily.Combat or StaticBackgroundFamily.CharacterSelect && frame is not null))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-bg-route",
                "The /bg route serves background images as /bg/{id}?layers={digest}&v="
                + CouchCoopStaticBackgroundProvider.KeyVersion
                + " (combat) or /bg/events/{id}?v="
                + CouchCoopStaticBackgroundProvider.KeyVersion
                + " (event backdrops, no layers) or /bg/rooms/{id}?v="
                + CouchCoopStaticBackgroundProvider.RoomsKeyVersion
                + " (room backdrops, no layers); the id is the lowercase background name and layers is an "
                + "optional combat-only hex digest. The image's Content-Type names its codec.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var id = bg.Id;

        var backgrounds = StaticBackgroundProvider(envelopeFactory);

        // Digest resolution against the tracker's CURRENT published variant: only the digest the envelope is
        // currently pointing clients at may RENDER (with that exact layer set). A stale digest serves the
        // disk-cached bytes if present, else 404 — the client fail-opens and the envelope re-points on the next
        // publish. Serving WRONG bytes under an immutable URL is the one forbidden outcome. Digest-absent = the
        // deterministic-discovery variant (spirectl picks the layers), always renderable.
        IReadOnlyList<string>? layerPaths = null;
        var allowRender = true;
        if (digest is not null)
        {
            var published = CouchCoopStaticBackgroundTracker.Published;
            var isCurrent = published is not null
                && string.Equals(published.Digest, digest, StringComparison.Ordinal)
                && string.Equals(CouchCoopStaticBackgroundProvider.TryParseBackgroundId(published.ScenePath), id, StringComparison.Ordinal);
            if (isCurrent)
            {
                layerPaths = published!.LayerPaths;
            }
            else
            {
                allowRender = false;
            }
        }

        // The stale-frame rule, the digest rule's events twin: only the frame the tracker is CURRENTLY
        // publishing may render (any other frame serves disk bytes or 404s — wrong bytes under an immutable
        // URL is the one forbidden outcome). Frame-absent = the deterministic reference variant, always
        // renderable.
        if (frame is not null)
        {
            var published = CouchCoopStaticBackgroundTracker.Published;
            var publishedId = bg.Family == StaticBackgroundFamily.Rooms
                ? CouchCoop.MirrorProtocol.SceneModel.BackgroundSceneFamilies.TryParseRoomBackgroundId(published?.ScenePath)
                : CouchCoopStaticBackgroundProvider.TryParseEventBackgroundId(published?.ScenePath);
            var isCurrent = published is not null
                && string.Equals(published.EventFrame, frame, StringComparison.Ordinal)
                && string.Equals(publishedId, id, StringComparison.Ordinal);
            if (!isCurrent)
            {
                allowRender = false;
            }
        }

        var image = await backgrounds.GetImageAsync(bg.Family, id, digest, layerPaths, allowRender, cancellationToken, frame).ConfigureAwait(false);
        if (image.Error is not null)
        {
            await HttpResponseWriter.WriteJsonAsync(
                stream,
                image.ServiceUnavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound,
                new
                {
                    type = "error",
                    requestId = "http",
                    code = image.Error.Code,
                    message = image.Error.Message,
                    field = image.Error.Field,
                    value = image.Error.Value,
                    notices = image.Error.Notices
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await HttpResponseWriter.WriteBytesAsync(
            stream,
            200,
            "OK",
            image.Bytes ?? [],
            image.ContentType,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Cache-Control"] = "public, max-age=31536000, immutable",
                ["X-Cache"] = image.CacheStatus,
            },
            cancellationToken).ConfigureAwait(false);
    }

    // Parses "/bg/<id>" / "/bg/events/<id>" back to (family, id) — the grammar BuildImageUrl mints. Null => 400.
    // Disambiguation is by segment count: an `events/` first segment names the EVENT family; a bare "/bg/events"
    // (no second segment) still parses as the combat id "events", exactly as it always did.
    //
    private static (StaticBackgroundFamily Family, string Id)? TryParseStaticBackgroundRoute(string rawPath)
    {
        if (!rawPath.StartsWith("/bg/", StringComparison.Ordinal))
        {
            return null;
        }

        var id = Uri.UnescapeDataString(rawPath["/bg/".Length..]);
        var family = StaticBackgroundFamily.Combat;
        const string eventsSegment = "events/";
        const string roomsSegment = "rooms/";
        if (id.StartsWith(eventsSegment, StringComparison.Ordinal))
        {
            family = StaticBackgroundFamily.Events;
            id = id[eventsSegment.Length..];
        }
        else if (id.StartsWith(roomsSegment, StringComparison.Ordinal))
        {
            family = StaticBackgroundFamily.Rooms;
            id = id[roomsSegment.Length..];
        }
        else if (id.StartsWith("char-select/", StringComparison.Ordinal))
        {
            family = StaticBackgroundFamily.CharacterSelect;
            id = id["char-select/".Length..];
        }

        var valid = family == StaticBackgroundFamily.CharacterSelect
            ? CouchCoop.MirrorProtocol.SceneModel.BackgroundSceneFamilies.IsValidCharacterSelectBackgroundId(id)
            : CouchCoopStaticBackgroundProvider.IsValidBackgroundId(id);
        return valid ? (family, id) : null;
    }

    // Asset routes carry the resource path readably (/res/images/icon.png) and the route mints the
    // scheme. Rejecting any decoded remainder that embeds its own scheme keeps the route defensive
    // against arbitrary keys (http://…, the legacy escaped res:// form); the seam still validates
    // the specific id behind the minted scheme.
    private static string? TryMintAssetKey(string scheme, string rawRemainder) =>
        TryMintDecodedAssetKey(scheme, Uri.UnescapeDataString(rawRemainder));

    // The same mint over a path the caller has ALREADY unescaped — which the `::` sub-resource route needs,
    // because it has to split the decoded path before minting. Split out rather than restated so the guards
    // (empty, and no embedded scheme) can only ever be one rule.
    private static string? TryMintDecodedAssetKey(string scheme, string path) =>
        BrowserResourcePath.IsSafeRelative(path) ? scheme + path : null;

    // Track F2a: sniff PNG (\x89PNG) / WEBP (RIFF....WEBP) magic so only RASTER responses are considered for ASTC
    // transcode (JSON scene/resource docs, fonts, and the .ico are left untouched). Content-type-agnostic to match
    // the codec-agnostic wire and the sidecar's own magic sniff.
    private static bool LooksLikeRaster(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return true; // PNG
        }

        return bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50; // WEBP
    }

    // Mints the canonical spine://<scene>?node=&anim= key from the readable /spines/ route. The scene path
    // (no res:// prefix, parallels /res) carries the scheme readably and is rejected if it embeds its own.
    // node/anim are taken DECODED from the query and re-emitted in a fixed node-then-anim order, so the
    // per-clip cache key is stable regardless of how the client percent-encoded them — and matches the
    // unencoded form the producer stamps on SpineSprite nodes. Returns null (=> 400) when the scene is
    // empty, embeds a scheme, or anim is missing (the route serves animation clips).
    // Host-wide Spine clip SIZE policy (codec + sample fps + webp quality), appended SERVER-SIDE to every minted
    // spine:// key. ONE policy for the whole fleet: one render -> one encode -> one cache entry, identical bytes
    // to every client; the client sends NO size parameter and NEVER gets a per-client variant (the render is the
    // expensive serialized main-thread op — multiplying it per client is the thing to avoid). webp-lossy q85 is
    // ~4x smaller than PNG and 15fps roughly halves the frame count, so the combat-start warmup burst over wifi
    // is ~8x lighter than the multi-MB PNG baseline. Because the policy rides the key, it is part of the clip
    // cache key — flipping it invalidates cleanly. PNG/full-rate stays reachable only by changing the provider policy
    // (dev/debug); a weak client degrades by fetching NOTHING (mirror quality tier), never by asking for less.
    private static string? TryMintSpineClipKey(CouchCoopHttpRequest request)
    {
        if (!request.RawPath.StartsWith("/spines/", StringComparison.Ordinal))
        {
            return null;
        }

        var scene = Uri.UnescapeDataString(request.RawPath["/spines/".Length..]).Trim().Trim('/');
        if (!BrowserResourcePath.IsSafeRelative(scene))
        {
            return null;
        }

        var query = request.QueryValues;
        var node = query.TryGetValue("node", out var nodeValue) ? nodeValue.Trim() : string.Empty;
        var anim = query.TryGetValue("anim", out var animValue) ? animValue.Trim() : string.Empty;
        if (!BrowserResourcePath.IsSafeSelector(node) || !BrowserResourcePath.IsSafeSelector(anim))
        {
            return null;
        }
        // A weak/mobile mirror tier — and the recon still tooling, which addresses a SpineSprite it cannot
        // name — request a single static frame (&still=1) instead of the animated clip; carry it into the key so
        // the extractor renders ONE frame and stills cache separately from full clips. The size policy still
        // applies (a still is one small webp). A still may OMIT anim (the extractor falls back to a default
        // preview animation); an animation clip still requires an explicit anim.
        var still = query.TryGetValue("still", out var stillValue)
            && (stillValue.Length == 0 || stillValue is "1" or "true" or "on" or "yes");
        // STATIC-SPINE BELT. Every request is minted as a STILL key regardless of
        // what the client asked for. Deliberately a degrade, not a rejection — a stale tab or the
        // recon view keeps getting a usable single frame instead of a 404, and because the still key is the one
        // the prerender job bakes, the answer is normally a cache hit. Note the ordering: forcing `still` BEFORE
        // the anim check is also what lets an anim-less request through (a still may omit anim; the extractor
        // falls back to a default preview animation), so the only remaining 400 is the genuinely empty request.
        still = true;

        if (anim.Length == 0 && !still)
        {
            return null;
        }

        // WS-spine wire contract: fold the optional clip-identity selectors into the key. `skin` (#3) rides the key
        // whenever the client sends it (the runtime skin the game has set); `skel` (#8, one-shot fallback retry) is a
        // res:// skeleton path — reject anything else defensively (the client only ever sends the streamed
        // SpineSkelResPath); `retry=1` (#4, one-shot budget-collapse escalation) is the sole retry selector. The
        // server maps it to the upstream key's version discriminator; it does not expose that discriminator on HTTP.
        var skin = query.TryGetValue("skin", out var skinValue) ? skinValue.Trim() : string.Empty;
        if (!BrowserResourcePath.IsSafeSelector(skin))
        {
            return null;
        }
        // `mat` (#8) is the shader-material signature the producer streamed on the node (`spineMat`): an opaque
        // discriminator that only ever widens the cache key, so the render is unaffected by its value. Constrained
        // to the hex signature shape Sts2SpineMaterialKey mints, so a garbled query can't fragment the cache.
        var mat = query.TryGetValue("mat", out var matValue) ? matValue.Trim() : string.Empty;
        if (mat.Length is 0 or > 32 || !mat.All(char.IsAsciiLetterOrDigit))
        {
            mat = string.Empty;
        }

        var skel = query.TryGetValue("skel", out var skelValue) ? skelValue.Trim() : string.Empty;
        if (skel.Length > 0 && !BrowserResourcePath.IsSafeResPath(skel))
        {
            return null;
        }

        var retry = false;
        if (query.TryGetValue("v", out _))
        {
            return null;
        }
        if (query.TryGetValue("retry", out var retryValue) && retryValue.Trim().Length > 0)
        {
            if (!string.Equals(retryValue.Trim(), "1", StringComparison.Ordinal))
            {
                return null;
            }

            retry = true;
        }

        // `t`: the animation time a STILL should sample, in seconds. The mirror sends it only for a node the
        // GAME has PAUSED (SetTimeScale(0)) — the closed treasure chest frozen at t=0 of its lid-opening
        // "animation" — where the producer's mid-clip still heuristic renders a half-open chest. Honoured ONLY for
        // a still (an animated clip renders every frame, so a sample time there would fragment the cache for
        // nothing) and re-quantized host-side by FormatStillTime, so a client that sends more precision than the
        // policy allows still lands on the same cache entry as everyone else.
        double? stillTime = null;
        if (still
            && query.TryGetValue("t", out var stillTimeValue)
            && double.TryParse(stillTimeValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedStillTime))
        {
            stillTime = parsedStillTime;
        }

        try
        {
            return CouchCoopSpineClipProvider.BuildSpineKey(
                $"res://{scene}",
                node.Length == 0 ? null : node,
                anim.Length == 0 ? null : anim,
                still,
                skin.Length == 0 ? null : skin,
                skel.Length == 0 ? null : skel,
                retry,
                mat.Length == 0 ? null : mat,
                stillTime);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // The geoclip artifact route. A geoclip is a baked per-part mesh-geometry clip for one animation of one Spine
    // rig (manifest.json + packed sheets + verts.bin), and it is what the
    // client asks for FIRST — this is a product route, not a dev one. TWO roots, in order:
    //
    //   1. COUCHCOOP_GEOCLIPS_DIR — the OPERATOR root: a directory a human seeded with an out-of-band bake. Kept
    //      FIRST and byte-identical (predictable-sanitized directory names, map.json indirection, `no-store`), so
    //      every QA recipe that points it at a bake keeps overriding whatever the host produced for itself.
    //   2. CouchCoopGeoclipStore — the MANAGED cache the host writes. Hashed pose
    //      directories, atlas pages shared across poses by content hash.
    //
    // A cache miss addressed by the client recipe bakes through the managed store. Operator-form addresses remain
    // static lookups because they do not carry the recipe a baker needs.
    private async Task HandleGeoclipRequestAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        CancellationToken cancellationToken)
    {
        var operatorRoot = CouchCoopGeoclipDirectory.TryResolveRoot();
        var store = _geoclipStore ??= new CouchCoopGeoclipStore(resourceCacheRoot);
        if (!TryReadGeoclipAddress(request, out var key, out var fileName, out var identity))
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.BadRequest,
                "invalid-geoclip-route",
                "The /geoclips route serves baked geoclip artifacts as /geoclips/{spine-key-or-directory}/{manifest.json|verts.bin|sheet-N.png|sheet-N.webp}, or as /geoclips/{scene-path}?node={rel}&anim={name}&file={artifact}.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var path = operatorRoot is null ? null : CouchCoopGeoclipDirectory.TryResolveFile(operatorRoot, key, fileName);
        path ??= store.TryResolveFile(key, fileName);

        // ON-DEMAND. Only the CLIENT addressing form can drive a bake: it is the only one that carries the
        // (scene, node, anim) identity a baker needs. The operator form addresses a key (or a bare directory
        // name), which is a lookup, not a recipe — so it stays a pure static read, exactly as today.
        // `produced` and `hasProvider` are hoisted ONLY so the 404 below can say what happened; the branch itself
        // is unchanged, provider construction included (it stays behind `path is null`, so a served request still
        // never builds one).
        CouchCoopGeoclipResult? produced = null;
        var bakeable = identity is not null;
        var hasProvider = false;
        if (path is null && bakeable)
        {
            var provider = GeoclipProvider(store);
            hasProvider = provider is not null;
            if (provider is not null)
            {
                produced = await provider.GetAsync(
                    new CouchCoopGeoclipRequest(key, identity!.SceneResPath, identity.NodePath, identity.AnimationName),
                    cancellationToken).ConfigureAwait(false);
                if (produced.Directory is not null)
                {
                    path = store.TryResolveFile(key, fileName);
                }
            }
        }

        if (path is null)
        {
            await HttpResponseWriter.WriteJsonErrorAsync(
                stream,
                HttpStatusCode.NotFound,
                "geoclip-not-found",
                $"No geoclip artifact '{fileName}' is published for that key.",
                cancellationToken,
                GeoclipRefusalHeaders(store, key, fileName, produced, bakeable, hasProvider))
                .ConfigureAwait(false);
            return;
        }

        // A shared sheet's URL NAMES ITS OWN BYTES (sheet-<content hash>.png/.webp), so it is safe — and correct — to let
        // a browser keep it forever: a re-bake that changes the pixels changes the name, and the manifest that
        // points at it is itself `no-store`. Everything else stays `no-store`: the operator root exists to be
        // re-baked in place and reloaded, and a pose manifest is addressed by an identity that carries no policy
        // version in the CLIENT form, so a `gv` bump has to be able to change what it serves.
        var cacheControl = store.IsSharedPagePath(path)
            ? "public, max-age=31536000, immutable"
            : "no-store";
        await HttpResponseWriter.WriteFileAsync(
            stream,
            path,
            CouchCoopGeoclipDirectory.ContentTypeFor(fileName),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Cache-Control"] = cacheControl
            },
            cancellationToken).ConfigureAwait(false);
    }

    // WHY THIS 404 MEANT WHAT IT MEANT — behind COUCHCOOP_GEOCLIP_DIAGNOSTICS, default off, body untouched.
    //
    // `geoclip-not-found` is the one answer this route gives to every one of: a bake that just ran and was refused
    // as incomplete, a bake refused EARLIER and remembered on disk, a producer that wrote no
    // manifest, an operator-form address that is a lookup rather than a recipe, and a host with no runtime to bake
    // through. Those are different facts about the host and, until now, telling them apart meant going and reading
    // refusal receipts out of the cache after the fact — which is what every live geoclip diagnosis in this
    // project has actually had to do.
    //
    // The body stays byte-identical on purpose: a client reads the code, and a generic code is the right thing to
    // hand an untrusted caller. The header is for the operator who armed it.
    private static Dictionary<string, string>? GeoclipRefusalHeaders(
        CouchCoopGeoclipStore store,
        string key,
        string fileName,
        CouchCoopGeoclipResult? produced,
        bool bakeable,
        bool hasProvider)
    {
        if (!CouchCoopGeoclipProvider.DiagnosticsEnabled)
        {
            return null;
        }

        // Ordered most-specific first: a verdict this request reached beats one read off disk, which beats a
        // statement about why no bake was attempted.
        var description = CouchCoopGeoclipProvider.TryDescribeRefusal(produced)
            ?? (store.TryReadRefusal(key) is { } record
                ? CouchCoopGeoclipProvider.DescribeCachedRefusal(record)
                : null)
            ?? DescribeNoProduction(key, fileName, produced, bakeable, hasProvider);

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CouchCoopGeoclipProvider.RefusalHeader] = description,
        };
    }

    private static string DescribeNoProduction(
        string key,
        string fileName,
        CouchCoopGeoclipResult? produced,
        bool bakeable,
        bool hasProvider)
    {
        if (!bakeable)
        {
            return CouchCoopGeoclipProvider.FormatRefusalHeader(
                "geoclip-address-not-bakeable",
                "the operator addressing form names a key, which is a lookup and not a recipe; use "
                + "/geoclips/<scene>?node=&anim=&file= to drive a bake");
        }

        if (!hasProvider)
        {
            return CouchCoopGeoclipProvider.FormatRefusalHeader(
                "geoclip-no-runtime-host",
                "this server has no embedded spirectl runtime to bake through");
        }

        // A bake HAPPENED and published a directory, and the requested file still is not in it — a whitelist
        // rejection, or an artifact this bake shape does not write (verts.bin on a geoclip/1 pose).
        return produced?.Directory is not null
            ? CouchCoopGeoclipProvider.FormatRefusalHeader(
                "geoclip-artifact-missing",
                $"the pose resolved but carries no '{fileName}'")
            : CouchCoopGeoclipProvider.FormatRefusalHeader(
                "geoclip-not-produced",
                $"nothing resolved for '{fileName}' and the producer reported no error (key {key})");
    }

    // The on-demand producer, built on first use like _spineClips. Null when this server has no runtime host to
    // bake through (the standalone/unit-test construction), which degrades to the static-read behaviour.
    private CouchCoopGeoclipProvider? GeoclipProvider(CouchCoopGeoclipStore store)
    {
        if (envelopeFactory is null)
        {
            return null;
        }

        return _geoclips ??= new CouchCoopGeoclipProvider(
            new CouchCoopRuntimeGeoclipBaker(envelopeFactory.RuntimeHost.SpineGeoClipBaker, envelopeFactory.RuntimeHost),
            store,
            _log);
    }

    // The route's TWO addressing forms, disambiguated by the presence of `file=` — a scene path contains slashes,
    // so "/geoclips/a/b/c" is otherwise ambiguous between a key with a slash in it and a scene path.
    //
    //   CLIENT form   /geoclips/<scene-path>?node=<rel>&anim=<name>&file=<artifact>
    //     The mirror's form, and the reason it exists: a browser cannot compute the canonical spine:// key
    //     (BuildSpineKey lives here), so it sends the same readable selectors it sends /spines/ and the SERVER
    //     mints the key — one key computation, no client-side copy to drift. `still` is deliberately not
    //     honoured: a geoclip is an ANIMATION by construction, so the key is always the animated form.
    //     skin/mat/skel/v are likewise not folded in — a geoclip bake is per (scene, node, anim).
    //
    //   OPERATOR form /geoclips/<spine-key-or-directory>/<artifact>
    //     One percent-encoded path segment carrying either the canonical key (take one from /perf/spine.json)
    //     or, for a hand-driven `curl`, the bake directory's own name. Resolution treats both the same way.
    //
    // `identity` is non-null ONLY for the client form, and it is what makes on-demand production possible: a
    // (scene, node, anim) triple is a recipe a baker can execute, while the operator form's opaque key (or bare
    // directory name) is only ever a lookup.
    private static bool TryReadGeoclipAddress(
        CouchCoopHttpRequest request,
        out string key,
        out string fileName,
        out CouchCoopGeoclipIdentity? identity)
    {
        key = string.Empty;
        fileName = string.Empty;
        identity = null;
        if (!request.RawPath.StartsWith("/geoclips/", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = request.RawPath["/geoclips/".Length..].Trim('/');
        if (rest.Length == 0)
        {
            return false;
        }

        if (request.QueryValues.TryGetValue("file", out var requestedFile) && requestedFile.Trim().Length > 0)
        {
            fileName = requestedFile.Trim();
            var allowedFile = CouchCoopGeoclipDirectory.IsAllowedFileName(fileName);

            var scene = Uri.UnescapeDataString(rest).Trim().Trim('/');
            if (!BrowserResourcePath.IsSafeRelative(scene))
            {
                return false;
            }

            var node = request.QueryValues.TryGetValue("node", out var nodeValue) ? nodeValue.Trim() : string.Empty;
            var anim = request.QueryValues.TryGetValue("anim", out var animValue) ? animValue.Trim() : string.Empty;
            if (anim.Length == 0
                || !BrowserResourcePath.IsSafeSelector(node)
                || !BrowserResourcePath.IsSafeSelector(anim))
            {
                return false; // a geoclip is addressed by animation; there is no still form to fall back to
            }

            try
            {
                key = CouchCoopSpineClipProvider.BuildSpineKey(
                    $"res://{scene}",
                    node.Length == 0 ? null : node,
                    anim);
                // Preserve the route's established 404 for unknown artifact names, but never let one drive
                // production: only a whitelisted artifact request carries a bakeable identity downstream.
                identity = allowedFile
                    ? new CouchCoopGeoclipIdentity($"res://{scene}", node.Length == 0 ? null : node, anim)
                    : null;
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        var lastSlash = rest.LastIndexOf('/');
        if (lastSlash <= 0 || lastSlash == rest.Length - 1)
        {
            return false;
        }

        key = Uri.UnescapeDataString(rest[..lastSlash]).Trim();
        fileName = Uri.UnescapeDataString(rest[(lastSlash + 1)..]).Trim();
        return key.Length > 0
            && !key.Any(char.IsControl)
            && !key.Contains('\\')
            && fileName.Length > 0
            && !fileName.Any(char.IsControl)
            && !fileName.Contains('/')
            && !fileName.Contains('\\');
    }
}

/// <summary>
/// The bakeable half of a <c>/geoclips/</c> address: the (scene, node, animation) triple the client form spells
/// out. Distinct from the key, which is a name — this is what a producer can act on.
/// </summary>
public sealed record CouchCoopGeoclipIdentity(string SceneResPath, string? NodePath, string AnimationName);
