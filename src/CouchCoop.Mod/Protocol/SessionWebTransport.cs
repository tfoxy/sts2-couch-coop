using System.Security.Cryptography;
using System.Text;

namespace CouchCoop.Mod.Protocol;

/// <summary>The <c>webTransport</c> member of a session stream descriptor. It names no host: the client has one.</summary>
internal sealed record SessionWebTransportDto(int Port, IReadOnlyList<string> CertificateHashes);

internal static class SessionWebTransport
{
    internal const string EnvironmentVariable = "COUCHCOOP_SESSION_WEBTRANSPORT";

    /// <summary>
    /// The connection ID prefix that leads to the seat behind <paramref name="route"/>, the 32 digits exactly as
    /// in the stream's <c>resourceBase</c>. A client and its host derive it from the same text.
    /// </summary>
    internal static byte[] Prefix(string route)
        => SHA256.HashData(Encoding.ASCII.GetBytes("couch-webtransport/1:" + route))[..16];
}
