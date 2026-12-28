using System.Buffers;
using System.Text;
using System.Text.Json;
using CouchCoop.MirrorProtocol.Discovery;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.HostUi;

// Answers well-formed discovery probes with the stateless host identity. Discovery never inspects run
// state or broadcasts: the join dance does any rejecting. Lifecycle follows the browser server.
public sealed class HostDiscoveryResponder : IAsyncDisposable
{
    public const string UnavailableCode = "host-discovery-unavailable";

    // What the library is asked for a probe that passed the gate: always the exact probe, so that whatever the gate
    // accepts is answered, however large or oddly written the datagram was.
    private static readonly string ProbeRequest = Request("discovery", writer =>
        writer.WriteString("datagram", HostDiscovery.EncodeProbe()));

    /// <param name="settingsDirectory">
    /// Where the shared host library keeps this installation's identifier. Null is the mod's own user folder.
    /// </param>
    public HostDiscoveryResponder(int listenPort, Func<HostDiscoveryReply> replyFactory, Action<string>? log = null,
        string? settingsDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(replyFactory);
        var directory = settingsDirectory ?? DefaultSettingsDirectory();
        SettingsDirectory = directory;
        UdpSocket = new BrowserPortUdpSocket(listenPort,
            datagram => CreateReply(datagram, replyFactory, directory), log);
    }

    public BrowserPortUdpSocket UdpSocket { get; }
    internal string SettingsDirectory { get; }
    public int Port => UdpSocket.Port;
    public bool IsListening => UdpSocket.IsListening;

    /// <summary>
    /// The answer to a datagram, or null for one that is not the probe. The shared host library writes it, adding
    /// the host's identifier; where <see cref="HostLibrary"/> says the mod's own code runs, that writes it.
    /// </summary>
    internal static byte[]? CreateReply(ReadOnlyMemory<byte> datagram, Func<HostDiscoveryReply> replyFactory,
        string settingsDirectory)
    {
        if (!HostDiscovery.TryDecodeProbe(datagram.Span))
        {
            return null;
        }

        var reply = replyFactory();
        return HostLibrary.Current.TryCallConfigured(ConfigureRequest(reply, settingsDirectory), ProbeRequest,
                out var response)
            ? ReadReply(response)
            : HostDiscovery.EncodeReply(reply);
    }

    internal static string ConfigureRequest(HostDiscoveryReply reply, string settingsDirectory)
        => Request("configure", writer =>
        {
            writer.WriteString("name", reply.Name ?? "");
            // What the Windows firewall lists the rules under. The panel promises this name.
            writer.WriteString("title", "Slay the Spire 2");
            writer.WriteString("host", reply.Host);
            writer.WriteString("url", reply.Url);
            writer.WriteNumber("port", reply.Port);
            writer.WriteString("executable", Environment.ProcessPath ?? Path.GetFullPath(AppContext.BaseDirectory));
            writer.WriteString("settings_dir", settingsDirectory);
            writer.WriteBoolean("firewall", HostFirewall.Enabled);
        });

    private static string Request(string name, Action<Utf8JsonWriter> members)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject(name);
            members(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // Empty when the library could not answer, which it logged; a throw is logged by the socket.
    private static byte[]? ReadReply(string response)
    {
        if (response.Length == 0)
        {
            return null;
        }

        using var document = JsonDocument.Parse(response);
        return document.RootElement.GetProperty("reply").GetString() is { } reply
            ? Encoding.UTF8.GetBytes(reply)
            : null;
    }

    // The temporary folder is for a process with no engine to name the user folder: tests and the hosted harness.
    private static string DefaultSettingsDirectory()
        => Path.GetDirectoryName(CouchCoopUserFile.TryResolve("couch-host.json"))
            ?? Path.Combine(Path.GetTempPath(), "SlayTheSpire2", CouchCoopUserFile.DirectoryName);

    public ValueTask DisposeAsync() => UdpSocket.DisposeAsync();
}
