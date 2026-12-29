using System.Globalization;
using System.Text.Json;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.HostUi;

/// <summary>
/// The watch and the first trouble row share one request per configured host revision. The announcer
/// accepts requests only while announcing. Its state notifications carry the answer, including later changes.
/// </summary>
internal sealed class HostFirewall(ConnectionRegistry registry, bool isWindows,
    string? account = null)
{
    internal const string EnabledEnvironmentVariable = "COUCHCOOP_FIREWALL_PROBE";

    internal static bool Enabled => IsEnabled(Environment.GetEnvironmentVariable(EnabledEnvironmentVariable));

    /// <summary>Unset is ON; an explicit falsey value or a non-positive number is OFF.</summary>
    internal static bool IsEnabled(string? rawValue)
    {
        var value = rawValue?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        if (value.Equals("off", StringComparison.OrdinalIgnoreCase)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !(int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number <= 0);
    }

    private readonly object _gate = new();
    private Func<long?, long?>? _read;
    private Action? _enqueueFix;
    private Guid? _requester;
    private bool _submitted;
    private bool _announcing;
    private bool _triggered;
    private long? _askedRevision;

    internal void Begin(Func<long?, long?> read, Action enqueueFix)
    {
        lock (_gate)
        {
            _announcing = true;
            _read = read;
            _enqueueFix = enqueueFix;
            RequestReading();
        }
    }

    internal void End()
    {
        lock (_gate)
        {
            _read = null;
            _enqueueFix = null;
            _announcing = false;
            _requester = null;
        }
    }

    // The panel hands over only the row and the verdict it explained. No callback holds the panel alive.
    internal bool TryFix(Guid row, string verdict)
    {
        lock (_gate)
        {
            if (_enqueueFix is null || !_announcing || !isWindows || !Enabled ||
                !registry.TryBeginFirewallFix(row, verdict)) return false;
            _requester = row;
            _submitted = false;
            _enqueueFix();
            return true;
        }
    }

    // Serialized with the announcer's state dispatch. A state already in flight at the press can still
    // contain the previous result, even if this is a retry on the very same row.
    internal bool SubmitFix()
    {
        lock (_gate)
        {
            if (_requester is null || !_announcing || !Enabled) return false;
            _submitted = true;
            return true;
        }
    }

    internal void FixFailed()
    {
        lock (_gate)
        {
            if (_requester is { } row) registry.FirewallFixFailed(row);
            _requester = null;
            RequestReading();
        }
    }

    internal void ReadForWatch()
    {
        lock (_gate) TriggerReading();
    }

    internal void HostChanged()
    {
        lock (_gate)
        {
            registry.ClearFirewallResults();
            _requester = null;
            RequestReading();
        }
    }

    private void TriggerReading()
    {
        if (!_announcing || !isWindows || !Enabled) return;
        _triggered = true;
        RequestReading();
    }

    // Under _gate so that the two triggers cannot both ask and End waits for the call before release.
    private void RequestReading()
    {
        if (!_triggered || _read is null || !_announcing || !isWindows || !Enabled || _requester is not null) return;
        _askedRevision = _read(_askedRevision);
    }

    internal void StateChanged(string state)
    {
        using var document = JsonDocument.Parse(state);
        var root = document.RootElement;
        var devices = HostAnnouncer.ReadTrouble(root);
        var announcing = root.TryGetProperty("announcing", out var active) && active.GetBoolean();
        lock (_gate)
        {
            _announcing = announcing && _read is not null;
            HostFirewallReading? reading = null;
            Guid? completed = null;
            string? result = null;
            if (_announcing && isWindows && Enabled && root.TryGetProperty("firewall", out var firewall))
            {
                var busy = firewall.GetProperty("busy").GetString() != "" || (_requester is not null && !_submitted);
                reading = HostFirewallReading.FromState(firewall, busy, account);
                if (!busy && _requester is not null)
                {
                    var answer = firewall.GetProperty("result").GetString();
                    // A configure can forget the running change's result before its host-change
                    // notification arrives. An empty answer belongs to no row.
                    if (!string.IsNullOrEmpty(answer))
                    {
                        completed = _requester;
                        result = answer is "done" or "refused" or "not_fixed" or "managed" ? answer : "unknown";
                    }
                    _requester = null;
                }
            }
            else _requester = null;
            registry.SetDeviceTrouble(devices, reading, completed, result);
            if (devices.Count != 0) TriggerReading();
            else RequestReading();
        }
    }
}
