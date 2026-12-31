namespace CouchCoop.Mod.Server;

/// <summary>
/// The home-screen / favicon art the SPA asks for, and where each size comes from.
/// </summary>
/// <remarks>
/// The hosted client's manifest and touch icon use these paths. If the game icon cannot be rendered,
/// the host serves the matching file from the client's icons directory.
/// </remarks>
public static class CouchCoopAppIcons
{
    /// <summary>The game's own app icon, the source every size is resampled from.</summary>
    public const string SourceResourcePath = "res://images/icon_1024.png";

    /// <summary>Hosted app icon route prefix.</summary>
    public const string RoutePrefix = "/icons/";

    private static readonly CouchCoopAppIcon[] Icons =
    [
        // 180: iOS apple-touch-icon. iOS ignores the manifest for this.
        new("/icons/icon-180.png", 180),
        // 192/512: the two manifest entries.
        new("/icons/icon-192.png", 192),
        new("/icons/icon-512.png", 512),
    ];

    /// <summary>Every icon this host serves from the game's art, in route order.</summary>
    public static IReadOnlyList<CouchCoopAppIcon> All => Icons;

    /// <summary>The icon a request path names, or <see langword="null"/> when it names none of them.</summary>
    public static CouchCoopAppIcon? TryResolve(string? rawPath)
    {
        if (string.IsNullOrEmpty(rawPath))
        {
            return null;
        }

        foreach (var icon in Icons)
        {
            if (string.Equals(rawPath, icon.Path, StringComparison.Ordinal))
            {
                return icon;
            }
        }

        return null;
    }

    /// <summary>True when this path is one of the game-rendered icons (the reserved-route predicate).</summary>
    public static bool IsIconRoute(string? rawPath) => TryResolve(rawPath) is not null;
}

/// <param name="Path">The exact request path, e.g. <c>/icons/icon-192.png</c>.</param>
/// <param name="SizePx">Square edge in pixels; both the render size asked of spirectl and the manifest's claim.</param>
public sealed record CouchCoopAppIcon(string Path, int SizePx)
{
    /// <summary>Where the static fallback copy lives, relative to the SPA static root.</summary>
    public string StaticRelativePath => Path.TrimStart('/');
}
