using System.Text.Json;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.HostUi;

/// <summary>
/// The watch and the first trouble row share one request for the lifetime of the listener. The announcer
/// accepts requests only while announcing. Its state notifications carry the answer, including later changes.
/// </summary>
internal sealed class HostFirewall(ConnectionRegistry registry, bool isWindows,
    Func<CancellationToken, Task<WindowsFirewallReading?>>? probe = null)
{
    internal static bool Enabled => WindowsFirewallProbe.IsEnabled(
        Environment.GetEnvironmentVariable(WindowsFirewallProbe.EnabledEnvironmentVariable));

    private readonly object _gate = new();
    private Action? _read;
    private Action? _enqueueFix;
    private Guid? _requester;
    private bool _submitted;
    private bool _announcing;
    private bool _asked;

    internal void Begin(Action read, Action enqueueFix)
    {
        lock (_gate)
        {
            _announcing = true;
            _read = read;
            _enqueueFix = enqueueFix;
        }
    }

    internal void End()
    {
        lock (_gate)
        {
            _read = _enqueueFix = null;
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
        }
    }

    internal Task<WindowsFirewallReading?> ReadForWatchAsync(CancellationToken token)
    {
        // A missing announcer (including a failed start) never selects the old probe on a library host.
        lock (_gate)
        {
            if (_read is not null || HostLibrary.Current.Available)
            {
                RequestReading();
                return Task.FromResult<WindowsFirewallReading?>(null);
            }
        }

        return (probe ?? WindowsFirewallProbe.ReadAsync)(token);
    }

    // Under _gate so that the two triggers cannot both ask and End waits for the call before release.
    private void RequestReading()
    {
        if (_asked || _read is null || !_announcing || !isWindows || !Enabled) return;
        _asked = true;
        _read();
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
            if (devices.Count != 0) RequestReading();
            HostFirewallReading? reading = null;
            Guid? completed = null;
            string? result = null;
            if (_announcing && isWindows && Enabled && root.TryGetProperty("firewall", out var firewall))
            {
                var verdict = firewall.GetProperty("verdict").GetString();
                var busy = firewall.GetProperty("busy").GetString() != "" || (_requester is not null && !_submitted);
                reading = new(verdict is "blocked" or "not_allowed" or "managed" or "allowed" ? verdict : "unknown", busy);
                if (!busy && _requester is not null)
                {
                    completed = _requester;
                    var answer = firewall.GetProperty("result").GetString();
                    result = answer is "done" or "refused" or "not_fixed" or "managed" ? answer : "unknown";
                    _requester = null;
                }
            }
            else _requester = null;
            registry.SetDeviceTrouble(devices, reading, completed, result);
        }
    }
}
