using System.Text.Json;
using CouchCoop.MirrorProtocol.Discovery;

// Read the library's emitted reply in the socket suites. The native client owns validation of incoming replies.
internal static class DiscoveryTestReply
{
    internal static HostDiscoveryReply? Read(byte[] utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8);
            var root = doc.RootElement;
            if (root.GetProperty("t").GetString() != "couchcoop-host" ||
                root.GetProperty("v").GetInt32() != HostDiscovery.ProtocolVersion) return null;
            return new HostDiscoveryReply(root.GetProperty("host").GetString()!,
                root.GetProperty("port").GetInt32(), root.GetProperty("url").GetString(),
                root.GetProperty("name").GetString(), root.GetProperty("v").GetInt32());
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
