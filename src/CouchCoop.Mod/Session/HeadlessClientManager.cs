using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Connections;
using System.Globalization;
using System.Runtime.InteropServices;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Owns one headless game process per browser seat and manages its slot and reconnect identity.
/// Browsers normally reach seats through the host relay. Standalone tests can use a direct seat port.
/// </summary>
public sealed partial class HeadlessClientManager : IDisposable
{
    private const int MinSlot = 2;

    /// <summary>Uses the stock lobby's three couch seats when no cap probe is configured.</summary>
    private const int DefaultSeats = 3;

    /// <summary>
    /// Bounds slots to the netIds reserved by <see cref="MirrorSeatNetIds"/> so they cannot overlap remote players.
    /// </summary>
    private const int SlotCeiling = (int)(MirrorSeatNetIds.MaxNetId - BaseNetId);

    public const int HostPort = 13337;
    private const int PortStep = 10;
    private const ulong BaseNetId = 1000UL;

    // The lobby place is free immediately. Keep its game running for 30 seconds so the next
    // device can reuse it. During a run the game stays alive until the host leaves the run and lobby.
    internal static readonly TimeSpan BrowserReconnectGrace = TimeSpan.FromSeconds(30);

    // How long to wait for a SIGTERM'd headless to exit on its own (ENet leave + teardown) before
    // escalating to SIGKILL. Generous enough to let an ENet disconnect packet flush to the host,
    // short enough that slot reuse on reconnect isn't noticeably delayed.
    internal static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(3);

    internal static readonly TimeSpan DefaultSeatShutdownGrace = HeadlessDisconnectExitSequence.ForceExitDelay + TimeSpan.FromSeconds(2.5);

    // A value is passed on only if it is one plain token; anything else would be a command line we did not mean.
    private static readonly System.Text.RegularExpressions.Regex ForceSteamValue = new(
        "^[A-Za-z0-9_-]{1,16}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal TimeSpan SeatShutdownGrace { get; } = DefaultSeatShutdownGrace;

    /// <summary>Overrides the default readiness deadline in seconds within the configured clamp band.</summary>
    internal const string SeatReadyTimeoutEnvironmentVariable = "COUCHCOOP_SEAT_READY_TIMEOUT_SECONDS";

    /// <summary>
    /// Default time for a new seat to become ready. Leave room within the browser's join timeout
    /// for allocation and launch before the wait starts and for the failure to reach the browser afterward.
    /// </summary>
    internal const double DefaultSeatReadyTimeoutSeconds = 75.0;

    /// <summary>
    /// Bounds deadline overrides to prevent accidental immediate kills or excessive waits.
    /// An explicit override may exceed the browser's join timeout.
    /// </summary>
    internal const double MinSeatReadyTimeoutSeconds = 1.0;

    /// <inheritdoc cref="MinSeatReadyTimeoutSeconds"/>
    internal const double MaxSeatReadyTimeoutSeconds = 900.0;

    /// <summary>Overrides first contact in seconds using the same clamp band as readiness.</summary>
    internal const string SeatContactTimeoutEnvironmentVariable = "COUCHCOOP_SEAT_CONTACT_TIMEOUT_SECONDS";

    /// <summary>
    /// Time for a new seat to report mod startup before the host diagnoses silence.
    /// The early hello precedes asset preload. Stopping a silent seat limits potential cloud writes,
    /// and <see cref="HostProfileBackup"/> provides a separate best-effort safeguard before launch.
    /// </summary>
    internal const double DefaultSeatContactTimeoutSeconds = 60.0;

    /// <summary>
    /// The connection issue a seat that loaded a different CouchCoop build than its host is reported as.
    /// Public because the report copy, the host panel's issue mapping and the registry's confirmed-cause rule
    /// all key on the literal, and three spellings of it would drift.
    /// </summary>
    public const string SeatBuildMismatchCode = "seat-build-mismatch";

    /// <summary>A capture refusal has a classic-renderer retry instead of a version or network remedy.</summary>
    public const string SeatCaptureRefusedCode = "seat-capture-refused";

    /// <summary>
    /// Shared issue code for Steam Cloud isolation that failed or could not be confirmed. The detail says
    /// what the host observed.
    /// </summary>
    public const string SeatCloudIsolationCode = "seat-cloud-isolation-unconfirmed";

    /// <summary>
    /// A seat joined the lobby without reporting status and has no evidence of a serving listener.
    /// CouchCoop joins the lobby only after the cloud isolation guard passes.
    /// </summary>
    public const string SeatSilentAfterJoinCode = "seat-silent-after-join";

    /// <summary>
    /// The silent seat is serving: its own process recorded binding the assigned port, or an eligible
    /// listener probe answered. Status delivery runs between the two local game processes, so the remedy
    /// belongs on the host.
    /// </summary>
    public const string SeatControlBlockedCode = "seat-control-blocked";

    /// <summary>
    /// The host-service issue a session runs under only when preparing an isolated Godot user directory failed —
    /// a WARNING, not a failure: co-op works, but every player on this machine shares one settings/save profile.
    /// A fallback seat still has its own explicit log file. Public for the same reason as the code above: the
    /// panel's copy keys on the literal.
    /// </summary>
    public const string SharedUserDirCode = "host-seat-profile-shared";

    /// <summary>
    /// The host-service issue raised when the pre-spawn survey finds a FOREIGN owner on a port in the seat range
    /// and routes the new player around it. A WARNING for the same reason as the code above: the join worked, and
    /// what the operator is being told is that something else on their machine holds a port this mod needs.
    /// Public because the panel's copy mapping keys on the literal.
    /// </summary>
    public const string SeatPortOccupiedCode = "host-seat-port-occupied";

    /// <summary>
    /// The detail for a seat that is talking to this host and has not declared the isolation. The seat is running
    /// SOMETHING — the heartbeat is authenticated — so what this names is the one thing that matters: whatever it
    /// is running is not code that closed the cloud write paths.
    /// </summary>
    internal const string UndeclaredCloudIsolationDetail =
        "This player's game reported its status to the host without stating that CouchCoop's Steam Cloud save "
        + "protection is installed in it. A player's game shares the host account's cloud save storage, so one "
        + "that cannot state it has closed those writes is stopped rather than allowed to join.";

    /// <summary>
    /// The seat starts headless. Join settings arrive through the environment to preserve the hosted join path.
    /// </summary>
    internal const string SeatHeadlessArgument = "--headless";

    private static int _seatsShareTheHostProfile;

    /// <summary>
    /// Puts a seat's spirectl bridge Unix socket in an explicit directory, as <c>spirectl-bridge-slot-N.sock</c>.
    /// Unset by default, so each seat gets an instance-scoped name in <c>/tmp</c> (see
    /// <see cref="SpirectlBridgeEndpointEnvironment"/>). Setting it to <c>/tmp</c> restores the legacy shared path.
    /// Ignored on Windows, whose bridge is a named pipe.
    /// </summary>
    internal const string SeatBridgeSocketDirEnvironmentVariable = "COUCHCOOP_SEAT_BRIDGE_SOCKET_DIR";

    private const int MaxUnixSocketPathBytes = HeadlessUserDirSeeder.MaxUnixSocketPathBytes;


    // Guards the slot bookkeeping below. ORDERING RULE: nothing may block on the game's main thread while holding
    // this — the main thread takes it too (DescribeSeats on every screen change, Dispose at shutdown), so doing so
    // deadlocks the game. The two known temptations are MaxSlot (its probe marshals to the main thread; snapshot it
    // before locking — see its doc) and slot-bound callbacks (see ReportSlotBound's re-entrancy contract).
    private readonly object _lock = new();
    private readonly Dictionary<int, IHeadlessProcess> _processBySlot = [];
    private readonly Dictionary<Guid, int> _sessionToSlot = [];
    // Maps display name → slot so a reconnect with the same name reuses the live headless instance
    // instead of consuming another slot and duplicating the lobby player. Keyed case-insensitively /
    // trimmed (NormalizeName) so "Bob" and " bob " resolve to the same instance.
    private readonly Dictionary<string, int> _nameToSlot = new(StringComparer.OrdinalIgnoreCase);
    // A seat reached by a device moving away from a shared seat remembers its display name,
    // without taking the name-to-slot claim from the original seat.
    private readonly Dictionary<int, string> _unclaimedSeatNames = [];
    // netId → display name as the host resolves it. PublishRosterNames merges these into the durable roster
    // and pushes it to ready seats. _nameToSlot tracks seat allocations separately.
    private readonly Dictionary<ulong, string> _publishedNames = [];
    // Seats retained after a browser disconnect: for the run's duration, or a bounded lobby reconnect grace.
    // Reaped once the host has left both run and lobby, or quits; cleared when the browser reclaims the seat.
    private readonly HashSet<int> _detachedSlots = [];
    // A completed run is retained in the seat description until roster cleanup or a replacement launch.
    private readonly HashSet<int> _finishedSlots = [];
    /// <summary>Signals a newly finished seat to the active browser server generation, off the bookkeeping lock.</summary>
    public event Action? SeatStatusChanged;
    // A binding is shared by the old page and the session relay. Listeners may only schedule work
    // for the next frame, as the seat lock still protects the change.
    public event Action? SeatDevicesChanged;
    // Owns the still-exiting processes and reservations until their final viewer messages have had time to flush.
    private readonly Dictionary<int, Task> _runFinishedCleanup = [];
    private readonly CancellationTokenSource _runFinishedStop = new();
    private readonly Func<int, IHeadlessProcess?> _launcher;
    private readonly bool _supportsSharedRelay;
    // Probe used by WaitForReadyAsync to decide when a freshly spawned headless is serving on its port.
    // Defaults to the real HTTP poll; the test ctor injects an instant probe so the slot bookkeeping
    // (dedup / reuse / reap / release) can be exercised without a real HTTP server.
    private readonly Func<int, CancellationToken, Task<SeatListenerProbeResult>> _readinessProbe;
    // Reports the owner of an occupied seat port before launch, or null when no owner is found.
    // Tests can inject the result without opening sockets.
    private readonly Func<int, CancellationToken, Task<string?>> _seatPortProbe;
    /// <summary>
    /// Injectable clock for the seat notice's settling delay so tests can exercise it without waiting.
    /// </summary>
    private readonly TimeProvider? _seatNoticeTime;
    // Invoked when we RESPAWN a headless on a claimed-but-dead slot (a mid-run reconnect): force-evicts any
    // stale ENet peer still holding that netId on the host so the respawned headless's same-netId handshake
    // isn't rejected (IdCollision → timeout). Null in tests / when no host net server is available. Idempotent
    // on the host side (no peer → no-op), so it's safe to call even when the peer was already evicted on Release.
    private readonly Action<ulong>? _evictStalePeer;
    private readonly Dictionary<int, PeerCleanupPending> _pendingPeerCleanup = [];
    private long _nextPeerCleanupTicket;
    internal readonly record struct PeerCleanupTicket(ulong NetId, long Id);
    private sealed record PeerCleanupPending(long Id, string Reason, bool InFlight = false);
    // How many couch seats the LIVE lobby has room for (its player cap minus the host's own seat). A probe, not a
    // constant, because the cap is not ours to choose: the stock game allows four players, and the multiplayer
    // limit mods raise that — see CouchCoopLobbyParticipation.MaxCouchSeats, which is what the host wires in here.
    // Null in tests / on a headless client instance, which then get DefaultSeats.
    private readonly Func<int?>? _maxSeatsProbe;

    // Read run state on demand because it changes during play. A missing probe means no active run.
    private readonly Func<bool>? _runInProgressProbe;
    private readonly Action<int, long>? _ownedSeatCountChanged;
    private int _publishedOwnedSeatCount;
    private long _ownedSeatDemandGeneration;
    private readonly string? _gameExe;
    private readonly string? _headlessWrapper;
    // The host's own `--force-steam` value, handed on to every seat it launches (HostForceSteamValue). Read on the
    // first real launch, never at construction: the game's command-line helper is an engine call, and a Godot-less
    // process (the unit suite, the hosted-server harness) that builds a real manager would crash on it.
    private readonly Lazy<string?> _hostForceSteam = new(HostForceSteamValue);
    private bool _disposed;
    private bool _hostExiting;
    private long _hostExitStarted;
    private Task? _hostExitTask;
    private Task? _hostCaptureDisarm;
    private readonly WindowsSeatJob _windowsSeatJob = new();
    private EventHandler? _processExitHandler;
    private PosixSignalRegistration? _termSignal;

    // Every seat gets a standby capture when configured; each launch prepares its own port and evidence directory.
    private readonly StreamingSeatLaunch.Config? _streamingConfig;
    private readonly RenderCaptureAvailability.UnavailableReason? _streamingUnavailableReason;
    private readonly RenderCaptureLoadProbe _captureLoadProbe = RenderCaptureLoadProbe.Shared;
    private int _netModuleBlocked;
    public bool CaptureLoadBlocked => _captureLoadProbe.BlockedReason is not null;
    public string? RenderStreamUnavailableReason => CaptureLoadBlocked
        ? RenderCaptureAvailability.ReasonCode(RenderCaptureAvailability.UnavailableReason.NativeLoadBlocked)
        : _streamingConfig is not null ? null
        : RenderCaptureAvailability.ReasonCode(_streamingUnavailableReason ?? RenderCaptureAvailability.UnavailableReason.Unknown);

    // The offer only reads known availability. A join can run the first-use check before
    // allocation, since a classic seat cannot serve a session client.
    public bool CanStartSessionCapture()
        => _streamingConfig is { } config && _captureLoadProbe.CaptureRefusal(config.Extension) is null;

    /// <summary>Whether a seat launched now would serve WebTransport: a capture whose net module still loads.</summary>
    public bool SeatsServeWebTransport => _captureLoadProbe.BlockedReason is null && _streamingConfig?.NetModule is not null
        && Volatile.Read(ref _netModuleBlocked) == 0;

    public static int SlotToPort(int slot) => HostPort + slot * PortStep;
    public static ulong SlotToNetId(int slot) => BaseNetId + (ulong)slot;

    /// <summary>
    /// Bounds the pre-spawn survey so an unknown lobby cap cannot make every join probe the full seat range.
    /// A targeted seat and the name's existing claim are considered first because they may need a specific port.
    /// </summary>
    private const int MaxSurveyedSeatPorts = 8;

    /// <summary>
    /// Inverse of <see cref="SlotToNetId"/> for slots within the current lobby cap.
    /// Rejoining an existing roster seat has its own range check in <see cref="EnsureHeadlessAsync"/>.
    /// </summary>
    public bool TryNetIdToSlot(ulong netId, out int slot) => TryNetIdToSlot(netId, MaxSlot, out slot);

    // The lock-safe form: takes the caller's pre-lock snapshot of MaxSlot instead of evaluating the probe itself,
    // so paths that already hold _lock (EnsureHeadlessAsync) can range-check without touching MaxSlot — see its doc.
    private static bool TryNetIdToSlot(ulong netId, int maxSlot, out int slot)
    {
        slot = 0;
        if (netId < BaseNetId + MinSlot || netId > BaseNetId + (ulong)maxSlot)
        {
            return false;
        }

        slot = (int)(netId - BaseNetId);
        return true;
    }
    // Inverse of SlotToPort∘SlotToNetId: recover a headless client's ENet netId from its browser-server port,
    // so the join handler can name the real ENet player (SetClientName) using only the port EnsureHeadlessAsync
    // returned. (port − 13337) / 10 = slot; netId = 1000 + slot.
    public static ulong NetIdForPort(int port) => SlotToNetId((port - HostPort) / PortStep);

    // Keep the roster across host restarts so saved seats retain their names. Live name overrides take precedence.
    // Isolated seats receive the host roster path, and direct launches also use its directory for startup names.
    internal const string MultiplayerNamesFile = MultiplayerNameStore.FileName;

    // Internal so the test project (which references this assembly) can inject a fake launcher + probe.
    internal HeadlessClientManager(
        Func<int, IHeadlessProcess?> launcher,
        Func<int, CancellationToken, Task<bool>>? readinessProbe = null,
        Action<ulong>? evictStalePeer = null,
        Func<int?>? maxSeatsProbe = null,
        Func<int, CancellationToken, Task<string?>>? seatPortProbe = null,
        Func<bool>? runInProgressProbe = null,
        TimeProvider? seatNoticeTime = null,
        Action<int, long>? ownedSeatCountChanged = null,
        TimeProvider? browserReconnectTime = null,
        StreamingSeatLaunch.Config? streamingConfig = null,
        TimeSpan? seatShutdownGrace = null,
        bool registerProcessExit = true,
        RenderCaptureAvailability.UnavailableReason? streamingUnavailableReason = null,
        RenderCaptureLoadProbe? captureLoadProbe = null)
    {
        SeatShutdownGrace = seatShutdownGrace ?? DefaultSeatShutdownGrace;
        _streamingConfig = streamingConfig;
        _captureLoadProbe = captureLoadProbe ?? RenderCaptureLoadProbe.Shared;
        _streamingUnavailableReason = streamingUnavailableReason;
        _seatNoticeTime = seatNoticeTime;
        _browserReconnectTime = browserReconnectTime ?? TimeProvider.System;
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _supportsSharedRelay = false;
        _runInProgressProbe = runInProgressProbe;
        _readinessProbe = readinessProbe is null
            ? DefaultHttpReadinessAsync
            : async (port, token) =>
            {
                var responding = await readinessProbe(port, token).ConfigureAwait(false);
                // NotProbed, deliberately: an injected bool carries no reachability, and inventing one here
                // would let a unit harness produce a host-local-block verdict it never measured.
                return new SeatListenerProbeResult(
                    responding,
                    responding ? null : "the injected readiness probe reported no failure detail",
                    SeatPortReachability.NotProbed);
            };
        _evictStalePeer = evictStalePeer;
        _maxSeatsProbe = maxSeatsProbe;
        // Tests that omit the port probe treat all seat ports as free.
        _seatPortProbe = seatPortProbe ?? ((_, _) => Task.FromResult<string?>(null));
        _ownedSeatCountChanged = ownedSeatCountChanged;
        if (registerProcessExit) RegisterHostExit();
    }

    private HeadlessClientManager(
        string gameExe,
        string? headlessWrapper,
        Action<ulong>? evictStalePeer,
        Func<int?>? maxSeatsProbe,
        Func<bool>? runInProgressProbe,
        Action<int, long>? ownedSeatCountChanged)
    {
        _runInProgressProbe = runInProgressProbe;
        _gameExe = gameExe;
        _headlessWrapper = string.IsNullOrWhiteSpace(headlessWrapper) ? null : headlessWrapper.Trim();
        _launcher = LaunchReal;
        _supportsSharedRelay = true;
        _readinessProbe = DefaultHttpReadinessAsync;
        _evictStalePeer = evictStalePeer;
        _maxSeatsProbe = maxSeatsProbe;
        _seatPortProbe = SeatPortAvailability.DescribeOwnerAsync;
        _ownedSeatCountChanged = ownedSeatCountChanged;
        var streaming = StreamingSeatLaunch.ResolveConfigFromEnvironment();
        _streamingConfig = streaming.Config;
        _streamingUnavailableReason = streaming.Reason;
        if (streaming.Warning is { } warning) CouchCoopLog.Warn($"streaming seat: {warning}");
        if (streaming.Config is { } config)
        {
            CouchCoopLog.Info($"streaming seat available: capture={config.Extension} calibration={config.CalibrationDescription} "
                + $"maxWidth={config.MaxPresentationWidth.ToString(CultureInfo.InvariantCulture)} "
                + $"carriers={(config.NetModule is null ? "ws" : "ws,wt")}");
        }
        else if (streaming.Refusal is { } refusal)
        {
            CouchCoopLog.Warn($"streaming seat unavailable: {refusal}");
        }
        RegisterHostExit();
    }

    /// <summary>
    /// Creates a manager if the game executable path can be resolved.
    /// Returns null if the current process exe cannot be determined (tests, unusual launchers).
    /// <paramref name="evictStalePeer"/> force-disconnects a stale ENet peer by netId before a reconnect respawn
    /// reuses it (see <see cref="_evictStalePeer"/>); pass null to disable (no host net server).
    /// <paramref name="maxSeatsProbe"/> reports how many couch seats the live lobby has room for, or null when
    /// there is no lobby to ask (see <see cref="MaxSlot"/>); pass no probe at all to keep the stock three.
    /// <paramref name="runInProgressProbe"/> reports whether the host is inside a run right now (see
    /// <see cref="RunInProgress"/>), which is what refuses a mid-run seat LAUNCH; pass none and no launch is
    /// ever refused on that ground.
    /// </summary>
    public static HeadlessClientManager? TryCreate(
        Action<ulong>? evictStalePeer = null,
        Func<int?>? maxSeatsProbe = null,
        Func<bool>? runInProgressProbe = null,
        Action<int, long>? ownedSeatCountChanged = null)
    {
        var exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(exe)) return null;
        var wrapper = Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_WRAPPER");
        return new HeadlessClientManager(
            exe, wrapper, evictStalePeer, maxSeatsProbe, runInProgressProbe, ownedSeatCountChanged);
    }

    /// <summary>
    /// Whether the seat still has a name reserved for reconnect. Keep its live name override while that
    /// name is remembered because the durable roster may still name a previous occupant.
    /// </summary>
    public bool HasClaimForNetId(ulong netId)
    {
        lock (_lock)
        {
            return TryNetIdToSlot(netId, SlotCeiling, out var slot) && SeatNameForSlotLocked(slot) is not null;
        }
    }

    /// <summary>
    /// Snapshot all allocatable slots in order under the bookkeeping lock, including unused slots
    /// so browsers can offer them for a new seat.
    /// </summary>
    public IReadOnlyList<MirrorSeatDescription> DescribeSeats()
    {
        // Read the cap before locking because its probe may wait on the main thread.
        return DescribeSeatsUpTo(MaxSlot);
    }

    /// <summary>
    /// Describe seats using the caller's lobby cap to avoid an extra main-thread read.
    /// See <see cref="MaxSlotFromCap"/> for how an unknown cap is handled.
    /// </summary>
    public IReadOnlyList<MirrorSeatDescription> DescribeSeats(int? maxCouchSeats)
        => DescribeSeatsUpTo(MaxSlotFromCap(maxCouchSeats));

    // A save counts players, but their slot numbers can have gaps. Include the actual
    // roster seats above the cap without offering the intervening slots to new players.
    public IReadOnlyList<MirrorSeatDescription> DescribeSeats(int? maxCouchSeats, IReadOnlySet<ulong>? seatNetIds)
        => DescribeSeatsUpTo(MaxSlotFromCap(maxCouchSeats), seatNetIds);

    private IReadOnlyList<MirrorSeatDescription> DescribeSeatsUpTo(int maxSlot, IReadOnlySet<ulong>? seatNetIds = null)
    {
        lock (_lock)
        {
            var seats = new List<MirrorSeatDescription>(maxSlot - MinSlot + 1);
            for (var slot = MinSlot; slot <= maxSlot; slot++) Describe(slot);
            if (seatNetIds is not null && maxSlot < SlotCeiling)
                foreach (var id in seatNetIds.Order())
                    if (TryNetIdToSlot(id, SlotCeiling, out var slot) && slot > maxSlot) Describe(slot);
            return seats;

            void Describe(int slot)
            {
                var claimedName = SeatNameForSlotLocked(slot);

                var processLive = false;
                if (_processBySlot.TryGetValue(slot, out var proc))
                {
                    // A handle we still hold for an EXITED process is not a live instance (Release/reap may not have
                    // run yet — an orphaned/crashed headless). Treat a throwing handle as dead, like ReapDeadSlotsLocked.
                    try { processLive = !proc.HasExited; }
                    catch { processLive = false; }
                }

                seats.Add(new MirrorSeatDescription(
                    SlotToNetId(slot),
                    claimedName,
                    processLive,
                    _detachedSlots.Contains(slot),
                    _finishedSlots.Contains(slot))
                {
                    Devices = _sessionToSlot.Count(pair => pair.Value == slot
                        && (!_browserReconnectPending.TryGetValue(slot, out var gone) || pair.Key != gone.SessionId)),
                    ReconnectPending = _browserReconnectPending.ContainsKey(slot) && !HasPresentationReturnLocked(slot),
                    OwnerChanges = _ownerChanges.GetValueOrDefault(slot),
                });
            }
        }
    }

    /// <summary>
    /// Counts live processes even outside the current lobby cap so resource budgets account for every running seat.
    /// Uses only the seat bookkeeping.
    /// </summary>
    public int CountLiveSeatProcesses()
    {
        lock (_lock)
        {
            var live = 0;
            foreach (var proc in _processBySlot.Values)
            {
                try { if (!proc.HasExited) live++; }
                catch { /* a throwing handle is a dead one, as in DescribeSeats */ }
            }

            return live;
        }
    }

    /// <summary>
    /// Whether the trimmed, case-insensitive name already claims a slot, including one whose process exited.
    /// </summary>
    public bool HasNameClaim(string? displayName)
    {
        var name = NormalizeName(displayName);
        if (name is null) return false;
        lock (_lock)
        {
            return _nameToSlot.ContainsKey(name);
        }
    }

    /// <summary>
    /// Resolves a name claim to its netId so name-based joins can use the same seat checks as roster joins.
    /// Returns null when the name holds no claim.
    /// </summary>
    public ulong? NetIdForClaimedName(string? displayName)
    {
        var name = NormalizeName(displayName);
        if (name is null) return null;
        lock (_lock)
        {
            return _nameToSlot.TryGetValue(name, out var slot) ? SlotToNetId(slot) : null;
        }
    }
}
