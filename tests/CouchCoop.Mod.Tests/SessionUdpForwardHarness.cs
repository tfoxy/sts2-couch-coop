using System.Globalization;
using System.Net;
using CouchCoop.Mod.HostUi;

// wt-forward <udp port>: the product's browser-port UDP socket forwarding, with nothing around it, so that its cost
// can be measured. Entries come from standard input, one "entry <32 hex prefix> <target port> <client IPv4>" a
// line; "ready <port>" is printed once it takes them, and it ends when the input closes.
internal static class SessionUdpForwardHarness
{
    internal const string Verb = "wt-forward";

    internal static async Task RunAsync(int listenPort)
    {
        await using var socket = new BrowserPortUdpSocket(listenPort, _ => null, Console.Error.WriteLine);
        socket.StartForwarding();
        var forwarder = socket.Forwarder ?? throw new InvalidOperationException("The UDP port could not be used.");
        Console.WriteLine($"ready {socket.Port}");
        while (await Console.In.ReadLineAsync() is { } line)
        {
            // Without the input: it holds a prefix, which no output may show.
            if (!TryAdd(line)) throw new ArgumentException("Not an entry.");
        }

        bool TryAdd(string line)
            => line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["entry", { Length: 32 } prefix, var target, var client]
                && prefix.All(char.IsAsciiHexDigit)
                && ushort.TryParse(target, CultureInfo.InvariantCulture, out var port) && port != 0
                && IPAddress.TryParse(client, out var address)
                && forwarder.Add(Convert.FromHexString(prefix), port, address) is not null;
    }
}
