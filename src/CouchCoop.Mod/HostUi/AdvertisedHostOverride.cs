using System.Net;

namespace CouchCoop.Mod.HostUi;

public static class AdvertisedHostOverride
{
    public const string EnvironmentVariable = "COUCHCOOP_ADVERTISED_HOST";

    // Reads and validates COUCHCOOP_ADVERTISED_HOST. Returns null when unset or garbage.
    public static string? Read(Action<string>? log = null)
        => Validate(Environment.GetEnvironmentVariable(EnvironmentVariable), log);

    // Pure validator so the override is testable without mutating process environment. Accepts an IP literal or a
    // DNS host name; anything else (a full URL, a host:port pair, 0.0.0.0) is REJECTED with a log line rather than
    // advertised — a bad override would otherwise poison the QR, the label and the discovery reply at once.
    public static string? Validate(string? raw, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        var unbracketed = value.Length > 2 && value[0] == '[' && value[^1] == ']'
            ? value[1..^1]
            : value;

        if (IPAddress.TryParse(unbracketed, out var address))
        {
            if (IPAddress.Any.Equals(address) || IPAddress.IPv6Any.Equals(address))
            {
                log?.Invoke($"advertised-host override ignored value={value} reason=wildcard-address");
                return null;
            }

            // A literal is returned in its canonical form; UriBuilder re-brackets IPv6 itself.
            return address.ToString();
        }

        // Uri.CheckHostName says "999.999.999.999" is a valid DNS name (all-digit labels are legal DNS labels), so
        // a typo'd IP would sail through as a hostname and get advertised verbatim. Anything built only from
        // digits and dots was plainly MEANT to be an IPv4 literal, and it already failed to parse as one.
        if (unbracketed.All(character => char.IsAsciiDigit(character) || character == '.'))
        {
            log?.Invoke($"advertised-host override ignored value={value} reason=malformed-ip-literal");
            return null;
        }

        if (Uri.CheckHostName(unbracketed) == UriHostNameType.Dns)
        {
            return unbracketed;
        }

        log?.Invoke($"advertised-host override ignored value={value} reason=not-an-address-or-hostname");
        return null;
    }
}
