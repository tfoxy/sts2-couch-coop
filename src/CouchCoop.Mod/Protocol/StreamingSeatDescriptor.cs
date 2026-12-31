using System.Globalization;
using System.Text.RegularExpressions;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Protocol;

/// <summary>
/// The streaming seat's half of the pairing: the <c>renderStream</c> descriptor its own <c>session</c> envelope
/// carries, so this seat's viewer can open the hub.
/// </summary>
internal static class StreamingSeatDescriptor
{
    internal const int ProtocolVersion = 24;

    /// <summary>godot-scene-web's <c>GRC_LIVE_LAN_PLAINTEXT</c>: <c>allow</c> serves plain ws to LAN peers beside wss.</summary>
    internal const string LanPlaintextEnvironmentVariable = "GRC_LIVE_LAN_PLAINTEXT";

    internal const string DirectEnvironmentVariable = "COUCHCOOP_RENDER_STREAM_DIRECT";

    internal static bool IsSeatRoute(string? route)
        => route is { Length: 32 } && route.All(Uri.IsHexDigit);

    internal static BrowserRenderStreamDto? BuildRelayed(
        (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? snapshot,
        string? route, bool inputEcho = false)
    {
        if (!IsSeatRoute(route) || snapshot is not { } arm || LoopbackListen.Match(arm.Listen) is not { Success: true } hub
            || int.Parse(hub.Groups[2].Value, CultureInfo.InvariantCulture) > 65535
            || !TokenShape.IsMatch(arm.Token) || arm.StreamVersion != ProtocolVersion
            || Presentation.Match(arm.RootSize) is not { Success: true } size) return null;
        return new($"/render-stream/{route}/ws", $"/render-stream/{route}", arm.Token, arm.StreamVersion,
            [int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture)],
            InputEcho: inputEcho ? true : null);
    }

    private static readonly Regex TokenShape = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex LoopbackListen = new(
        @"^(127\.0\.0\.1|\[::1\]):([1-9][0-9]{0,4})$", RegexOptions.CultureInvariant);
    private static readonly Regex AnyOrLoopbackListen = new(
        @"^(127\.0\.0\.1|\[::1\]|0\.0\.0\.0):([1-9][0-9]{0,4})$", RegexOptions.CultureInvariant);
    private static readonly Regex Presentation = new(
        @"^([1-9][0-9]{0,4})x([1-9][0-9]{0,4})$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The hub's host and port from a listen value: a loopback literal always, <c>0.0.0.0</c> only under LAN exposure
    /// (what the host launches; any other address is not this host's launch and is not described).
    /// </summary>
    private static (string Host, int Port)? HubAddress(string? listen, bool lan)
    {
        var value = listen?.Trim();
        if (value is null) return null;
        var match = (lan ? AnyOrLoopbackListen : LoopbackListen).Match(value);
        if (!match.Success) return null;
        return (match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    private static bool ServesWebTransport(Func<string, string?> environment)
        => (environment("GRC_LIVE_CARRIERS") ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains("wt", StringComparer.Ordinal);

    /// <summary>
    /// A session descriptor's <c>webTransport</c> member for this capture: its own UDP port and the hash of its
    /// certificate. Null when it does not serve <c>wt</c> or the hash is unknown.
    /// </summary>
    internal static SessionWebTransportDto? SessionWebTransportFor(
        (string Listen, string Token, string CertificateHash, string RootSize, int StreamVersion)? snapshot,
        Func<string, string?> environment)
    {
        if (snapshot is not { } arm || !ServesWebTransport(environment)) return null;
        var lan = environment("GRC_LIVE_EXPOSE")?.Trim() == "lan";
        if (HubAddress(environment("GRC_LIVE_WT_LISTEN") ?? arm.Listen, lan) is not { Port: <= 65535 } listen) return null;
        var hash = arm.CertificateHash.Trim();
        return TokenShape.IsMatch(hash) ? new(listen.Port, [hash]) : null;
    }
}
