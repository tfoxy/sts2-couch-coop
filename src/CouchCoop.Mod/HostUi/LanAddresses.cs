using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace CouchCoop.Mod.HostUi;

/// <summary>
/// This PC's LAN addresses, from the shared host library or, where <see cref="HostLibrary"/> says so, from
/// <see cref="LanAddressRanking"/>. Every reader of addresses comes through here.
/// </summary>
/// <remarks>
/// The library's answers are read back into <see cref="LanAddressCandidate"/>, so that the score, the log line and
/// the QR dialog's grouping are computed from them exactly as they are from the mod's own reading. The library
/// lists only what can be offered, best first; the mod's own reading lists everything in the system's order, for
/// its callers to filter and rank.
/// </remarks>
internal static class LanAddresses
{
    private const string AddressesRequest = """{"addresses":{}}""";

    /// <summary>The candidates for a caller that filters and ranks them itself.</summary>
    public static IReadOnlyList<LanAddressCandidate> Gather(Action<string>? log = null)
        => HostLibrary.Current.TryCall(AddressesRequest, out var response)
            ? Read(response, log)
            : LanAddressRanking.GatherFromOs(log);

    /// <summary>The addresses that can be offered, best first.</summary>
    public static IReadOnlyList<LanAddressCandidate> Ranked(Action<string>? log = null)
        => HostLibrary.Current.TryCall(AddressesRequest, out var response)
            ? Read(response, log)
            : LanAddressRanking.Rank(LanAddressRanking.GatherFromOs(log));

    /// <summary>The given candidates that can be offered, best first.</summary>
    public static IReadOnlyList<LanAddressCandidate> Rank(IReadOnlyList<LanAddressCandidate> candidates)
        => HostLibrary.Current.TryCall(RankRequest(candidates), out var response)
            ? Read(response, null)
            : LanAddressRanking.Rank(candidates);

    /// <summary>
    /// The library's link to the game at <paramref name="host"/>, which lists this PC's other addresses for a
    /// device that cannot reach that one. Null where the mod's own code runs or the library gives no link.
    /// </summary>
    public static string? JoinLink(string host, int port)
    {
        var request = JsonSerializer.Serialize(new { join_link = new { address = host, port } });
        if (!HostLibrary.Current.TryCall(request, out var response) || response.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response);
            var link = document.RootElement.GetProperty("link").GetString();
            return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp ? link : null;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="JoinLink"/> for the rows of one building of the QR dialog's list, on the game thread. Each call reads this
    /// PC's adapters, and there can be a row for each of many, so the list is asked for once and reused. The library
    /// leaves only the address in front out of it, so an address that is not listed gets the list as it is; a listed
    /// one, and a front that is not an IPv4 address, is asked for itself.
    /// </summary>
    /// <param name="ask">Test seam; null is <see cref="JoinLink"/>.</param>
    public static Func<string, int, string?> JoinLinks(Func<string, int, string?>? ask = null)
    {
        ask ??= JoinLink;
        var asked = false;
        // What follows the address: "" with nothing else to list, null where there is no link.
        string? list = null;
        return (host, port) =>
        {
            if (!asked)
            {
                // A name, so that the list leaves out none of this PC's addresses.
                list = ask("list.invalid", port) is { } link
                    ? link.IndexOf('#') is var at and >= 0 ? link[at..] : ""
                    : null;
                asked = true;
            }

            if (list is null)
            {
                return null;
            }

            return IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork
                && address.ToString() == host && !list.Split('=', ',').Contains(host)
                ? $"http://{host}:{port}/{list}"
                : ask(host, port);
        };
    }

    internal static string RankRequest(IReadOnlyList<LanAddressCandidate> candidates)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("rank");
            writer.WriteStartArray("adapters");
            foreach (var candidate in candidates)
            {
                writer.WriteStartObject();
                writer.WriteString("name", candidate.InterfaceName);
                writer.WriteString("type", candidate.InterfaceType.ToString());
                writer.WriteBoolean("up", candidate.Status == OperationalStatus.Up);
                writer.WriteBoolean("loopback", candidate.IsLoopbackInterface);
                writer.WriteString("address", candidate.Address.ToString());
                writer.WriteString("origin", candidate.PrefixOrigin.ToString());
                writer.WriteBoolean("gateway", candidate.HasIpv4Gateway);
                writer.WriteString("virtual", candidate.Virtual switch
                {
                    VirtualAdapterSignal.OsFlags => "os",
                    VirtualAdapterSignal.Description => "name",
                    _ => "",
                });
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // Never throws: a list that cannot be read is no candidates, as a failed reading of the system is.
    internal static IReadOnlyList<LanAddressCandidate> Read(string response, Action<string>? log)
    {
        if (response.Length == 0)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                log?.Invoke($"lan-address enumeration failed detail={error.GetString()}");
            }

            var candidates = new List<LanAddressCandidate>();
            foreach (var entry in root.GetProperty("addresses").EnumerateArray())
            {
                candidates.Add(new LanAddressCandidate(
                    entry.GetProperty("adapter").GetString() ?? "",
                    Enum.Parse<NetworkInterfaceType>(entry.GetProperty("type").GetString() ?? ""),
                    OperationalStatus.Up,
                    IsLoopbackInterface: false,
                    IPAddress.Parse(entry.GetProperty("address").GetString() ?? ""),
                    Enum.Parse<PrefixOrigin>(entry.GetProperty("origin").GetString() ?? ""),
                    entry.GetProperty("gateway").GetBoolean(),
                    entry.GetProperty("virtual").GetString() switch
                    {
                        "os" => VirtualAdapterSignal.OsFlags,
                        "name" => VirtualAdapterSignal.Description,
                        _ => VirtualAdapterSignal.None,
                    }));
            }

            return candidates;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException
            or InvalidOperationException or ArgumentException or FormatException)
        {
            log?.Invoke($"lan-address enumeration failed detail={exception.GetType().Name}");
            return [];
        }
    }
}
