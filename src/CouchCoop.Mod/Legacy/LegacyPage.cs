using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Legacy;

internal sealed partial class LegacyPage
{
    internal const string Prefix = "/legacy";
    internal const string Path = Prefix + "/";
    internal const string DirectoryName = "frontend-legacy";
    internal static bool Enabled => Environment.GetEnvironmentVariable("COUCHCOOP_LEGACY_PAGE") != "0";
    internal static string? OtherPage => Enabled ? Path : null;

    internal static LegacyPage Register(StaticSpaFileProvider hostedFiles)
        => new(System.IO.Path.Combine(hostedFiles.RootDirectory, "..", DirectoryName));

    private LegacyPage(string root) => Files = new(root);
    internal StaticSpaFileProvider Files { get; }

    internal bool Matches(string path) => path is Prefix or "/ws" or StaticSpaFileProvider.BootManifestPath
        || path.StartsWith(Path, StringComparison.Ordinal);
}
