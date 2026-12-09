using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CouchCoop.Mod.Server;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunClientPackRoutesAsync()
    {
        using var root = new TempStaticRoot();
        var frontend = Path.Combine(root.Path, "frontend");
        Directory.CreateDirectory(frontend);
        File.WriteAllText(Path.Combine(frontend, "index.html"), "<!doctype html><div>spa-index</div>");
        var packRoot = Path.Combine(root.Path, "client-pack");
        await using var server = new CouchCoopBrowserServer(
            new StaticSpaFileProvider(frontend), new CapturingAssetAdapter(), preferredPort: 0);
        var baseUri = await server.StartAsync();

        const string manifestPath = "/client-pack/manifest.json";
        const string packCache = "public, max-age=31536000, immutable";
        var requests = 0;
        await AssertStatusAsync(baseUri, "GET", manifestPath, 404, "pack directory is missing");
        Directory.CreateDirectory(packRoot);
        await AssertStatusAsync(baseUri, "GET", manifestPath, 404, "manifest file is missing");

        var manifestBytes = Encoding.UTF8.GetBytes(" { \"unsigned fixture\": true }\n");
        var oldManifest = Path.Combine(packRoot, "manifest.json");
        await File.WriteAllBytesAsync(oldManifest, manifestBytes);
        await AssertStatusAsync(baseUri, "GET", manifestPath, 404, "only the JSON-suffixed disk file exists");
        File.Delete(oldManifest);
        await File.WriteAllBytesAsync(Path.Combine(packRoot, "manifest"), manifestBytes);
        await AssertFileAsync(baseUri, manifestPath, manifestBytes, "application/json", "no-cache");

        var packBytes = new byte[384 * 1024 + 19];
        new Random(42).NextBytes(packBytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(packBytes));
        var packName = hash + ".pck";
        var packPath = "/client-pack/" + packName;
        await AssertStatusAsync(baseUri, "GET", packPath, 404, "pack file is missing");
        await File.WriteAllBytesAsync(Path.Combine(packRoot, packName), packBytes);
        await AssertFileAsync(baseUri, packPath, packBytes, "application/octet-stream", packCache);

        // Put files at the rejected destinations so a loose lookup cannot pass by returning a file miss.
        foreach (var name in new[] { hash.ToUpperInvariant(), hash[..63], hash + "a" })
            File.WriteAllText(Path.Combine(packRoot, name + ".pck"), "wrong name");
        File.WriteAllText(Path.Combine(root.Path, "manifest.json"), "outside the pack root");
        Directory.CreateDirectory(Path.Combine(packRoot, "x"));
        File.WriteAllText(Path.Combine(packRoot, "x", "y.pck"), "nested pack");
        var frontendPack = Directory.CreateDirectory(Path.Combine(frontend, "client-pack")).FullName;
        File.WriteAllText(Path.Combine(frontendPack, "other.txt"), "SPA file");
        var linkedPack = new string('b', 64) + ".pck";
        File.CreateSymbolicLink(Path.Combine(packRoot, linkedPack), Path.Combine(root.Path, "manifest.json"));
        foreach (var target in new[]
        {
            "/client-pack/" + hash.ToUpperInvariant() + ".pck",
            "/client-pack/" + hash[..63] + ".pck",
            "/client-pack/" + hash + "a.pck",
            "/client-pack/../manifest.json",
            "/client-pack/%2e%2e%2fmanifest.json",
            "/client-pack/x/y.pck",
            "/client-pack/other.txt",
            "/client-pack/manifest",
            "/client-pack/" + linkedPack,
            "/client-pack%2fmanifest.json",
            "/client-pack",
            "/client-pack/",
            manifestPath + "?",
            packPath + "?file=../manifest.json",
        })
        {
            await AssertStatusAsync(baseUri, "GET", target, 404, "invalid pack target");
        }

        await AssertStatusAsync(baseUri, "HEAD", packPath, 405, "HEAD follows the GET-only static routes");
        await AssertStatusAsync(baseUri, "POST", manifestPath, 405, "POST is refused");

        // A mod manager can deploy real directories with links to individual files in its staging copy.
        var staging = Path.Combine(root.Path, "staging", "couchcoop");
        var stagingFrontend = Directory.CreateDirectory(Path.Combine(staging, "frontend")).FullName;
        var stagingPack = Directory.CreateDirectory(Path.Combine(staging, "client-pack")).FullName;
        var install = Path.Combine(root.Path, "install", "couchcoop");
        var installedFrontend = Directory.CreateDirectory(Path.Combine(install, "frontend")).FullName;
        var installedPack = Directory.CreateDirectory(Path.Combine(install, "client-pack")).FullName;
        var stagedIndex = Path.Combine(stagingFrontend, "index.html");
        var stagedManifest = Path.Combine(stagingPack, "manifest");
        var stagedPackFile = Path.Combine(stagingPack, packName);
        var stagedPrivateFile = Path.Combine(staging, "private.pck");
        await File.WriteAllTextAsync(stagedIndex, "<!doctype html><div>staged index</div>");
        await File.WriteAllBytesAsync(stagedManifest, manifestBytes);
        await File.WriteAllBytesAsync(stagedPackFile, packBytes);
        await File.WriteAllTextAsync(stagedPrivateFile, "outside the staged pack directory");
        File.CreateSymbolicLink(Path.Combine(installedFrontend, "index.html"), stagedIndex);
        File.CreateSymbolicLink(Path.Combine(installedPack, "manifest"), stagedManifest);
        File.CreateSymbolicLink(Path.Combine(installedPack, linkedPack), stagedPrivateFile);
        var farmProvider = new StaticSpaFileProvider(installedFrontend);
        await using var farmServer = new CouchCoopBrowserServer(farmProvider, new CapturingAssetAdapter(), preferredPort: 0);
        var farmUri = await farmServer.StartAsync();
        await AssertStatusAsync(farmUri, "GET", packPath, 404, "staged pack has no installed entry");
        File.CreateSymbolicLink(Path.Combine(installedPack, packName), stagedPackFile);
        await AssertStatusAsync(farmUri, "GET", "/client-pack/" + linkedPack, 404, "link escapes the staged pack directory");
        await Task.WhenAll(
            AssertFileAsync(farmUri, manifestPath, manifestBytes, "application/json", "no-cache"),
            AssertFileAsync(farmUri, packPath, packBytes, "application/octet-stream", packCache));

        await using var injectedServer = new CouchCoopBrowserServer(
            farmProvider, new CapturingAssetAdapter(), preferredPort: 0, clientPackRoot: installedPack);
        await AssertStatusAsync(await injectedServer.StartAsync(), "GET", packPath, 404,
            "injected pack directory does not trust the staged directory");
        Console.WriteLine($"client pack routes: {requests} requests passed");

        async Task<HttpRawResponse> AssertStatusAsync(Uri uri, string method, string target, int status, string scenario)
        {
            var result = await GetRawAsync(uri, target, method);
            Expect(result.StatusLine.StartsWith($"HTTP/1.1 {status} ", StringComparison.Ordinal),
                $"{scenario}: {method} {target} returned '{result.StatusLine}', expected {status}");
            Interlocked.Increment(ref requests);
            return result;
        }

        async Task AssertFileAsync(Uri uri, string target, byte[] bytes, string contentType, string cacheControl)
        {
            var result = await AssertStatusAsync(uri, "GET", target, 200, "client pack file");
            Expect(result.Headers.GetValueOrDefault("Content-Type") == contentType, $"{target} content type");
            Expect(result.Headers.GetValueOrDefault("Cache-Control") == cacheControl, $"{target} cache policy");
            Expect(result.Headers.GetValueOrDefault("Content-Length") == bytes.Length.ToString(CultureInfo.InvariantCulture),
                $"{target} content length");
            Expect(result.Headers.GetValueOrDefault("Connection") == "close", $"{target} uses the static connection policy");
            Expect(result.Body.AsSpan().SequenceEqual(bytes), $"{target} serves the file byte for byte");
        }
    }
}
