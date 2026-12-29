using System.Text;
using System.Text.Json;

namespace CouchCoop.MirrorProtocol.Discovery;

// A discovered host. Host:Port is connect-ready; Url/Name are advisory (Name is the host machine name).
public sealed record HostDiscoveryReply(string Host, int Port, string? Url, string? Name, int Version);

public static class HostDiscovery
{
    public const string ProbeMagic = "couchcoop-discover";
    public const int ProtocolVersion = 1;

    // {"t":"couchcoop-discover","v":1}
    public static byte[] EncodeProbe()
        => Encoding.UTF8.GetBytes($"{{\"t\":\"{ProbeMagic}\",\"v\":{ProtocolVersion}}}");

    // True iff the datagram is the current, exact probe. Discovery is a bootstrap boundary: accepting a
    // missing or foreign contract here only delays a deterministic incompatibility until socket setup.
    public static bool TryDecodeProbe(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray());
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("t", out var t)
                && t.ValueKind == JsonValueKind.String
                && t.GetString() == ProbeMagic
                && root.TryGetProperty("v", out var v)
                && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt32(out var version)
                && version == ProtocolVersion;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
