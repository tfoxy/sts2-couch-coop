using System.Net;
using QRCoder;

namespace CouchCoop.Mod.HostUi;

public sealed class OfflineQrCode
{
    public const int DefaultQuietZoneModules = 4;
    private readonly bool[] _darkModules;

    private OfflineQrCode(string payload, int size, int quietZoneModules, bool[] darkModules)
    {
        Payload = payload;
        Size = size;
        QuietZone = quietZoneModules;
        _darkModules = darkModules;
    }

    public string Payload { get; }
    public int Size { get; }
    public int Width => Size;
    public int Height => Size;
    public int QuietZone { get; }

    public static OfflineQrCode EncodeJoinUrl(Uri joinBaseUri, int quietZoneModules = DefaultQuietZoneModules)
    {
        ArgumentNullException.ThrowIfNull(joinBaseUri);
        if (quietZoneModules < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quietZoneModules), "Quiet zone modules must be non-negative.");
        }

        if (joinBaseUri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("The QR join URL must use http or https.", nameof(joinBaseUri));
        }

        if (!joinBaseUri.IsAbsoluteUri)
        {
            throw new ArgumentException("The QR join URL must be absolute.", nameof(joinBaseUri));
        }

        var payload = NormalizePayload(joinBaseUri);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        var sourceSize = data.ModuleMatrix.Count;
        var size = sourceSize + (quietZoneModules * 2);
        var modules = new bool[size * size];

        for (var y = 0; y < sourceSize; y++)
        {
            var sourceRow = data.ModuleMatrix[y];
            for (var x = 0; x < sourceSize; x++)
            {
                if (sourceRow[x])
                {
                    modules[(y + quietZoneModules) * size + x + quietZoneModules] = true;
                }
            }
        }

        return new OfflineQrCode(payload, size, quietZoneModules, modules);
    }

    public bool IsDark(int x, int y)
    {
        if ((uint)x >= (uint)Size || (uint)y >= (uint)Size)
        {
            throw new ArgumentOutOfRangeException($"QR module coordinate ({x}, {y}) is outside {Size}x{Size}.");
        }

        return _darkModules[(y * Size) + x];
    }

    /// <summary>
    /// Query keys that MAY survive into a scanned payload. Everything else is stripped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The strip is a real safety property, not tidying: this QR is shown on a TV to a room full of people,
    /// and a stray <c>?name=</c> picked up from wherever the URL was built would hand every scanner the
    /// same seat. Default-deny keeps that impossible no matter what a future caller passes in.
    /// </para>
    /// <para>
    /// <c>h</c> identifies the host and <c>f</c> pins its LAN RTC identity. The "web link" option encodes a PUBLIC origin
    /// whose only clue about which PC to talk to is that parameter (see
    /// <see cref="QrHostOptions.DescribeWebFor"/>). Stripping it would produce a code that scans
    /// perfectly, opens the right site, and cannot find the game — a failure that looks like a network
    /// problem and is not.
    /// </para>
    /// </remarks>
    private static readonly string[] PreservedQueryKeys = ["h", "f"];

    private static string NormalizePayload(Uri joinBaseUri)
        => new UriBuilder(joinBaseUri)
        {
            Path = string.IsNullOrEmpty(joinBaseUri.AbsolutePath) ? "/" : joinBaseUri.AbsolutePath,
            Query = PreservedQuery(joinBaseUri),
            Fragment = ClientHostFragment(joinBaseUri) is { Length: > 0 } client
                ? client : OtherAddressesFragment(joinBaseUri)
        }.Uri.ToString();

    // A plain address link may list this PC's other LAN addresses for the app (the host library's join link):
    // plain HTTP, path "/", no query, one to three canonical private IPv4 addresses. Anything else is dropped.
    private static string OtherAddressesFragment(Uri link)
    {
        const string prefix = "#a=";
        if (link.Scheme != Uri.UriSchemeHttp || link.AbsolutePath != "/" || link.Query.Length != 0
            || !link.Fragment.StartsWith(prefix, StringComparison.Ordinal))
            return string.Empty;
        var value = link.Fragment[prefix.Length..];
        var addresses = value.Split(',');
        return addresses.Length <= 3 && Array.TrueForAll(addresses, text => IPAddress.TryParse(text, out var address)
            && address.ToString() == text && LanAddressRanking.IsRfc1918(address))
            ? "a=" + value : string.Empty;
    }

    // Only a bare HTTPS or local HTTP authority can be carried to the dedicated client.
    private static string ClientHostFragment(Uri link)
    {
        const string prefix = "#host=";
        if (!link.Fragment.StartsWith(prefix, StringComparison.Ordinal) || link.Query.Length != 0
            || link.GetLeftPart(UriPartial.Path) != Server.CouchCoopWebOrigin.ClientOrigin() + "/")
            return string.Empty;
        var value = link.Fragment[prefix.Length..];
        const string http = "http://";
        if (value.StartsWith(http, StringComparison.Ordinal))
            return Server.LocalSessionHttp.AllowsAuthority(value[http.Length..]) ? "host=" + value : string.Empty;
        return Uri.TryCreate(value, UriKind.Absolute, out var host) && host.Scheme == Uri.UriSchemeHttps
            && host.UserInfo.Length == 0 && host.Port > 0 && value == host.GetLeftPart(UriPartial.Authority)
            && value != link.GetLeftPart(UriPartial.Authority)
            ? "host=" + value : string.Empty;
    }

    private static string PreservedQuery(Uri joinBaseUri)
    {
        if (joinBaseUri.GetLeftPart(UriPartial.Authority) == Server.CouchCoopWebOrigin.ClientOrigin())
            return string.Empty;
        var query = joinBaseUri.Query.TrimStart('?');
        if (query.Length == 0)
        {
            return string.Empty;
        }

        var kept = new List<string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            if (Array.Exists(PreservedQueryKeys, preserved => string.Equals(key, preserved, StringComparison.Ordinal)))
            {
                kept.Add(pair);
            }
        }

        return string.Join("&", kept);
    }
}
