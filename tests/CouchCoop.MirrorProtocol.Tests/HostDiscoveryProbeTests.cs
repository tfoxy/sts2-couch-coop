using System.Text;
using CouchCoop.MirrorProtocol.Discovery;

namespace CouchCoop.MirrorProtocol.Tests;

internal static class HostDiscoveryProbeTests
{
    public static void Run()
    {
        ProbeEncodeDecode();
        Check.That(!HostDiscovery.TryDecodeProbe("""{"t":"couchcoop-host","v":1,"host":"127.0.0.1","port":13337}"""u8),
            "a reply is not decoded as a probe");
        Check.That(!HostDiscovery.TryDecodeProbe("""{"t":"something-else","v":1}"""u8), "wrong probe magic rejected");
        Check.That(!HostDiscovery.TryDecodeProbe("""{"t":"couchcoop-discover"}"""u8), "probe without v rejected");
        Check.That(!HostDiscovery.TryDecodeProbe("""{"t":"couchcoop-discover","v":99}"""u8), "foreign probe version rejected");
        Check.That(!HostDiscovery.TryDecodeProbe("not json at all"u8), "garbage probe rejected");
        Check.That(!HostDiscovery.TryDecodeProbe([]), "empty probe rejected");
        Check.That(!HostDiscovery.TryDecodeProbe("[1,2,3]"u8), "non-object probe rejected");
    }

    private static void ProbeEncodeDecode()
    {
        var probe = HostDiscovery.EncodeProbe();
        Check.That(probe.Length < 512, "probe stays under 512 bytes (no fragmentation)");
        Check.That(HostDiscovery.TryDecodeProbe(probe), "encoded probe decodes as a probe");

        // The exact wire shape the design pins.
        Check.Equal(Encoding.UTF8.GetString(probe), "{\"t\":\"couchcoop-discover\",\"v\":1}", "probe wire shape");
    }

}
