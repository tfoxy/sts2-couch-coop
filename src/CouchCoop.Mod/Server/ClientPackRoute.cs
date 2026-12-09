using System.Net;

namespace CouchCoop.Mod.Server;

internal sealed class ClientPackRoute(string directory, string? deployedStaticRoot)
{
    internal const string DirectoryName = "client-pack";
    private const string RouteRoot = "/" + DirectoryName;
    private const string RoutePrefix = RouteRoot + "/";
    private const string ManifestUrlName = "manifest.json";
    // The game scans every .json file in the mod directory as a mod manifest.
    private const string ManifestDiskName = "manifest";
    private const string PackExtension = ".pck";
    private const int Sha256HexLength = 64;
    private readonly string _root = Path.GetFullPath(directory);
    private readonly string? _deployedRoot = deployedStaticRoot is null
        ? null
        : Path.GetFullPath(Path.Combine(deployedStaticRoot, "..", DirectoryName));

    public static bool Matches(string path)
        => path == RouteRoot || path.StartsWith(RoutePrefix, StringComparison.Ordinal);

    public async Task ServeAsync(Stream stream, CouchCoopHttpRequest request, CancellationToken cancellationToken)
    {
        // Dispatch uses the decoded path to claim the namespace. Only literal targets can name a file.
        var fileName = request.Target.StartsWith(RoutePrefix, StringComparison.Ordinal)
            ? request.Target[RoutePrefix.Length..]
            : string.Empty;
        var isManifest = fileName == ManifestUrlName;
        var path = isManifest || IsPackFileName(fileName)
            ? TryResolveFile(isManifest ? ManifestDiskName : fileName)
            : null;
        if (path is not null)
        {
            try
            {
                await HttpResponseWriter.WriteFileAsync(
                    stream,
                    path,
                    isManifest ? "application/json" : "application/octet-stream",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Cache-Control"] = isManifest ? "no-cache" : "public, max-age=31536000, immutable"
                    },
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // The path can disappear before the response writer opens it.
            }
        }

        await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound,
            "not-found", "Client pack file was not found.", cancellationToken).ConfigureAwait(false);
    }

    private static bool IsPackFileName(string fileName)
    {
        if (fileName.Length != Sha256HexLength + PackExtension.Length
            || !fileName.EndsWith(PackExtension, StringComparison.Ordinal))
            return false;

        foreach (var digit in fileName.AsSpan(0, Sha256HexLength))
        {
            if (!char.IsAsciiHexDigitLower(digit))
                return false;
        }
        return true;
    }

    private string? TryResolveFile(string fileName)
    {
        var candidate = Path.Combine(_root, fileName);
        if (!File.Exists(candidate))
            return null;

        try
        {
            var resolvedRoot = ResolvedFilePath.Resolve(_root);
            var resolvedFile = ResolvedFilePath.Resolve(candidate);
            return StaticSpaFileProvider.IsUnderResolvedRoot(resolvedRoot, resolvedFile)
                   || _deployedRoot is not null && StaticSpaFileProvider.IsUnderResolvedRoot(_deployedRoot, resolvedFile)
                ? resolvedFile
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
