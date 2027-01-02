using System.Net;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.HostUi;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private readonly SessionPlayers _players = new(assets);
    private readonly object _pickerGate = new();
    private volatile CouchCoopRosterObserver? _pickerObserver;
    internal TimeProvider PickerClock { get; init; } = TimeProvider.System;
    private ITimer? _pickerExpiry;
    private long _pickerLease;
    private TaskCompletionSource<bool>? _pickerReady;
    private RosterFacts? _pickerRoster;
    internal event Action? PlayersPublished;
    // Reading permission for the picker must never claim a host watch or cancel a viewer's input.
    private readonly Lazy<IHostBrowserAccess> _pickerAccess = new(() => hostBrowserAccess
        ?? new HostBrowserAccessMonitor(() => { }));

    // A minor offer opens the picker before there is a control socket. Keep observing across
    // the gaps between list fetches. The one-shot expiry only detaches signals, never reads the game.
    private Task<bool> OpenPickerAsync()
    {
        lock (_pickerGate)
        {
            if (_generationStopped) return Task.FromResult(false);
            if (_isHeadlessClient || envelopeFactory is null) return Task.FromResult(true);
            if (_pickerObserver is null)
            {
                var ready = _pickerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var access = _pickerAccess.Value;
                if (access is HostBrowserAccessMonitor) access.Start();
                access.Changed += PickerAccessChanged;
                _pickerObserver = CouchCoopRosterObserver.Observe(roster => PublishPlayers(ready, roster));
                if (_headlessManager is { } manager)
                {
                    manager.SeatStatusChanged += _pickerObserver.Wake;
                    manager.SeatDevicesChanged += _pickerObserver.Wake;
                }
            }
            // A delayed first delivery must not keep a request waiting forever. Further readers
            // share its deadline until the observer has delivered the baseline.
            if (_pickerExpiry is null || _pickerReady!.Task.IsCompletedSuccessfully)
            {
                _pickerExpiry?.Dispose();
                var lease = ++_pickerLease;
                _pickerExpiry = PickerClock.CreateTimer(_ => StopPicker(lease), null,
                    ZeroClientGuard.ReleaseGrace, Timeout.InfiniteTimeSpan);
            }
            return _pickerReady!.Task;
        }
    }

    private void PickerAccessChanged(HostBrowserAccessState _) => _pickerObserver?.Wake();

    private void PublishPlayers(TaskCompletionSource<bool> ready, RosterFacts? roster)
    {
        var cap = roster?.Lobby is null ? null : CouchCoopGameFacts.ReadLobbyCap();
        var maxSeats = CouchCoopLobbyParticipation.MaxCouchSeatsOf(cap);
        var context = CouchCoopLobbyParticipation.DescribeMirrorJoinContext(roster);
        lock (_pickerGate)
        {
            if (ready != _pickerReady) return;
            // A snapshot taken before a binding must not retire the id just issued by that binding.
            lock (_sessionRegistry.PlayerIds.Gate)
            {
                var seats = _headlessManager?.DescribeSeats(maxSeats, context.SeatNetIds) ?? [];
                _players.Publish(new SessionFacts(roster, cap), _sessionRegistry, seats,
                    _pickerAccess.Value.State.Allowed, Volatile.Read(ref _requestedHostWatchCount));
            }
            _pickerRoster = roster;
            ready.TrySetResult(true);
            PlayersPublished?.Invoke();
        }
    }

    private void StopPicker(long? lease = null)
    {
        lock (_pickerGate)
        {
            if (_pickerObserver is not { } observer || (lease.HasValue && lease != _pickerLease)) return;
            _pickerObserver = null;
            _pickerReady?.TrySetResult(false);
            _pickerReady = null;
            _pickerExpiry?.Dispose();
            _pickerExpiry = null;
            if (_headlessManager is { } manager)
            {
                manager.SeatStatusChanged -= observer.Wake;
                manager.SeatDevicesChanged -= observer.Wake;
            }
            _pickerAccess.Value.Changed -= PickerAccessChanged;
            if (_pickerAccess.Value is HostBrowserAccessMonitor monitor) monitor.Stop();
            observer.Dispose();
        }
    }

    private async Task WriteSessionOfferAsync(Stream stream, bool minor1, bool isSecure, SessionLanguage language,
        string? authority, IPAddress? localAddress, IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        if (minor1 && !await AwaitPickerAsync(stream, headers, token).ConfigureAwait(false)) return;
        await WriteSessionDocumentAsync(stream, minor1,
            () => SessionWire.Offer(CanAssignSession(minor1, out var refusal),
                Environment.GetEnvironmentVariable("COUCHCOOP_SETTINGS_ANCHOR"), isSecure, minor1,
                OfferedSessionWebTransport() != SessionWebTransportMode.Off, OffersSessionAudio(), refusal, language,
                minor1 && !isSecure ? SecureWays(authority, localAddress) : null),
            headers, token).ConfigureAwait(false);
    }

    private static SessionWire.SessionSecureWays? SecureWays(string? authority, IPAddress? localAddress)
    {
        var site = CouchCoopWebOrigin.SessionSite(authority);
        var (address, way) = QrHostOptions.DescribeSecureWays(localAddress);
        return site is null && address is null && way is null ? null : new(site, address, way);
    }

    private async Task<bool> AwaitPickerAsync(Stream stream, IReadOnlyDictionary<string, string> headers,
        CancellationToken token)
    {
        if (await OpenPickerAsync().WaitAsync(token).ConfigureAwait(false)) return true;
        await HttpResponseWriter.WriteBytesAsync(stream, 503, "Service Unavailable", [], "text/plain", headers, token)
            .ConfigureAwait(false);
        return false;
    }

    private async Task WritePlayersAsync(Stream stream, string? iconPath, SessionLanguage language,
        IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        // The first reader after idle waits for the new subscription's publication. Subsequent
        // readers can use the last complete snapshot even during a change.
        if (!await AwaitPickerAsync(stream, headers, token).ConfigureAwait(false)) return;
        var snapshot = _players.Current;
        if (iconPath is null)
            await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", snapshot.ForLanguage(language), "application/json", headers, token)
                .ConfigureAwait(false);
        else if (snapshot.Icons.TryGetValue(iconPath, out var icon)
            && await icon.WaitAsync(token).ConfigureAwait(false) is { } png)
            await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", png, "image/png", headers, token).ConfigureAwait(false);
        else
            await HttpResponseWriter.WriteBytesAsync(stream, 404, "Not Found", [], "text/plain", headers, token).ConfigureAwait(false);
    }
}
