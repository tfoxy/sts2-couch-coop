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
    private bool _announcing;
    private bool _asked;

    internal void Begin(Action read)
    {
        lock (_gate)
        {
            _announcing = true;
            _read = read;
        }
    }

    internal void End()
    {
        lock (_gate) _read = null;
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
            _announcing = announcing;
            if (devices.Count != 0) RequestReading();
        }

        HostFirewallReading? reading = null;
        if (announcing && isWindows && Enabled
            && root.TryGetProperty("firewall", out var firewall))
        {
            var verdict = firewall.GetProperty("verdict").GetString();
            reading = new(verdict is "blocked" or "not_allowed" or "managed" or "allowed" ? verdict : "unknown");
        }
        registry.SetDeviceTrouble(devices, reading);
    }
}
