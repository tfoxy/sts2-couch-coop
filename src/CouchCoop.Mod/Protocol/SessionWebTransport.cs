using System.Security.Cryptography;
using System.Text;

namespace CouchCoop.Mod.Protocol;

/// <summary>How a session client may reach its seat over WebTransport.</summary>
public enum SessionWebTransportMode
{
    Off,
    /// <summary>Through the host's UDP socket, on the browser port's number.</summary>
    Shared,
    /// <summary>On the seat's own UDP port, which then listens on every interface.</summary>
    Seat,
}

/// <summary>The <c>webTransport</c> member of a session stream descriptor. It names no host: the client has one.</summary>
internal sealed record SessionWebTransportDto(int Port, IReadOnlyList<string> CertificateHashes);

internal static class SessionWebTransport
{
    internal const string EnvironmentVariable = "COUCHCOOP_SESSION_WEBTRANSPORT";

    /// <summary>The operator's choice; anything but <c>shared</c> or <c>seat</c> is off.</summary>
    internal static SessionWebTransportMode Mode
        => Environment.GetEnvironmentVariable(EnvironmentVariable)?.Trim().ToLowerInvariant() switch
        {
            "shared" => SessionWebTransportMode.Shared,
            "seat" => SessionWebTransportMode.Seat,
            _ => SessionWebTransportMode.Off,
        };

    /// <summary>
    /// The connection ID prefix that leads to the seat behind <paramref name="route"/>, the 32 digits exactly as
    /// in the stream's <c>resourceBase</c>. A client and its host derive it from the same text.
    /// </summary>
    internal static byte[] Prefix(string route)
        => SHA256.HashData(Encoding.ASCII.GetBytes("couch-webtransport/1:" + route))[..16];
}
