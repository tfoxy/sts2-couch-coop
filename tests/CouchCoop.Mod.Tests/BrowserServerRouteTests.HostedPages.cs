using System.Net;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunHostedPageRoutesAsync()
    {
        const string switchName = "COUCHCOOP_LEGACY_PAGE";
        using var legacySwitch = new EnvScope(switchName, null);
        using var website = new EnvScope(CouchCoopWebOrigin.EnvironmentVariable, "https://website.example");
        using var client = new EnvScope(CouchCoopWebOrigin.ClientOriginVariable, "https://client.example");
        int checks = 0;
        void Check(bool value, string reason)
        {
            Expect(value, reason);
            checks++;
        }

        using var root = new TempStaticRoot();
        var hosted = root.Path;
        var legacy = root.LegacyPath;
        File.WriteAllText(Path.Combine(hosted, "index.html"), "<html><head></head><body>new-client</body></html>");
        File.WriteAllText(Path.Combine(hosted, "offline.html"), "<html><head></head><body>offline-client</body></html>");
        foreach (var language in new[] { "de", "zh-Hans" })
            File.WriteAllText(Path.Combine(hosted, $"offline-{language}.html"), $"<html><head></head><body>offline-{language}</body></html>");
        File.WriteAllText(Path.Combine(hosted, "sw.js"), "new worker");
        File.WriteAllText(Path.Combine(hosted, "headers.txt"), "Content-Security-Policy: default-src 'self'\n"
            + "Referrer-Policy: no-referrer\nPermissions-Policy: camera=()\nX-Content-Type-Options: nosniff\nCache-Control: no-cache\n");
        Directory.CreateDirectory(Path.Combine(hosted, "assets"));
        File.WriteAllText(Path.Combine(hosted, "assets", "new-hash.js"), "new asset");
        Directory.CreateDirectory(Path.Combine(hosted, "receiver", "hash"));
        File.WriteAllText(Path.Combine(hosted, "receiver", "hash", "build.txt"), "{}");
        File.WriteAllBytes(Path.Combine(hosted, "receiver", "hash", "core.wasm"), [0, 97, 115, 109]);
        Directory.CreateDirectory(Path.Combine(legacy, "app"));
        File.WriteAllText(Path.Combine(legacy, "app", "index-testhash1.js"), "legacy javascript");
        File.WriteAllText(Path.Combine(legacy, "app", "index-testhash1.css"), "legacy css");
        File.WriteAllText(Path.Combine(legacy, "legacy-only.txt"), "legacy only");
        File.WriteAllText(Path.Combine(legacy, "index.html"), "<html><head></head><body>legacy-client</body></html>");
        File.CreateSymbolicLink(Path.Combine(legacy, "escape.txt"), Path.Combine(hosted, "index.html"));
        File.CreateSymbolicLink(Path.Combine(hosted, "escape.txt"), Path.Combine(legacy, "index.html"));

        await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(hosted),
            new CapturingAssetAdapter(), preferredPort: 0, isHeadlessClient: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        Task<HttpProbeResponse> Get(string path, string host = "192.168.1.5:13337", string? origin = null,
            bool secure = false, string peer = "192.168.1.2", bool upgrade = false, string method = "GET")
            => HostedPageRequestAsync(server, path, host, origin, secure, IPAddress.Parse(peer), upgrade, method, token);

        const string policy = "default-src 'self'";
        // Old join, Website, install and renderer links all reach the new root document.
        foreach (var path in new[] { "/", "/index.html", "/player/alex", "/?name=Alex%20Lee", "/?seat=old",
            "/?lang=en&h=192.168.1.5:13337&f=old&tunnel=first", "/?sw=off&iosInstall=force",
            "/?renderer=stream&stage=canvas&quality=low&gamepad=on&staticBg=off&raiseHand=on" })
        {
            var response = await Get(path);
            Check(response.StatusLine.Contains("200 OK") && response.Body.Contains("new-client")
                && !response.Body.Contains("legacy-client") && response.Body.Contains("couchcoop-visit"), "new page: " + path);
            Check(response.Headers["Cache-Control"] == "no-store" && response.Headers["Content-Security-Policy"] == policy
                && response.Headers["Permissions-Policy"] == "camera=()"
                && response.Headers["X-Content-Type-Options"] == "nosniff"
                && response.Headers["Referrer-Policy"] == "no-referrer", "hosted document policy: " + path);
        }
        foreach (var page in new[] { "offline.html", "offline-de.html", "offline-zh-Hans.html" })
        {
            var offline = await Get("/" + page);
            Check(offline.Body == File.ReadAllText(Path.Combine(hosted, page))
                && offline.Headers["Cache-Control"] == "no-store", page + " remains static");
        }
        foreach (var (path, type, cache) in new[]
        {
            ("/sw.js", "text/javascript; charset=utf-8", "no-cache"),
            ("/manifest.webmanifest", "application/manifest+json; charset=utf-8", "no-cache"),
            ("/headers.txt", "text/plain; charset=utf-8", "no-cache"),
            ("/assets/new-hash.js", "text/javascript; charset=utf-8", "public, max-age=31536000, immutable"),
            ("/receiver/hash/core.wasm", "application/wasm", "public, max-age=31536000, immutable"),
            ("/receiver/hash/build.txt", "application/json", "public, max-age=31536000, immutable"),
            ("/icons/icon-192.png", "image/png", "no-cache"),
        })
        {
            var response = await Get(path);
            Check(response.StatusLine.Contains("200 OK") && response.Headers["Content-Type"] == type
                && response.Headers["Cache-Control"] == cache && response.Headers["Content-Security-Policy"] == policy,
                "hosted file policy: " + path);
        }
        var redirect = await Get("/legacy?name=Alex%20Lee&seat=old");
        Check(redirect.StatusLine.Contains("302 Found") && redirect.Headers["Location"] == "/legacy/?name=Alex%20Lee&seat=old",
            "legacy slash redirect keeps old link queries");
        foreach (var path in new[] { "/legacy/", "/legacy/index.html", "/legacy/players/alex" })
        {
            var response = await Get(path);
            Check(response.StatusLine.Contains("200 OK") && response.Body.Contains("legacy-client")
                && !response.Body.Contains("new-client") && response.Body.Contains("couchcoop-visit")
                && response.Headers["Cache-Control"] == "no-store" && !response.Headers.ContainsKey("Content-Security-Policy"),
                "legacy HTML uses its own document: " + path);
        }
        var manifest = await Get("/app-boot.json", origin: "https://website.example");
        using (var boot = JsonDocument.Parse(manifest.Body))
        {
            var entry = boot.RootElement.GetProperty("entry").GetString()!;
            var css = boot.RootElement.GetProperty("css")[0].GetString()!;
            Check(boot.RootElement.GetProperty("originAllowed").GetBoolean()
                && manifest.Headers["Cache-Control"] == "no-store", "published Website can bootstrap from the host");
            Check((await Get(entry, origin: "https://website.example")).Body == "legacy javascript"
                && (await Get(css, origin: "https://website.example")).Body == "legacy css", "Website manifest URLs load legacy assets");
        }
        foreach (var path in new[] { "/legacy-only.txt", "/app/index-testhash1.js", "/legacy/assets/new-hash.js",
            "/legacy/missing.js", "/legacy/escape.txt", "/escape.txt", "/legacy/../frontend/index.html",
            "/legacy/%2e%2e/frontend/index.html", "/%2e%2e/frontend-legacy/index.html", "/legacy/%5c../frontend/index.html",
            "/assets/missing", "/assets/missing.js", "/receiver/hash/missing", "/receiver/hash/missing.wasm" })
            Check((await Get(path)).StatusLine.Contains("404"), "confined missing file: " + path);

        const string offer = "/client/session/offer.json";
        var render = "/render-stream/" + new string('a', 32);
        var resource = render + "/resources/sha256/" + new string('b', 64);
        // The runtime-free server gives 503 for an admitted socket, so the same matrix checks the actual
        // control dispatch as well as the HTTP offer, without starting a game or accepting a join.
        foreach (var (authority, origin, secure, peer, allowed, streamAllowed) in new (string, string?, bool, string, bool, bool)[]
        {
            ("192.168.1.5:13337", "http://192.168.1.5:13337", false, "192.168.1.2", true, true),
            ("192.168.1.5:80", "http://192.168.1.5", false, "10.1.1.2", true, true),
            ("pc.local:13337", "http://pc.local:13337", false, "127.0.0.1", true, true),
            ("pc.local", "http://pc.local", false, "::1", true, true),
            ("pc.local:13337", "http://pc.local", false, "127.0.0.1", false, true),
            ("room-2.pc.local:13337", "http://room-2.pc.local:13337", false, "172.16.1.2", true, true),
            ("PC.Local:13337", "http://pc.local:13337", false, "127.0.0.1", true, true),
            ("pc.local:13337", null, false, "127.0.0.1", true, true),
            ("pc.local:13337", "https://client.example", false, "127.0.0.1", true, true),
            ("pc.local:13337", "http://pc.local:13338", false, "127.0.0.1", false, true),
            ("pc.local:13337", "https://pc.local:13337", false, "127.0.0.1", false, true),
            ("pc.local:13337", "http://other.local:13337", false, "127.0.0.1", false, false),
            ("pc.local:13337", "http://pc.local:13337/path", false, "127.0.0.1", false, false),
            ("pc.local:13337", "http://pc.local:13337", false, "203.0.113.8", false, true),
            ("pc.local:13337", "https://website.example", false, "127.0.0.1", false, true),
            ("pc.local:13337", "null", false, "127.0.0.1", false, false),
            ("foreign.example:13337", "http://foreign.example:13337", false, "192.168.1.2", false, true),
            ("-pc.local", "http://-pc.local", false, "127.0.0.1", false, true),
            ("pc.local.example", "http://pc.local.example", false, "127.0.0.1", false, true),
            ("pc..local:13337", "http://pc..local:13337", false, "127.0.0.1", false, false),
            ("pc_local.local:13337", "http://pc_local.local:13337", false, "127.0.0.1", false, true),
            ("pc.local:0", "http://pc.local:0", false, "127.0.0.1", false, true),
            ("127.1:13337", "http://127.0.0.1:13337", false, "127.0.0.1", false, true),
            ("pc.local:13337", "https://pc.local:13337", true, "127.0.0.1", true, true),
            ("pc.local:13337", "https://pc.local:13338", true, "127.0.0.1", false, true),
            ("pc.local:13337", "http://pc.local:13337", true, "127.0.0.1", false, true),
            ("tunnel.example:443", "https://tunnel.example", true, "203.0.113.8", true, true),
            ("tunnel.example:443", "https://foreign.example", true, "203.0.113.8", false, false),
            ("tunnel.example:443", "https://client.example", true, "203.0.113.8", true, true),
            ("tunnel.example:443", null, true, "203.0.113.8", true, true),
            ("localhost:13337", "http://localhost:13337", false, "127.0.0.1", false, true),
            ("mypc:13337", "http://mypc:13337", false, "127.0.0.1", false, true),
            ("100.64.0.1:13337", "http://100.64.0.1:13337", false, "127.0.0.1", false, true),
        })
        {
            var response = await Get(offer, authority, origin, secure, peer);
            Check(response.StatusLine.Contains(allowed ? "200 OK" : "403 Forbidden")
                && response.Headers["Access-Control-Allow-Origin"] == (allowed ? origin ?? "" : ""),
                $"offer origin {origin ?? "(absent)"} on {authority} (secure={secure}, peer={peer})");
            var control = await Get(SessionWire.Control, authority, origin, secure, peer, upgrade: true);
            Check(control.StatusLine.Contains(allowed ? "503" : "403"), "control origin matches offer admission");
            var options = await Get(offer, authority, origin, secure, peer, method: "OPTIONS");
            Check(options.StatusLine.Contains(allowed ? "204" : "403"), "preflight matches offer admission");
            // No seat owns this route. A 410 proves origin admission reached the seat lookup.
            async Task CheckStream(bool admitted)
            {
                var status = admitted ? "410" : "403";
                Check((await Get(render + "/ws", authority, origin, secure, peer, upgrade: true)).StatusLine.Contains(status)
                    && (await Get(resource, authority, origin, secure, peer)).StatusLine.Contains(status),
                    $"stream and resource origin {origin ?? "(absent)"} on {authority} (secure={secure}, peer={peer}) expected {status}");
            }
            await CheckStream(streamAllowed);
            using var disabledLegacy = new EnvScope(switchName, "0");
            await CheckStream(allowed);
        }

        var enabled = await Get(offer + "?minor=1");
        using (var document = JsonDocument.Parse(enabled.Body))
            Check(document.RootElement.GetProperty("otherPage").GetString() == "/legacy/", "minor 1 offers legacy page");
        using (var document = JsonDocument.Parse((await Get(offer)).Body))
            Check(!document.RootElement.TryGetProperty("otherPage", out _), "old offers retain their fields");
        Check((await Get("/ws", origin: "https://website.example", upgrade: true)).StatusLine.Contains("503"),
            "Website still reaches the former control socket");
        foreach (var (path, status) in new[] { ("/ws?watch=0", "503"), ("/ws?seat=old", "410") })
        {
            var native = await Get(path, upgrade: true);
            using var disabledLegacy = new EnvScope(switchName, "0");
            Check(native.StatusLine.Contains(status) && (await Get(path, upgrade: true)).StatusLine == native.StatusLine,
                "native pack socket remains available without an Origin: " + path);
        }

        Environment.SetEnvironmentVariable(switchName, "0");
        foreach (var path in new[] { "/legacy", "/legacy/", "/legacy/app/index-testhash1.js", "/app-boot.json" })
            Check((await Get(path)).StatusLine.Contains("404"), "disabled legacy route: " + path);
        foreach (var path in new[] { "/ws", "/ws?seat=old" })
            Check((await Get(path, origin: "https://website.example", upgrade: true)).StatusLine.Contains("404"), "disabled legacy socket: " + path);
        Check((await Get("/ws?" + GatedQuery, origin: "http://192.168.1.5:13337", upgrade: true)).StatusLine.Contains("404"),
            "disabled legacy socket refuses the host's own old page");
        Check((await Get(render + "/ws", origin: "http://192.168.1.5:13337", upgrade: true)).StatusLine.Contains("410")
            && (await Get(resource, origin: "https://website.example")).StatusLine.Contains("403")
            && (await Get(resource, origin: "http://192.168.1.5:13338")).StatusLine.Contains("403")
            && (await Get(resource)).StatusLine.Contains("410"), "disabled legacy stream retains session admission");
        using (var disabled = JsonDocument.Parse((await Get(offer + "?minor=1")).Body))
            Check(!disabled.RootElement.TryGetProperty("otherPage", out _), "disabled legacy page omitted from offer");
        Check((await Get("/")).Body.Contains("new-client") && (await Get(SessionWire.Control,
            origin: "http://192.168.1.5:13337", upgrade: true)).StatusLine.Contains("503"),
            "new page and control remain reachable");

        Environment.SetEnvironmentVariable(switchName, null);
        Directory.Delete(legacy, true);
        Check((await Get("/legacy/")).StatusLine.Contains("404") && (await Get("/app-boot.json")).StatusLine.Contains("404")
            && (await Get("/")).Body.Contains("new-client"), "missing legacy folder cannot shadow the new client");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "index.html"), "legacy restored");
        Directory.Delete(hosted, true);
        Check((await Get("/")).StatusLine.Contains("404") && (await Get("/legacy/")).Body.Contains("legacy restored"),
            "missing new folder cannot fall back to legacy");
        Directory.Delete(legacy, true);
        Check((await Get("/")).StatusLine.Contains("404") && (await Get("/legacy/")).StatusLine.Contains("404"),
            "both folders missing: separate 404s");
        Console.WriteLine($"Hosted page routes: {checks} assertions");
    }

    private static async Task<HttpProbeResponse> HostedPageRequestAsync(CouchCoopBrowserServer server, string path,
        string host, string? origin, bool secure, IPAddress peer, bool upgrade, string method, CancellationToken token)
    {
        var request = $"{method} {path} HTTP/1.1\r\nHost: {host}\r\n"
            + (origin is null ? "" : $"Origin: {origin}\r\n")
            + (upgrade ? "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n"
                : "Connection: close\r\n") + "\r\n";
        using var stream = new MemoryStream();
        var bytes = Encoding.ASCII.GetBytes(request);
        stream.Write(bytes);
        stream.Position = 0;
        await server.ServeAsync(stream, secure, peer, token);
        var response = Encoding.UTF8.GetString(stream.ToArray(), bytes.Length, checked((int)stream.Length - bytes.Length));
        var split = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var lines = response[..split].Split("\r\n");
        var headers = lines.Skip(1).Select(line => line.Split(':', 2)).ToDictionary(pair => pair[0],
            pair => pair[1].Trim(), StringComparer.OrdinalIgnoreCase);
        return new HttpProbeResponse(lines[0], headers, response[(split + 4)..]);
    }
}
