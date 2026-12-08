using System.Net;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Tests;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunInternalServerErrorsAsync()
    {
        using var root = new TempStaticRoot();
        await AssertInternalServerErrorsAreStructuredAsync(root.Path);
    }

    private static async Task AssertInternalServerErrorsAreStructuredAsync(string staticRoot)
    {
        var (previousLogPath, previousGameVersion) = (ConnectionRegistry.HostLogPath, ConnectionRegistry.HostGameVersion);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ConnectionRegistry.HostLogPath = Path.Combine(home, "couch-test-user-dir", "logs", "godot.log");
        ConnectionRegistry.HostGameVersion = "v0.test.1";
        try
        {
            await AssertInternalServerErrorResponsesAsync(staticRoot);
        }
        finally
        {
            (ConnectionRegistry.HostLogPath, ConnectionRegistry.HostGameVersion) = (previousLogPath, previousGameVersion);
        }
    }

    private static async Task AssertInternalServerErrorResponsesAsync(string staticRoot)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expectedLogPath = InternalServerErrorReport.DisplayLogPath(ConnectionRegistry.HostLogPath, OperatingSystem.IsWindows(),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), home)!;
        using var cacheRoot = new TempResourceCacheRoot();
        var logs = new List<string>();
        var runtime = new RecordingSpirectlRuntime();
        var envelopeFactory = runtime.NewEnvelopeFactory(hostLog: logs.Add);
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(staticRoot),
            new ThrowingAssetAdapter(),
            envelopeFactory,
            resourceCacheRoot: cacheRoot.Path,
            log: logs.Add, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        var response = await GetAsync(baseUri, "/res/images/boom.png?token=private-query");
        Expect(response.StatusLine.Contains("500 InternalServerError", StringComparison.Ordinal), "unexpected server errors return HTTP 500");
        Expect(response.Headers["Content-Type"] == "application/json; charset=utf-8", "non-navigation failures stay JSON");
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        Expect(root.GetProperty("type").GetString() == "error", "unexpected server errors use error envelopes");
        Expect(root.GetProperty("code").GetString() == "internal-server-error", "unexpected server errors use a stable code");
        Expect(!root.TryGetProperty("diagnostics", out _), "unexpected server errors do not expose internal diagnostics");
        var incident = root.GetProperty("incident").GetString()!;
        var fault = root.GetProperty("fault").GetString()!;
        var faultId = root.GetProperty("faultId").GetString()!;
        var version = root.GetProperty("version").GetString()!;
        Expect(System.Text.RegularExpressions.Regex.IsMatch(incident, "^E-[0-9A-HJKMNP-TV-Z]{6}$"), "incident uses Crockford base32");
        Expect(root.GetProperty("requestId").GetString() == incident, "request id is the incident");
        Expect(root.GetProperty("message").GetString() == $"The game host hit an unexpected error ({incident}). Copy these details into your bug report.", "message identifies the incident and next step");
        Expect(root.GetProperty("gameVersion").GetString() == "v0.test.1", "JSON carries the game version");
        Expect(root.GetProperty("logPath").GetString() == expectedLogPath
            && (string.IsNullOrEmpty(home) || !response.Body.Contains(home.Replace("\\", "\\\\"), StringComparison.Ordinal)),
            "JSON carries the log path with the home folder abbreviated");
        Expect(fault.StartsWith("ApplicationException in ", StringComparison.Ordinal), "fault exposes the exception type and mod frame");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(faultId, "^[0-9a-f]{8}$"), "fault id is short lowercase hex");
        Expect(!string.IsNullOrWhiteSpace(version), "version identifies the mod build");
        Expect(root.GetProperty("route").GetString() == "/res/images/boom.png", "route names the page without query data");
        AssertSafeInternalServerErrorBody(response.Body);
        Expect(logs.Any(entry => entry.Contains($"incident={incident} faultId={faultId} version={version}", StringComparison.Ordinal)
            && entry.Contains(nameof(ApplicationException), StringComparison.Ordinal)
            && entry.Contains("asset test failure", StringComparison.Ordinal)
            && entry.Contains("   at ", StringComparison.Ordinal)), "the log matches the wire incident and retains the full exception");

        var html = await GetAsync(baseUri, "/res/images/boom.png", ("Accept", "application/xhtml+xml, TEXT/HTML;q=0.9"));
        AssertHtmlInternalServerError(html);
        Expect(html.Body.Contains(WebUtility.HtmlEncode(fault), StringComparison.Ordinal), "HTML carries the encoded fault");
        Expect(html.Body.Contains(faultId, StringComparison.Ordinal), "HTML and JSON identify the same fault");
        Expect(html.Body.Contains(WebUtility.HtmlEncode(version), StringComparison.Ordinal), "HTML carries the mod build");
        Expect(html.Body.Contains("/res/images/boom.png", StringComparison.Ordinal), "HTML names the page");
        Expect(html.Body.Contains("v0.test.1", StringComparison.Ordinal), "HTML carries the game version");
        Expect(html.Body.Contains(WebUtility.HtmlEncode(expectedLogPath), StringComparison.Ordinal)
            && expectedLogPath.Contains("couch-test-user-dir", StringComparison.Ordinal)
            && (string.IsNullOrEmpty(home) || !html.Body.Contains(home, StringComparison.Ordinal)),
            "HTML shows the log path with the home folder abbreviated");

        Expect(html.Body.Contains("<html lang=\"en\">", StringComparison.Ordinal)
            && html.Body.Contains(WebUtility.HtmlEncode(ErrorPageText("eng", "title")), StringComparison.Ordinal),
            "no Accept-Language serves English");
        foreach (var (acceptLanguage, catalog, htmlLang) in new[] { ("es-MX,es;q=0.9,en;q=0.8", "esp", "es-419"), ("ja", "jpn", "ja"), ("zh-TW,fr;q=0.5", "fra", "fr") })
        {
            var localized = await GetAsync(baseUri, "/res/images/boom.png", ("Accept", "text/html"), ("Accept-Language", acceptLanguage));
            AssertHtmlInternalServerError(localized);
            Expect(localized.Body.Contains($"<html lang=\"{htmlLang}\">", StringComparison.Ordinal)
                && localized.Body.Contains(WebUtility.HtmlEncode(ErrorPageText(catalog, "title")), StringComparison.Ordinal)
                && localized.Body.Contains(WebUtility.HtmlEncode(ErrorPageText(catalog, "copy")), StringComparison.Ordinal),
                $"Accept-Language {acceptLanguage} serves the {catalog} page");
            Expect(localized.Body.Contains("Couch Co-op error E-", StringComparison.Ordinal) && localized.Body.Contains("Mod version: ", StringComparison.Ordinal),
                $"the copied block stays English under {acceptLanguage}");
        }

        var navigation = await GetAsync(baseUri, "/res/images/boom.png", ("Accept", "application/json"), ("Sec-Fetch-Mode", "navigate"));
        AssertHtmlInternalServerError(navigation);
        var encodedPage = await GetAsync(baseUri, "/res/images/%3Cboom%3E.png?token=private-query", ("Accept", "text/html"));
        AssertHtmlInternalServerError(encodedPage);
        Expect(encodedPage.Body.Contains("/res/images/&lt;boom&gt;.png", StringComparison.Ordinal)
            && !encodedPage.Body.Contains("<boom>", StringComparison.Ordinal), "HTML encodes the page path");
        Expect(logs.Count(entry => entry.Contains("code=internal-server-error ", StringComparison.Ordinal)) == 1,
            "the same fault logs once within the throttle window");

        var other = await GetAsync(baseUri, "/res/images/other-boom.png", ("Accept", "application/json"));
        Expect(other.StatusLine.Contains("500 InternalServerError", StringComparison.Ordinal), "a distinct throwing site returns 500");
        Expect(other.Headers["Content-Type"] == "application/json; charset=utf-8", "explicit JSON requests stay JSON");
        AssertSafeInternalServerErrorBody(other.Body);
        using var otherDocument = JsonDocument.Parse(other.Body);
        var otherRoot = otherDocument.RootElement;
        Expect(otherRoot.GetProperty("faultId").GetString() != faultId, "different sites have different fault ids");
        Expect(logs.Count(entry => entry.Contains("code=internal-server-error ", StringComparison.Ordinal)) == 2,
            "distinct faults both log within the throttle window");
        Expect(logs.Any(entry => entry.Contains("incident=" + otherRoot.GetProperty("incident").GetString(), StringComparison.Ordinal)),
            "the second logged failure also matches its wire incident");

        if (Environment.GetEnvironmentVariable("COUCHCOOP_TEST_DUMP_500_DIR") is { Length: > 0 } dumpDirectory)
        {
            Directory.CreateDirectory(dumpDirectory);
            await File.WriteAllTextAsync(Path.Combine(dumpDirectory, "500.json"), response.Body);
            await File.WriteAllTextAsync(Path.Combine(dumpDirectory, "500.html"), html.Body);
            foreach (var tag in new[] { "zh-CN", "de", "es-419", "es-ES", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "th", "tr" })
            {
                var page = await GetAsync(baseUri, "/res/images/boom.png", ("Accept", "text/html"), ("Accept-Language", tag));
                await File.WriteAllTextAsync(Path.Combine(dumpDirectory, $"500.{tag}.html"), page.Body);
            }
        }
    }

    private static string ErrorPageText(string language, string key)
        => CouchCoop.Mod.Localization.CouchCoopLocalization.CatalogFor(language)["couchcoop_error_page_" + key];

    private static void AssertSafeInternalServerErrorBody(string body)
    {
        foreach (var forbidden in new[] { "asset test failure", "   at ", ".cs", ":line", "private-query" })
            Expect(!body.Contains(forbidden, StringComparison.Ordinal), "wire omits " + forbidden);
    }

    private static void AssertHtmlInternalServerError(HttpProbeResponse response)
    {
        Expect(response.StatusLine.Contains("500 InternalServerError", StringComparison.Ordinal), "navigation failures return 500");
        Expect(response.Headers["Content-Type"] == "text/html; charset=utf-8", "navigation failures use HTML");
        Expect(response.Headers["Cache-Control"] == "no-store", "navigation error pages are never cached");
        Expect(response.Body.Contains("<h1>", StringComparison.Ordinal), "HTML has a readable heading");
        Expect(System.Text.RegularExpressions.Regex.IsMatch(response.Body, "E-[0-9A-HJKMNP-TV-Z]{6}"), "HTML includes its incident");
        Expect(System.Text.RegularExpressions.Regex.Matches(response.Body, "<dt>").Count == 7, "HTML labels all seven details");
        Expect(response.Body.Contains("godot.log", StringComparison.Ordinal), "HTML explains where to find the host log");
        Expect(!System.Text.RegularExpressions.Regex.IsMatch(response.Body, @"<script[^>]*\ssrc=|<link[^>]*\shref=|<img", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            "HTML loads nothing external");
        Expect(response.Body.Contains("id=\"copy\"", StringComparison.Ordinal), "HTML offers a copy button");
        Expect(response.Body.Contains($"href=\"{InternalServerErrorReport.ReportProblemUrl}\"", StringComparison.Ordinal),
            "HTML links the Workshop reporting discussion");
        AssertSafeInternalServerErrorBody(response.Body);
    }

    // A headless seat refuses to EXTRACT (CachedSpirectlAssetHttpAdapter answers `asset-extraction-unavailable`
    // rather than poisoning the shared asset cache with a 1x1), and a host whose runtime is not up yet answers
    // nothing at all. Neither is a reason for a phone's home-screen icon to 404 — the shipped placeholder is
    // still a perfectly good icon, so the route FAILS OPEN to it and says so in X-Icon-Source.
    private static async Task AssertAppIconFailsOpenAsync(string staticRoot)
    {
        using var cacheRoot = new TempResourceCacheRoot();
        var logs = new List<string>();
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(staticRoot),
            new RefusingAssetAdapter(),
            envelopeFactory: null,
            resourceCacheRoot: cacheRoot.Path,
            log: logs.Add, hostBrowserAccess: new TestHostBrowserAccess());
        var baseUri = await server.StartAsync();

        var icon = await GetAsync(baseUri, "/icons/icon-512.png");
        Expect(icon.StatusLine.Contains("200 OK", StringComparison.Ordinal), "an icon still answers when the game cannot render it");
        Expect(icon.Headers.TryGetValue("X-Icon-Source", out var source) && source == "static", "the fallback branch reports itself");
        Expect(icon.Body.Contains("shipped-icon-512", StringComparison.Ordinal), "the fallback serves the SHIPPED bytes for that size");

        // The two branches must not share an ETag: a client that cached the game-rendered icon and then hits a
        // host serving the fallback (or the reverse) has to re-fetch, not revalidate to a stale 304.
        Expect(icon.Headers.TryGetValue("ETag", out var etag) && etag.Contains("static", StringComparison.Ordinal), "the fallback's ETag is distinguishable from the rendered one's");
    }

    private sealed class RefusingAssetAdapter : ICouchCoopAssetHttpAdapter
    {
        public Task<CouchCoopAssetHttpResponse> TryGetAssetAsync(string opaqueKey, CouchCoopResourceFormat format = CouchCoopResourceFormat.Raw, CouchCoopAssetRenderSize renderSize = default, CancellationToken cancellationToken = default)
            => Task.FromResult(CouchCoopAssetHttpResponse.Missing(new CouchCoopAssetHttpError(
                "asset-extraction-unavailable",
                "Asset extraction is unavailable on this instance.",
                "key",
                opaqueKey,
                [])));
    }
}
