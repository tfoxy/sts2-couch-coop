using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Connections;
using System.Globalization;
using System.Runtime.InteropServices;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Session;

/// <summary>
/// Manages per-browser-player headless game instances. When a non-host browser player joins,
/// the host mod spawns a headless Godot process for them (slot 2, slot 3, …).
/// Each headless runs the full CouchCoop mod stack and streams its own scene tree to that
/// player's browser through a relay on the host port. A direct seat-port path remains for standalone tests.
///
/// Headless launch: <c>COUCHCOOP_HEADLESS_WRAPPER</c> env var (e.g.
/// <c>"gamescope --backend headless -W 1280 -H 720 -w 1280 -h 720 -r 16 --"</c>) prefixes the
/// game exe. If unset, the game exe is invoked directly (works without a display for testing).
///
/// Join: NO game CLI args — a seat is launched with <c>--headless</c> alone and is told everything through the
/// environment (<c>COUCHCOOP_CLIENT_ID</c>, <c>COUCHCOOP_HOST_NETID</c>, <c>COUCHCOOP_JOIN_HOST</c>). Inside the
/// seat, <c>CommandLineOverridePatch</c> re-materializes <c>fastmp=join</c> + <c>clientId</c> so the game's own
/// <c>NJoinFriendScreen</c> auto-join runs unchanged and dials the host's ENet listener on
/// <c>127.0.0.1:33771</c>. See <see cref="SeatLaunchEnvironment"/>.
///
/// NetId: slot 2 → 1002, slot 3 → 1003, slot 4 → 1004 (matches v1 RemotePlayerRegistry). How FAR the slots run
/// is not fixed: the top slot follows the live lobby's player cap (see <see cref="MaxSlot"/>), which the stock
/// game sets to four players — host + three seats — and the multiplayer limit mods raise.
/// </summary>
public sealed partial class HeadlessClientManager : IDisposable
{
    private const int MinSlot = 2;

    /// <summary>
    /// Seats available when NO probe is wired at all (a standalone browser server, a test). Three — the stock
    /// game's four-player lobby minus the host's own seat — so an un-probed manager behaves exactly as it did
    /// before the cap became dynamic. A wired probe that reports an unknown cap is a different case; see
    /// <see cref="MaxSlot"/>.
    /// </summary>
    private const int DefaultSeats = 3;

    /// <summary>
    /// The highest slot a seat can ever occupy, whatever the lobby says. Slot → netId is <c>1000 + slot</c> and
    /// <see cref="MirrorSeatNetIds"/> reserves 1001..1099 for couch seats, so slot 99 is where the seat identity
    /// space itself runs out — past it a "seat" would collide with a genuine remote player and the pickers would
    /// stop classifying it. Nothing in the product is expected to reach this; it exists so a garbage lobby value
    /// (or a future limit mod with no ceiling of its own) cannot walk the allocator out of the guard band.
    /// </summary>
    private const int SlotCeiling = (int)(MirrorSeatNetIds.MaxNetId - BaseNetId);

    public const int HostPort = 13337;
    private const int PortStep = 10;
    private const ulong BaseNetId = 1000UL;

    // A screen lock or refresh should not cold-start a new copy of the game. Keep the lobby seat for a short
    // return to the phone; a player who leaves still frees their process and lobby slot within two minutes.
    // Run seats keep the existing, stronger lifetime: until the host leaves the run and lobby.
    internal static readonly TimeSpan BrowserReconnectGrace = TimeSpan.FromMinutes(2);

    // How long to wait for a SIGTERM'd headless to exit on its own (ENet leave + teardown) before
    // escalating to SIGKILL. Generous enough to let an ENet disconnect packet flush to the host,
    // short enough that slot reuse on reconnect isn't noticeably delayed.
    internal static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(3);

    internal static readonly TimeSpan DefaultSeatShutdownGrace = HeadlessDisconnectExitSequence.ForceExitDelay + TimeSpan.FromSeconds(2.5);

    // A value is passed on only if it is one plain token; anything else would be a command line we did not mean.
    private static readonly System.Text.RegularExpressions.Regex ForceSteamValue = new(
        "^[A-Za-z0-9_-]{1,16}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal TimeSpan SeatShutdownGrace { get; } = DefaultSeatShutdownGrace;

    /// <summary>
    /// TUNING knob for <see cref="SeatReadyTimeout"/>, in seconds. Same polarity as
    /// <see cref="SeatMemoryTuningEnvironment"/>: an operator value WINS over ours — the default is a guess about
    /// somebody else's PC, and the person running the host is the only one who can see how slow it actually is.
    /// Not contract: a seat spawned under any of these values joins and plays identically.
    /// </summary>
    internal const string SeatReadyTimeoutEnvironmentVariable = "COUCHCOOP_SEAT_READY_TIMEOUT_SECONDS";

    /// <summary>
    /// How long a freshly spawned seat gets to start serving its browser port before the host gives up and kills
    /// it (see <see cref="WaitForReadyAsync"/>).
    /// <para>
    /// 75s, and the number is chosen against the BROWSER's budget, not against a stopwatch on a developer's PC.
    /// The page gives up on a silent host after 90s (<c>JOIN_TIMEOUT_MS</c> in <c>MirrorApp.vue</c>), so anything
    /// at or past 90 here means the host kills a seat the phone has ALREADY abandoned, and anything well short of
    /// it — the old 60 — kills seats the phone would still have accepted, which is the bug this replaced: a cold
    /// seat routinely takes 20-30s on a desktop, and a Steam Deck (4 cores / 8 threads at a 15W TDP shared with
    /// the GPU, already running the host game) is exactly the machine that runs past it while starting normally.
    /// The 15s of headroom that is left is not spare: the phone's clock starts at its join message, ahead of ours
    /// (slot bookkeeping, the roster write, the process spawn), and the timeout line then has to reach the
    /// panel and the rejection reach the phone while it is still listening. Failing visibly beats failing silently,
    /// so the host must always lose the race to the browser rather than tie it.
    /// </para>
    /// </summary>
    internal const double DefaultSeatReadyTimeoutSeconds = 75.0;

    /// <summary>
    /// Clamp band for <see cref="SeatReadyTimeoutEnvironmentVariable"/>. The floor exists so a typo (or a zero)
    /// cannot turn every join into an instant kill; the ceiling so a fat-fingered value cannot park a viewer on
    /// "Joining…" for a quarter of an hour. Between them we do as we are told, INCLUDING past the browser's own
    /// 90s ceiling — an operator debugging a very slow machine with a patched page is a real case, and second-
    /// guessing them here would just move the argument into the code.
    /// </summary>
    internal const double MinSeatReadyTimeoutSeconds = 1.0;

    /// <inheritdoc cref="MinSeatReadyTimeoutSeconds"/>
    internal const double MaxSeatReadyTimeoutSeconds = 900.0;

    /// <summary>
    /// TUNING knob for <see cref="SeatContactTimeout"/>, in seconds. Same polarity and the same clamp band as
    /// <see cref="SeatReadyTimeoutEnvironmentVariable"/>: an operator value wins, inside
    /// <see cref="MinSeatReadyTimeoutSeconds"/>..<see cref="MaxSeatReadyTimeoutSeconds"/>.
    /// </summary>
    internal const string SeatContactTimeoutEnvironmentVariable = "COUCHCOOP_SEAT_CONTACT_TIMEOUT_SECONDS";

    /// <summary>
    /// How long a spawned seat gets to say ANYTHING to the host before it is killed — as opposed to
    /// <see cref="DefaultSeatReadyTimeoutSeconds"/>, which is how long it gets to become usable.
    /// <para>
    /// 60s, and unlike the readiness deadline this one is not measured against the browser's patience. What makes
    /// it safe is that a seat says hello from <see cref="HeadlessSeatCloudIsolationGuard"/> — the first patch-time
    /// thing in mod init — rather than from the connection reporter a hundred lines below it. So the only work
    /// inside this window is the game's own boot up to mod init, NOT the 20-30s asset preload that dominates a
    /// cold start and that a 15W handheld can run well past while starting perfectly normally. So silence past
    /// this buys nothing, and the host stops the seat rather than spending the rest of the readiness deadline
    /// finding out whether it will ever serve a browser.
    /// </para>
    /// <para>
    /// WHAT the silence MEANS is decided elsewhere — see <c>ClassifySilentSeat</c>. A member is a seat CouchCoop
    /// did run in (see <see cref="SeatSilentAfterJoinCode"/>), and is a different fault with a different remedy. A
    /// non-member is NOT thereby a seat with none of our code in it: a healthy seat on a slow machine is still
    /// outside the lobby at this deadline, so it is cleared only by its own port record. Without one, it may be a
    /// game the mod never loaded in (its lane was refused, a foreign copy won the assembly load, or the loader's
    /// blanket catch swallowed a bootstrap failure) with the host account's Steam Cloud save storage attached and
    /// nothing installed to keep it out — the exposure this deadline exists to cut short.
    /// </para>
    /// <para>
    /// 60 AND NOT 35. The window is the game's own boot, and that boot is not the same on every platform: on a
    /// Linux desktop first contact arrives within a few seconds idle and roughly twice that with every core
    /// saturated, but a Mac seat boots several times slower than that while the host game is running, so 35
    /// left a loaded Mac under a 2x margin and an older one none at all — healthy Mac seats were stopped with
    /// "could not promise to leave your Steam Cloud saves alone". The loaded figure on the slowest machine we
    /// support is the one this default has to survive — a host is never idle at the moment it spawns a seat.
    /// It stays well short of <see cref="DefaultSeatReadyTimeoutSeconds"/>, so a seat that only just made
    /// contact still has time to become usable. The asymmetry that picks the safe direction is unchanged:
    /// killing a HEALTHY seat breaks a join that would have worked, while waiting longer to kill an unmodded one
    /// costs almost nothing, because by the paragraph below that seat has already written. Every seat's figure
    /// is logged once as <c>seat first contact slot=N afterMs=…</c> — stderr only,
    /// so it is in the host's stdio capture and never in <c>godot.log</c> — so an operator can read it off a
    /// live run. An operator can still raise it for their own machine with the env var, which is why this is a
    /// default and not a constant.
    /// </para>
    /// <para>
    /// SAID PLAINLY: this SHRINKS the window, it does not close it. An unmodded game runs its own startup cloud
    /// sync at its normal startup time, which is INSIDE these 60 seconds — so a seat killed here may already have
    /// written. The window is also wider than this number: a process with none of our code in it cannot answer
    /// the graceful stop either, so it lives for this deadline PLUS the five-second shutdown deadline before the
    /// forced exit (the cleanup report shows:
    /// <c>cleanup: Forced exit after the five-second graceful shutdown deadline</c>). What actually covers that
    /// case is <see cref="HostProfileBackup"/>, the host-side copy taken before any seat of the session can
    /// exist. Do not read this deadline as a guarantee.
    /// </para>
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
    /// The connection issue a seat that cannot be shown to be keeping its saves out of the host account's Steam
    /// Cloud storage is reported as. Public for the same reason as the code above: the report copy, the panel's
    /// issue mapping and the registry's confirmed-cause rule all key on the literal.
    /// </summary>
    /// <remarks>
    /// ONE CODE FOR BOTH SHAPES, because the player's position is identical in both and so is the remedy: a seat
    /// that said it could not install the protection (<see cref="HeadlessSeatCloudIsolationGuard.FailureErrorCode"/>),
    /// and a seat that never said it had. The two are told apart in the DETAIL, which is where a support report
    /// needs the difference; the friendly copy above it would read the same either way.
    /// </remarks>
    public const string SeatCloudIsolationCode = "seat-cloud-isolation-unconfirmed";

    /// <summary>
    /// The issue a seat is failed with when it JOINED the host's lobby and then never reported to the host at
    /// all. Public for the same reason as the code above: the report copy and the panel's issue mapping key on
    /// the literal.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY THIS IS NOT <see cref="SeatCloudIsolationCode"/>, which is what every silent seat used to be called.
    /// A seat can only appear in the host's lobby because CouchCoop put it there:
    /// <c>CommandLineOverridePatch.Apply()</c> is what re-materializes <c>fastmp=join</c> inside the seat, and
    /// <c>HeadlessSeatCloudIsolationGuard.EnforceOrExit()</c> runs BEFORE it and exits the process when the
    /// protection could not be installed. So host lobby membership PROVES the isolation guard already passed,
    /// and telling that player their saves might have been touched is not a cautious answer — it is a false one,
    /// about the one subject where a false alarm costs the most trust.
    /// </para>
    /// <para>
    /// What it does mean is narrower and more useful: the mod started, got as far as joining, and then stopped
    /// short of <c>HeadlessConnectionReporter.Initialize</c>. Everything between those two points is seat-only
    /// setup, which is exactly why the host's own game can be running perfectly while this fails — and why the
    /// remedy named below is the seat's own log and the other mods loaded beside us, not the host's firewall,
    /// its ports, or the player's network.
    /// </para>
    /// </remarks>
    public const string SeatSilentAfterJoinCode = "seat-silent-after-join";

    /// <summary>
    /// The issue a seat is failed with when it is demonstrably ALIVE AND SERVING — its browser listener answers
    /// this host, or it has written the port it bound — and still cannot get a status through the authenticated
    /// control channel. Public for the same reason as the codes above: the report copy, the panel's issue
    /// mapping and <c>CouchCoopWebSocketConnection.ClassifyFailedSpawn</c> all key on the literal.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WHY THIS IS NOT <see cref="SeatSilentAfterJoinCode"/>. That code's copy tells the operator their player's
    /// game "stopped responding" and its detail names another installed mod as the usual reason. Both are
    /// reasonable for a seat that went quiet and cannot be reached — and both are FALSE for a seat that is
    /// answering HTTP on its own port while it says nothing to us. Seen in the field: a seat that
    /// had joined the host's lobby, bound its port and was still idling normally 74 seconds later, reported to
    /// the player as a startup timeout. Nothing in that seat stopped, and nothing in it needed disabling.
    /// </para>
    /// <para>
    /// What it does mean is one-directional and local: two processes of the same game, on one computer, over
    /// 127.0.0.1, and the seat→host direction is not getting through. So the remedy named is the machine's own
    /// filtering — a proxy, a VPN, security software — and never the player's device, their network or the
    /// router, none of which are anywhere near this wire.
    /// </para>
    /// </remarks>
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
    /// The game argument every couch seat is launched with. Everything that used to travel on the command line
    /// (<c>-fastmp join</c>, <c>--clientId N</c>) is now environment-driven and re-materialized inside the seat by
    /// <see cref="Patches.CommandLineOverridePatch"/>. A visible <c>-fastmp</c> is exactly what made a normally
    /// hosted session look like the local-multiplayer test path, and argv is unreliable in the embedded host.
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
    // netId → display name as the HOST resolves it (its own Steam persona, remote Steam friends, and the couch
    // seats), pushed in by PublishRosterNames and republished to the seats through mp_names.json. Separate from
    // _nameToSlot because it is not a slot allocation: these netIds are mostly NOT ours to spawn.
    private readonly Dictionary<ulong, string> _publishedNames = [];
    // Seats retained after a browser disconnect: for the run's duration, or a bounded lobby reconnect grace.
    // Reaped once the host has left both run and lobby, or quits; cleared when the browser reclaims the seat.
    private readonly HashSet<int> _detachedSlots = [];
    private readonly Func<int, IHeadlessProcess?> _launcher;
    private readonly bool _supportsSharedRelay;
    // Probe used by WaitForReadyAsync to decide when a freshly spawned headless is serving on its port.
    // Defaults to the real HTTP poll; the test ctor injects an instant probe so the slot bookkeeping
    // (dedup / reuse / reap / release) can be exercised without a real HTTP server.
    private readonly Func<int, CancellationToken, Task<SeatListenerProbeResult>> _readinessProbe;
    // Asks whether a seat's computed browser port is genuinely free on this machine BEFORE we spawn into it,
    // returning an English description of the owner (or null). Defaults to the real loopback connect + test bind;
    // the test ctor injects a decided answer so the allocator's slot-skip can be exercised without sockets — and
    // one test deliberately uses the REAL probe against a live blackhole listener. See SeatPortAvailability.
    private readonly Func<int, CancellationToken, Task<string?>> _seatPortProbe;
    /// <summary>
    /// The clock each seat's <see cref="SeatNoticeSpeaker"/> measures its settling delay on, or
    /// <see langword="null"/> for the system clock. A test seam, and the only one available for that delay: the
    /// network-path cause — the one the whole notice/row path exists for — is unreachable in under 20 seconds of
    /// wall time otherwise, so without this the wiring from the monitor to both surfaces cannot be exercised at all.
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

    // Whether the host's game is PAST character select right now (CouchCoopLobbyParticipation.IsRunInProgress).
    // A probe for the same reason the seat cap is one: the answer changes while the host plays, and a value
    // sampled at construction would be a lie for the whole session. Null (a standalone server, a test) reads as
    // "no run", which is the historical behaviour — see RunInProgress.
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
    public string? RenderStreamUnavailableReason => _captureLoadProbe.BlockedReason is not null
        ? RenderCaptureAvailability.ReasonCode(RenderCaptureAvailability.UnavailableReason.NativeLoadBlocked)
        : _streamingConfig is not null ? null
        : RenderCaptureAvailability.ReasonCode(_streamingUnavailableReason ?? RenderCaptureAvailability.UnavailableReason.Unknown);

    public static int SlotToPort(int slot) => HostPort + slot * PortStep;
    public static ulong SlotToNetId(int slot) => BaseNetId + (ulong)slot;

    /// <summary>
    /// How many slots the pre-spawn port survey looks at. Bounded because <see cref="MaxSlot"/> is not: a probed
    /// lobby that reports no cap opens the whole 1002..1099 guard band, and surveying all of it on every join
    /// would trade a real cost for information about seats nobody is about to take. The pinned slots (a
    /// netId-bound rejoin, a name's existing claim) are ALWAYS surveyed on top of this, because those are the two
    /// cases that cannot route around an occupied port.
    /// </summary>
    private const int MaxSurveyedSeatPorts = 8;

    /// <summary>
    /// Inverse of <see cref="SlotToNetId"/>, with a range check: true only when <paramref name="netId"/> names a
    /// slot this manager can actually run (<see cref="MinSlot"/>..<see cref="MaxSlot"/>). Used by the netId-BOUND
    /// spawn path, where the target seat comes from the game's run/save rather than from our own allocator, so it
    /// has to be validated before it is trusted as a slot index.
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

    // The durable roster lives in the host's user://couch-coop directory. Its absolute path is passed to each
    // isolated seat; direct launches use that containing directory for native startup name compatibility too.
    //
    // DURABLE BY DESIGN — do NOT "clean up" / blank this file at startup. It is the ONLY persistent netId→name
    // store: the game's save carries a run's NetIds but no player names at all, so labelling the seats of a
    // RELOADED saved multiplayer run (letting a returning player recognise and reclaim "Bob" instead of
    // "Player 1003") depends on this file surviving the host quitting. Its entries going stale is not a hazard to
    // erase but the intended fallback: a live joiner's name comes from the SetClientName override registered at
    // slot-bind time (see EnsureHeadlessAsync), which takes precedence, and the file is only consulted where no
    // override exists — exactly the saved-seat case we want it for. WriteMultiplayerNamesFileLocked keeps it
    // accurate by republishing the roster before every spawn.
    // Internal so the seat-side HeadlessClientNameSync can stat the same path it reads.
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
        // A unit harness that says nothing about ports gets "every port is free", which is the behaviour every
        // pre-existing seat test was written against.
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
    /// True when some display name still CLAIMS the slot that owns <paramref name="netId"/> — i.e. that seat is
    /// reserved for a returning player rather than genuinely gone. <see cref="Release"/> intentionally keeps the
    /// claim after killing the process (reconnect identity), and <see cref="MarkDetached"/> keeps both; only
    /// <see cref="ReapDetachedSlots"/> / a slot steal drop it. Lets the disconnect path decide whether clearing
    /// that netId's display-name override is safe (see the caller's comment: clearing early falls the nameplate
    /// back to the durable <c>mp_names.json</c> roster, which may still name an earlier holder of this netId).
    /// </summary>
    public bool HasClaimForNetId(ulong netId)
    {
        lock (_lock)
        {
            foreach (var claimedSlot in _nameToSlot.Values)
            {
                if (SlotToNetId(claimedSlot) == netId) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Describe every couch-coop seat this manager owns, so the session envelope can tell the clients WHICH seats
    /// exist and whether each one's instance is up. Purely a read of the bookkeeping that already exists
    /// (<c>_processBySlot</c> + <see cref="IHeadlessProcess.HasExited"/>, <c>_nameToSlot</c>, <c>_detachedSlots</c>)
    /// — no new state is tracked for it — taken under <c>_lock</c> so a caller never observes a half-applied
    /// slot transition. Returned in slot order, one entry per slot in <see cref="MinSlot"/>..<see cref="MaxSlot"/>,
    /// INCLUDING slots that have never been used (they describe as "no claim, no process"), because a seat that has
    /// nothing running is still a joinable seat — tapping it spawns a headless bound to its netId.
    /// </summary>
    public IReadOnlyList<MirrorSeatDescription> DescribeSeats()
    {
        // Snapshot BEFORE taking _lock — the main thread calls in here on every screen change, so a probe under
        // the lock is the room-load deadlock (see MaxSlot's doc).
        return DescribeSeatsUpTo(MaxSlot);
    }

    /// <summary>
    /// <see cref="DescribeSeats()"/> for a caller that has already read the live lobby's couch-seat room, which is how the
    /// session envelope asks: it reads the roster and the cap in ONE hop to the main thread and hands the cap in, so
    /// describing the seats costs no hop of its own (the probe form cost one per call, per connection, per resend). Null
    /// means no cap is known (see <see cref="MaxSlotFromCap"/>).
    /// </summary>
    public IReadOnlyList<MirrorSeatDescription> DescribeSeats(int? maxCouchSeats)
        => DescribeSeatsUpTo(MaxSlotFromCap(maxCouchSeats));

    private IReadOnlyList<MirrorSeatDescription> DescribeSeatsUpTo(int maxSlot)
    {
        lock (_lock)
        {
            var seats = new List<MirrorSeatDescription>(maxSlot - MinSlot + 1);
            for (var slot = MinSlot; slot <= maxSlot; slot++)
            {
                string? claimedName = null;
                foreach (var kv in _nameToSlot)
                {
                    if (kv.Value == slot) { claimedName = kv.Key; break; }
                }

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
                    _detachedSlots.Contains(slot)));
            }

            return seats;
        }
    }

    /// <summary>
    /// How many seat instances are running right now: every slot with a headless process that has not exited. It reads
    /// only the bookkeeping, so it costs no state snapshot and no hop to the game's main thread, which is why the spine
    /// bake budget asks this instead of describing every seat (that also needs the lobby's cap, which it does not).
    /// Counts a live process on ANY slot, in or out of the lobby's current range: a running instance loads the
    /// machine whatever the lobby now allows.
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
    /// Pick a slot for a brand-new (or anonymous) player. Prefers a slot with no live process AND no name claim;
    /// failing that, reclaims a claimed-but-dead slot (evicting that stale claim — the evicted name loses its
    /// reconnect identity). Returns 0 when every slot has a LIVE process. Caller holds <c>_lock</c>.
    /// </summary>
    /// <summary>
    /// True when <paramref name="displayName"/> already CLAIMS a slot (live or reconnect-eligible dead). Lets the
    /// join handler tell a reuse-eligible name (existing session player, e.g. mid-run reconnect) from an unknown
    /// name that would need a brand-new instance — so the latter can be rejected with "not a session player"
    /// instead of silently spawning. Case-insensitive / trimmed, matching the dedup key.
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
    /// The seat netId <paramref name="displayName"/> claims, or null when this name holds no slot here.
    /// <see cref="HasNameClaim"/>'s answer with the identity attached.
    /// <para>
    /// It exists so a FREE-TEXT name join can be judged by the same seat rule a roster tap is. A browser that
    /// reconnects after its seat died re-joins with the remembered NAME and no player id, so the join handler had
    /// no netId to hand <see cref="MirrorSeatDirectory.RefuseJoin"/> and the seat verdict the picker was already
    /// rendering was simply skipped for it — which is how a viewer could drive a join into a seat every row on
    /// their own screen showed as unjoinable. Resolving the claim closes that gap; a name with no claim still
    /// returns null and is judged exactly as before.
    /// </para>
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
