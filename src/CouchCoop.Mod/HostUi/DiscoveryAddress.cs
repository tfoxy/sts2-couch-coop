using CouchCoop.MirrorProtocol.Discovery;

namespace CouchCoop.Mod.HostUi;

// One address selection per listener. Startup seeds the cache, then only discovery/announcement threads
// refresh it on demand. Holding the lock over a reading also coalesces a probe racing the announcer.
internal sealed class DiscoveryAddress(
    Uri listenerBaseUri,
    string? fixedHost,
    Func<Action<string>, IReadOnlyList<LanAddressCandidate>> ranked,
    TimeProvider time,
    Action<string> log)
{
    private static readonly TimeSpan ReadingLifetime = TimeSpan.FromSeconds(2);
    private readonly Uri? _fixedUri = fixedHost is null ? null : UriFor(listenerBaseUri, fixedHost);
    private readonly Uri _fallbackUri = UriFor(listenerBaseUri, CouchCoopHostUiServices.DiscoveryFallbackHost);
    private readonly object _gate = new();
    private long? _readAt;
    private Uri? _joinBaseUri;

    public Uri? JoinBaseUri()
    {
        if (_fixedUri is not null) return _fixedUri;

        lock (_gate)
        {
            if (_readAt is not long readAt || time.GetElapsedTime(readAt) >= ReadingLifetime)
            {
                var messages = new List<string>();
                IReadOnlyList<LanAddressCandidate> candidates;
                try
                {
                    candidates = ranked(messages.Add);
                }
                catch (Exception exception)
                {
                    // A failed adapter reading is the same as having no candidates.
                    messages.Add($"lan-address enumeration failed detail={exception.GetType().Name}");
                    candidates = [];
                }

                var host = candidates.Count == 0 ? null : candidates[0].Address.ToString();
                if (_readAt is null || host != _joinBaseUri?.Host)
                {
                    foreach (var message in messages) log(message);
                    if (candidates.Count == 0) log("lan-address none found");
                    // Include the losers, so a report of the wrong IP has the whole ranked list.
                    for (var index = 0; index < candidates.Count; index++)
                        log($"lan-address candidate rank={index} {LanAddressRanking.Describe(candidates[index])}");
                    _joinBaseUri = host is null ? null : UriFor(listenerBaseUri, host);
                }

                _readAt = time.GetTimestamp();
            }

            return _joinBaseUri;
        }
    }

    public HostDiscoveryReply Reply()
    {
        // A wildcard with no LAN address is only reachable on this PC. Never advertise the wildcard itself.
        var uri = JoinBaseUri() ?? _fallbackUri;
        return new HostDiscoveryReply(uri.Host, uri.Port, uri.ToString(), Environment.MachineName,
            HostDiscovery.ProtocolVersion);
    }

    private static Uri UriFor(Uri listenerBaseUri, string host) => new UriBuilder(listenerBaseUri)
    {
        Host = host,
        Path = "/",
        Query = string.Empty,
        Fragment = string.Empty,
    }.Uri;
}
